using System.Globalization;
using System.Text;
using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// The game's side of the situation block: reads pawns, the room and the map on the game thread into the plain facts
// SituationText renders. Every read is a field or a cached projection; the shared events' payloads are read later, on
// a worker, from the seqs picked here.
internal static class SituationReader
{
    // Shared events reach back two in-game days.
    public const long SharedWindowTicks = 2 * 60_000;
    public const int SharedEvents = 3;
    public const float PainThreshold = 0.2f;
    public const int MaxListeners = 4;

    public static SceneFacts Scene(Pawn initiator)
    {
        var map = initiator.MapHeld;
        var room = initiator.Spawned ? initiator.GetRoom() : null;
        var outdoors = room is null || room.PsychologicallyOutdoors;
        var roleLabel = !outdoors && room?.Role is { } role && role != RoomRoleDefOf.None ? role.label : null;
        return new SceneFacts(
            map is null ? GenLocalDate.HourOfDay(initiator) : GenLocalDate.HourOfDay(map),
            map?.weatherManager?.curWeather?.label,
            map is null ? null : GenLocalDate.Season(map).Label(),
            roleLabel,
            outdoors,
            PlaceName(map));
    }

    // The place's name: a settlement the player never named reports the game's generic "Colony", so the colony's own
    // home takes its faction's name instead.
    private static string? PlaceName(Map? map) => map?.Parent switch
    {
        RimWorld.Planet.Settlement { HasName: true } named => named.Label,
        RimWorld.Planet.Settlement { Faction: { IsPlayer: true } faction } => faction.Name,
        { } parent => parent.Label,
        null => null,
    };

    // The place line the event stores: the scene without what lies near.
    public static string Place(SceneFacts scene) => SituationText.Scene(scene with { Nearby = null });

    public static SpeakerFacts Speaker(Pawn pawn, IEnumerable<Pawn> others)
    {
        var name = pawn.LabelShort;
        var mood = pawn.needs?.mood;
        MoodFacts? moodFacts = null;
        List<string> thoughts = [];
        if (mood is not null && pawn.mindState?.mentalBreaker is { } breaker)
        {
            moodFacts = new MoodFacts(mood.CurLevel, breaker.BreakThresholdMinor, breaker.BreakThresholdMajor, breaker.BreakThresholdExtreme);
            var groups = new List<Thought>();
            mood.thoughts.GetDistinctMoodThoughtGroups(groups);
            thoughts.AddRange(groups
                .Select(g => (Thought: g, Offset: mood.thoughts.MoodOffsetOfGroup(g)))
                .Where(t => Math.Abs(t.Offset) >= 1f)
                .OrderByDescending(t => Math.Abs(t.Offset))
                .Take(SituationText.MaxThoughts)
                .Select(t => t.Thought.LabelCap.ToString().StripTags()));
        }
        var hungry = pawn.needs?.food is { } food && food.CurCategory >= HungerCategory.Hungry;
        var tired = pawn.needs?.rest is { } rest && rest.CurCategory >= RestCategory.Tired;
        var inPain = pawn.health?.hediffSet is { } set && set.PainTotal >= PainThreshold;
        return new SpeakerFacts(
            name,
            Activity(pawn),
            pawn.Drafted,
            pawn.MentalState?.def?.label,
            moodFacts,
            thoughts,
            hungry,
            tired,
            inPain,
            Health(pawn),
            [.. others.Where(o => o != pawn).Select(o => Stance(pawn, o))]);
    }

    public static string? Activity(Pawn pawn)
    {
        try
        {
            return pawn.jobs?.curDriver?.GetReport()?.StripTags();
        }
        catch (Exception)
        {
            // a mod's job report that throws must not stop the conversation
            return null;
        }
    }

    // The visible injuries and conditions worth a line, worst first.
    private static List<string> Health(Pawn pawn)
    {
        var hediffs = pawn.health?.hediffSet?.hediffs;
        if (hediffs is null) return [];
        var worst = hediffs
            .Where(h => h.Visible && (h is Hediff_Injury || h.def.makesSickThought || h.def.isBad) && h.Severity > 0)
            .OrderByDescending(h => h.PainOffset + (h.def.lethalSeverity > 0 ? h.Severity / h.def.lethalSeverity : 0))
            .Take(2)
            .Select(h => h.Part is { } part ? $"{h.LabelCap.StripTags()} ({part.Label})" : h.LabelCap.StripTags())
            .ToList();
        return worst.Count == 0 ? [] : [$"{pawn.LabelShort} has {string.Join(", ", worst)}"];
    }

    public static StanceFacts Stance(Pawn pawn, Pawn other)
    {
        var opinion = pawn.relations?.OpinionOf(other) ?? 0;
        var relation = pawn.GetMostImportantRelation(other)?.GetGenderSpecificLabel(other);
        var compatibility = pawn.relations?.CompatibilityWith(other) ?? 0f;
        string? memory = null;
        var sign = 0;
        if (pawn.needs?.mood?.thoughts?.memories?.Memories is { } memories)
        {
            var strongest = memories.OfType<Thought_MemorySocial>()
                .Where(m => m.otherPawn == other && Math.Abs(m.OpinionOffset()) >= 1f)
                .OrderByDescending(m => Math.Abs(m.OpinionOffset()))
                .FirstOrDefault();
            if (strongest is not null)
            {
                memory = strongest.LabelCap.ToString().StripTags();
                sign = Math.Sign(strongest.OpinionOffset());
            }
        }
        return new StanceFacts(other.LabelShort, opinion, relation, compatibility, memory, sign);
    }

    // A pair with history: family by blood, lovers, or an opinion of 40 or more either way.
    public static bool History(Pawn a, Pawn b) =>
        LovePartnerRelationUtility.LovePartnerRelationExists(a, b)
        || a.relations?.FamilyByBlood.Contains(b) == true
        || Math.Abs(a.relations?.OpinionOf(b) ?? 0) >= 40
        || Math.Abs(b.relations?.OpinionOf(a) ?? 0) >= 40;

    public static bool OnScreen(Pawn pawn) =>
        pawn.Spawned && pawn.Map == Find.CurrentMap && Find.CameraDriver.CurrentViewRect.Contains(pawn.Position);

    public static bool Selected(Pawn pawn) => Find.Selector?.IsSelected(pawn) == true;

    // A thin card for a pawn with no profile yet: age, gender, traits, the backstory titles, faction and kind.
    public static string ThinCard(Pawn pawn)
    {
        var text = new StringBuilder();
        text.Append(pawn.LabelShort).Append(": ");
        List<string> facts = [pawn.ageTracker.AgeBiologicalYears.ToString(CultureInfo.InvariantCulture) + " years old"];
        if (pawn.gender != Gender.None) facts.Add(pawn.gender.GetLabel());
        if (pawn.story?.traits?.allTraits is { Count: > 0 } traits) facts.Add(string.Join(", ", traits.Select(t => t.LabelCap.StripTags())));
        if (pawn.story?.Childhood?.TitleCapFor(pawn.gender) is { Length: > 0 } childhood) facts.Add("grew up as " + childhood.StripTags());
        if (pawn.story?.Adulthood?.TitleCapFor(pawn.gender) is { Length: > 0 } adulthood) facts.Add("then " + adulthood.StripTags());
        if (pawn.Faction is { } faction) facts.Add(pawn.Faction == Faction.OfPlayer ? $"{pawn.KindLabel} of {faction.Name}" : $"a {pawn.KindLabel} from {faction.Name}");
        text.AppendJoin("; ", facts).Append(".\n");
        return text.ToString();
    }

    // The card a job voices the pawn with: its profile when it has one, else the thin card (and the pawn is offered to
    // the profile backlog as dealt with).
    public static string Card(Pawn pawn)
    {
        var name = pawn.LabelShort;
        if (AICoreMod.Profiles is { } profiles)
        {
            if (profiles.Card(pawn.thingIDNumber, name) is { } card) return card;
            if (ProfileService.Eligible(pawn)) profiles.Offer(pawn, ProfileTrigger.Dealt);
        }
        return ThinCard(pawn);
    }

    // The newest events, within two in-game days, that both pawns took part in, from the session's projection.
    public static IReadOnlyList<long> SharedSeqs(LedgerSession session, Pawn a, Pawn b, long tick)
    {
        var since = Math.Max(0, tick - SharedWindowTicks);
        var theirs = session.Projection.EventsForPawn(b.thingIDNumber, since, 100).Select(e => e.Seq).ToHashSet();
        return [.. session.Projection.EventsForPawn(a.thingIDNumber, since, 100).Where(e => theirs.Contains(e.Seq)).Take(SharedEvents).Select(e => e.Seq)];
    }

    // One line for a shared event, from its payload, with the names as they read now.
    public static string? Describe(StoredEvent stored, long nowTick)
    {
        var ago = GameTime.Ago(nowTick - stored.Tick);
        string? what = stored.DecodePayload() switch
        {
            EventPayload.Conversation c => $"{Names(c.Speakers)} talked ({c.Def ?? c.Trigger})" + (c.Lines.Count > 0 ? $": \"{GameNames.Render(c.Lines[0].Text)}\"" : ""),
            EventPayload.Interaction i => i.Recipient is { } r ? $"{i.Initiator.Name} and {r.Name}: {i.Label}" : $"{i.Initiator.Name}: {i.Label}",
            EventPayload.Death d => $"{d.Pawn.Name} died" + (d.Cause is null ? "" : $" ({d.Cause})"),
            EventPayload.Downed d => $"{d.Pawn.Name} went down" + (d.Cause is null ? "" : $" ({d.Cause})"),
            EventPayload.MentalState m => $"{m.Pawn.Name}: {m.Label}",
            EventPayload.Incident i => i.LetterLabel ?? i.Label,
            EventPayload.Tale t => $"{t.Label}: {Names(t.Pawns)}",
            EventPayload.Letter l => l.Label,
            _ => null,
        };
        return what is null ? null : $"{ago}: {what}";
    }

    private static string Names(IEnumerable<PawnRef> pawns) => string.Join(" and ", pawns.Select(p => p.Name));
}
