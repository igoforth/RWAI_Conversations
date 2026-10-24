using System.Text;
using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// The game's side of the situation block: reads pawns, the room and the map on the game thread into the plain facts
// SituationText renders, with the game's own translated labels (weather, season, room role, needs, pain, conditions,
// thoughts, mental states, relations) and the sentence frames of the RWAI_Conv* keys (Phrases), so the whole block is
// in the game's language. Every read is a field or a cached projection; the shared events' payloads are read later, on
// a worker, from the seqs picked here.
internal static class SituationReader
{
    // Shared events reach back two in-game days.
    public const long SharedWindowTicks = 2 * 60_000;
    public const int SharedEvents = 3;
    public const float PainThreshold = 0.2f;
    public const int MaxListeners = 4;
    // a group names fewer of those around it: its speakers already fill the prompt
    public const int MaxGroupListeners = 2;

    private static LoadedLanguage? phrasesLanguage;
    private static SituationPhrases phrases = SituationPhrases.English;

    // The situation block's words and frames in the active language, built once per language; a frame whose
    // placeholders do not match the English one reads as the English.
    public static SituationPhrases Phrases
    {
        get
        {
            var active = LanguageDatabase.activeLanguage;
            if (active is null || ReferenceEquals(active, phrasesLanguage)) return phrases;
            var e = SituationPhrases.English;
            phrases = new SituationPhrases
            {
                LowerLabels = KeyedText.LowerLabels,
                Night = Word("RWAI_ConvNight", e.Night),
                EarlyMorning = Word("RWAI_ConvEarlyMorning", e.EarlyMorning),
                Morning = Word("RWAI_ConvMorning", e.Morning),
                Midday = Word("RWAI_ConvMidday", e.Midday),
                Afternoon = Word("RWAI_ConvAfternoon", e.Afternoon),
                Evening = Word("RWAI_ConvEvening", e.Evening),
                When = KeyedText.Frame("RWAI_ConvWhen", e.When),
                WhenSeason = KeyedText.Frame("RWAI_ConvWhenSeason", e.WhenSeason),
                WhenWeather = KeyedText.Frame("RWAI_ConvWhenWeather", e.WhenWeather),
                WhenSeasonWeather = KeyedText.Frame("RWAI_ConvWhenSeasonWeather", e.WhenSeasonWeather),
                Outdoors = Word("RWAI_ConvOutdoors", e.Outdoors),
                OutdoorsAt = KeyedText.Frame("RWAI_ConvOutdoorsAt", e.OutdoorsAt),
                Room = KeyedText.Frame("RWAI_ConvRoom", e.Room),
                RoomOf = KeyedText.Frame("RWAI_ConvRoomOf", e.RoomOf),
                IndoorsAt = KeyedText.Frame("RWAI_ConvIndoorsAt", e.IndoorsAt),
                MentalState = KeyedText.Frame("RWAI_ConvMentalState", e.MentalState),
                Drafted = KeyedText.Frame("RWAI_ConvDrafted", e.Drafted),
                Doing = KeyedText.Frame("RWAI_ConvDoing", e.Doing),
                Mood = KeyedText.Frame("RWAI_ConvMood", e.Mood),
                MoodThoughts = KeyedText.Frame("RWAI_ConvMoodThoughts", e.MoodThoughts),
                Conditions = KeyedText.Frame("RWAI_ConvConditions", e.Conditions),
                MoodBreaking = Word("RWAI_ConvMoodBreaking", e.MoodBreaking),
                MoodStressed = Word("RWAI_ConvMoodStressed", e.MoodStressed),
                MoodOnEdge = Word("RWAI_ConvMoodOnEdge", e.MoodOnEdge),
                MoodSteady = Word("RWAI_ConvMoodSteady", e.MoodSteady),
                MoodContent = Word("RWAI_ConvMoodContent", e.MoodContent),
                MoodHappy = Word("RWAI_ConvMoodHappy", e.MoodHappy),
                OpinionHates = Word("RWAI_ConvOpinionHates", e.OpinionHates),
                OpinionDislikes = Word("RWAI_ConvOpinionDislikes", e.OpinionDislikes),
                OpinionCool = Word("RWAI_ConvOpinionCool", e.OpinionCool),
                OpinionNeutral = Word("RWAI_ConvOpinionNeutral", e.OpinionNeutral),
                OpinionWarm = Word("RWAI_ConvOpinionWarm", e.OpinionWarm),
                OpinionFriend = Word("RWAI_ConvOpinionFriend", e.OpinionFriend),
                OpinionClose = Word("RWAI_ConvOpinionClose", e.OpinionClose),
                Stance = KeyedText.Frame("RWAI_ConvStance", e.Stance),
                GetsOn = Word("RWAI_ConvGetsOn", e.GetsOn),
                Grates = KeyedText.Frame("RWAI_ConvGrates", e.Grates),
                FondMemory = KeyedText.Frame("RWAI_ConvFondMemory", e.FondMemory),
                SoreMemory = KeyedText.Frame("RWAI_ConvSoreMemory", e.SoreMemory),
                ListSeparator = TextFrame.Separator(e.ListSeparator, KeyedText.Text("RWAI_ConvComma")),
                ClauseSeparator = TextFrame.Separator(e.ClauseSeparator, KeyedText.Text("RWAI_ConvSemicolon")),
                FullStop = KeyedText.Text("RWAI_ConvFullStop")?.Trim() is { Length: > 0 } stop ? stop : e.FullStop,
            };
            phrasesLanguage = active;
            return phrases;
        }
    }

    private static string Word(string key, string english) => KeyedText.Text(key) is { Length: > 0 } text ? text : english;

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
    public static string Place(SceneFacts scene) => SituationText.Scene(scene with { Nearby = null }, Phrases);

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
        // the needs past their thresholds, in the words of the needs and health tabs
        List<string> needs = [];
        if (pawn.needs?.food is { } food && food.CurCategory >= HungerCategory.Hungry) needs.Add(food.CurCategory.GetLabel());
        if (pawn.needs?.rest is { } rest && rest.CurCategory >= RestCategory.Tired) needs.Add(rest.CurCategory.GetLabel());
        if (pawn.health?.hediffSet is { } set && set.PainTotal >= PainThreshold) needs.Add(HealthCardUtility.GetPainLabel(pawn).First);
        return new SpeakerFacts(
            name,
            Activity(pawn),
            pawn.Drafted,
            pawn.MentalState?.def?.label,
            moodFacts,
            thoughts,
            needs,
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

    // The visible injuries and conditions worth a line, worst first, each "label (part)".
    private static List<string> Health(Pawn pawn)
    {
        var hediffs = pawn.health?.hediffSet?.hediffs;
        if (hediffs is null) return [];
        var worst = hediffs
            .Where(h => h.Visible && (h is Hediff_Injury || h.def.makesSickThought || h.def.isBad) && h.Severity > 0)
            .OrderByDescending(h => h.PainOffset + (h.def.lethalSeverity > 0 ? h.Severity / h.def.lethalSeverity : 0))
            .Take(2)
            .Select(h => h.Part is { } part ? $"{h.Label.StripTags()} ({part.Label})" : h.Label.StripTags())
            .ToList();
        return worst;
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

    // A thin card for a pawn with no profile yet: traits, the backstory titles, faction and kind, in the game's labels
    // and the RWAI_ConvCard* frames; empty when the game knows none of them. The server heads every card with the
    // name, gender and age itself.
    public static string ThinCard(Pawn pawn)
    {
        var p = Phrases;
        List<string> facts = [];
        if (pawn.story?.traits?.allTraits is { Count: > 0 } traits) facts.Add(string.Join(p.ListSeparator, traits.Select(t => t.LabelCap.StripTags())));
        if (pawn.story?.Childhood?.TitleCapFor(pawn.gender) is { Length: > 0 } childhood) facts.Add(Frame("RWAI_ConvCardGrewUp", "grew up as {0}", childhood.StripTags()));
        if (pawn.story?.Adulthood?.TitleCapFor(pawn.gender) is { Length: > 0 } adulthood) facts.Add(Frame("RWAI_ConvCardThen", "then {0}", adulthood.StripTags()));
        if (pawn.Faction is { } faction)
        {
            facts.Add(pawn.Faction == Faction.OfPlayer
                ? Frame("RWAI_ConvCardOf", "{0} of {1}", pawn.KindLabel, faction.Name)
                : Frame("RWAI_ConvCardFrom", "a {0} from {1}", pawn.KindLabel, faction.Name));
        }
        return facts.Count == 0 ? "" : string.Join(p.ClauseSeparator, facts) + p.FullStop + "\n";
    }

    // What happens, as it happens: the def's present-tense beat from its RWAI_ConvBeat* frame ("Ada insults Bo."), or the
    // def's label after the pair for a def without one.
    public static string Beat(string def, string label, Pawn initiator, Pawn recipient) => BeatFrame(def) is { } english
        ? Frame("RWAI_ConvBeat" + def, english, initiator.LabelShort, recipient.LabelShort)
        : Frame("RWAI_ConvLabeled", "{0}: {1}", new[] { initiator.LabelShort, recipient.LabelShort }.ToCommaList(useAnd: true), label) + Phrases.FullStop;

    // Two fighters picking themselves up, with how the game left each of them: the cathartic or angering thought it gave.
    public static string AftermathBeat(Pawn initiator, Pawn recipient)
    {
        var parts = new List<string> { Frame("RWAI_ConvBeatFightAftermath", "{0} and {1} pick themselves up after their fist fight.", initiator.LabelShort, recipient.LabelShort) };
        foreach (var (pawn, other) in new[] { (initiator, recipient), (recipient, initiator) })
        {
            if (FightThought(pawn, other) is not { } thought) continue;
            parts.Add(thought == ThoughtDefOf.HadAngeringFight
                ? Frame("RWAI_ConvAftermathAngering", "{0} is still angry about the fight.", pawn.LabelShort)
                : Frame("RWAI_ConvAftermathCathartic", "{0} feels the fight cleared the air.", pawn.LabelShort));
        }
        return string.Join(' ', parts);
    }

    // The one still standing over the fighter it knocked out (or who died), with how the game left the speaker.
    public static string AftermathAloneBeat(Pawn standing, Pawn down)
    {
        var parts = new List<string>
        {
            down.Dead
                ? Frame("RWAI_ConvBeatFightAftermathDead", "{0} stands over {1}, who lies dead after their fight.", standing.LabelShort, down.LabelShort)
                : Frame("RWAI_ConvBeatFightAftermathOver", "{0} stands over {1}, who is down after their fight.", standing.LabelShort, down.LabelShort),
        };
        if (FightThought(standing, down) is { } thought)
        {
            parts.Add(thought == ThoughtDefOf.HadAngeringFight
                ? Frame("RWAI_ConvAftermathAngering", "{0} is still angry about the fight.", standing.LabelShort)
                : Frame("RWAI_ConvAftermathCathartic", "{0} feels the fight cleared the air.", standing.LabelShort));
        }
        return string.Join(' ', parts);
    }

    // The thought the end of a social fight gave the pawn about the other: HadCatharticFight or HadAngeringFight.
    public static ThoughtDef? FightThought(Pawn pawn, Pawn other) =>
        pawn.needs?.mood?.thoughts?.memories?.Memories
            .Where(m => m.otherPawn == other && (m.def == ThoughtDefOf.HadAngeringFight || m.def == ThoughtDefOf.HadCatharticFight))
            .OrderBy(m => m.age)
            .Select(m => m.def)
            .FirstOrDefault();

    // A pawn whose mind just broke, speaking aloud with no one to answer.
    public static string BreakBeat(Pawn pawn, string state) =>
        Frame("RWAI_ConvBeatMentalBreak", "{0} is losing control ({1}) and speaks aloud, to no one in particular.", pawn.LabelShort, state);

    // A chitchat whose subject is vanilla's topic: the beat with the topic after it ("They get talking about pets.").
    public static string BeatTopic(Pawn initiator, Pawn recipient, string topic) =>
        Frame("RWAI_ConvBeatTopic", "{0} makes small talk with {1}. They get talking about {2}.", initiator.LabelShort, recipient.LabelShort, topic);

    private static string? BeatFrame(string def) => def switch
    {
        "Chitchat" => "{0} makes small talk with {1}.",
        "DeepTalk" => "{0} and {1} fall into a deep talk.",
        "Slight" => "{0} slights {1}: a small cutting remark.",
        "Insult" => "{0} insults {1}.",
        "KindWords" => "{0} says kind words to {1}.",
        "RomanceAttempt" => "{0} makes a romantic advance on {1}.",
        "MarriageProposal" => "{0} asks {1} to marry.",
        "Breakup" => "{0} raises ending the relationship with {1}.",
        "RecruitAttempt" => "{0}, a warden, talks with {1}, a prisoner, about joining the colony.",
        _ => null,
    };

    // A keyed frame filled in: the active language's when it takes the English one's placeholders, else the English.
    public static string Frame(string key, string english, params object[] args) => TextFrame.Format(KeyedText.Frame(key, english), args);

    // The card a conversation voices the pawn with: its voice card (the persona's three words and as much of the origin
    // as it would tell its audience, by the least close of them: the other speaker of a dyad, everyone present in a
    // group; with no one to answer, only what it would tell anyone; a group's origin held to maxOrigin) when it has a
    // profile, else the thin card (and the pawn is offered to the profile backlog as dealt with). What the pawn might
    // talk about is drawn apart (TopicReader).
    public static string Card(Pawn pawn, IEnumerable<Pawn> audience, int maxOrigin = ProfileLimits.MaxOrigin)
    {
        if (AICoreMod.Profiles is { } profiles)
        {
            if (profiles.VoiceCard(pawn.thingIDNumber, TopicReader.LeastClose(pawn, audience), maxOrigin) is { } card) return card;
            if (ProfileService.Eligible(pawn)) profiles.Offer(pawn, ProfileTrigger.Dealt);
        }
        return ThinCard(pawn);
    }

    // The card of a pawn spoken of in public (a remark's victim): what it would tell anyone, else the thin card; a pawn
    // without a profile is not offered one for it (a raider who fell is no one to write a life for).
    public static string PublicCard(Pawn pawn) => AICoreMod.Profiles?.VoiceCard(pawn.thingIDNumber, 0) ?? ThinCard(pawn);

    // The newest events, within two in-game days, that both pawns took part in, from the session's projection; their
    // own past conversations are left to the "already talked about" line (TopicReader.Talked).
    public static IReadOnlyList<long> SharedSeqs(LedgerSession session, Pawn a, Pawn b, long tick)
    {
        var since = Math.Max(0, tick - SharedWindowTicks);
        var theirs = session.Projection.EventsForPawn(b.thingIDNumber, since, 100).Select(e => e.Seq).ToHashSet();
        var shared = session.Projection.EventsForPawn(a.thingIDNumber, since, 100)
            .Where(e => e.Kind != EventKind.Conversation && theirs.Contains(e.Seq))
            .Take(SharedEvents)
            .Select(e => e.Seq);
        return [.. shared];
    }

    // The newest events, within two in-game days, that two or more of a group took part in, the initiator among them;
    // their past conversations are left to the "already talked about" line.
    public static IReadOnlyList<long> SharedSeqs(LedgerSession session, IReadOnlyList<Pawn> speakers, long tick)
    {
        var since = Math.Max(0, tick - SharedWindowTicks);
        var others = speakers.Skip(1)
            .SelectMany(p => session.Projection.EventsForPawn(p.thingIDNumber, since, 100).Select(e => e.Seq))
            .ToHashSet();
        var shared = session.Projection.EventsForPawn(speakers[0].thingIDNumber, since, 100)
            .Where(e => e.Kind != EventKind.Conversation && others.Contains(e.Seq))
            .Take(SharedEvents)
            .Select(e => e.Seq);
        return [.. shared];
    }

    // One line for a shared event, from its payload, with the names as they read now, in the game's language: the
    // game's "ago" and its list with "and", the interaction def's label, and the RWAI_ConvEvent* frames.
    public static string? Describe(StoredEvent stored, long nowTick) =>
        What(stored) is { } what ? Frame("RWAI_ConvLabeled", "{0}: {1}", TopicReader.Ago(nowTick - stored.Tick).CapitalizeFirst(), what) : null;

    // What an event was, without when: the same line Describe dates.
    public static string? What(StoredEvent stored) => stored.DecodePayload() is { } payload ? What(payload) : null;

    public static string? What(EventPayload payload) => payload switch
    {
        EventPayload.Conversation c => Talked(c),
        EventPayload.Interaction i => Frame("RWAI_ConvLabeled", "{0}: {1}", i.Recipient is { } r ? Names([i.Initiator, r]) : i.Initiator.Name, i.Label),
        EventPayload.Death d => d.Cause is null ? Frame("RWAI_ConvEventDied", "{0} died", d.Pawn.Name) : Frame("RWAI_ConvEventDiedOf", "{0} died ({1})", d.Pawn.Name, d.Cause),
        EventPayload.Downed d => d.Cause is null ? Frame("RWAI_ConvEventDowned", "{0} went down", d.Pawn.Name) : Frame("RWAI_ConvEventDownedBy", "{0} went down ({1})", d.Pawn.Name, d.Cause),
        EventPayload.CarriedOff c => Frame("RWAI_ConvEventCarriedOff", "{0} was carried off by {1}", c.Pawn.Name, c.Carrier.Name),
        EventPayload.MentalState m => Frame("RWAI_ConvLabeled", "{0}: {1}", m.Pawn.Name, m.Label),
        EventPayload.Incident i => i.LetterLabel ?? i.Label,
        EventPayload.Tale t => Frame("RWAI_ConvLabeled", "{0}: {1}", t.Label, Names(t.Pawns)),
        EventPayload.Letter l => l.Label,
        EventPayload.Thought t => Frame("RWAI_ConvLabeled", "{0}: {1}", t.Pawn.Name, t.Label),
        _ => null,
    };

    // What a remark reacts to, as a sentence: who did a death, a downing or a carry-off when the payload names them, with
    // their side (Side: "Skeeder (the colony's husky)"), an incident's or a letter's label with the opening of its text
    // (where a raid came from, who arrived), else What's line.
    public static string? Remarked(EventPayload payload)
    {
        var what = payload switch
        {
            EventPayload.Death { Killer: { } killer } d when killer.Id != d.Pawn.Id => d.Cause is null
                ? Frame("RWAI_ConvEventKilledBy", "{0} was killed by {1}", d.Pawn.Name, WithSide(killer))
                : Frame("RWAI_ConvEventKilledByWith", "{0} was killed by {1} ({2})", d.Pawn.Name, WithSide(killer), d.Cause),
            EventPayload.Downed { Attacker: { } attacker } d when attacker.Id != d.Pawn.Id => d.Cause is null
                ? Frame("RWAI_ConvEventDownedByAttacker", "{0} was brought down by {1}", d.Pawn.Name, WithSide(attacker))
                : Frame("RWAI_ConvEventDownedByAttackerWith", "{0} was brought down by {1} ({2})", d.Pawn.Name, WithSide(attacker), d.Cause),
            EventPayload.CarriedOff c => Frame("RWAI_ConvEventCarriedOff", "{0} was carried off by {1}", c.Pawn.Name, WithSide(c.Carrier)),
            EventPayload.Incident { LetterText: { Length: > 0 } text } i => Frame("RWAI_ConvLabeled", "{0}: {1}", i.LetterLabel ?? i.Label, RemarkText.Opening(text)),
            EventPayload.Letter { Text: { Length: > 0 } text } l when !string.Equals(text, l.Label, StringComparison.Ordinal) => Frame("RWAI_ConvLabeled", "{0}: {1}", l.Label, RemarkText.Opening(text)),
            _ => What(payload),
        };
        return what is null ? null : Sentence(what);
    }

    // A doer's name with its side when the game still knows the pawn ("Skeeder (the colony's husky)").
    private static string WithSide(PawnRef doer) =>
        PawnLookup.Find(doer.Id) is { } pawn ? Frame("RWAI_ConvNamedSide", "{0} ({1})", doer.Name, Side(pawn)) : doer.Name;

    // Who the pawn is to the colony, in the game's language (SideWords): one of the colony, the colony's husky, an enemy
    // of the colony of the Filth Slickers, a visitor, a prisoner.
    public static string Side(Pawn pawn)
    {
        var player = Faction.OfPlayer;
        var faction = pawn.Faction == player ? null : pawn.Faction;
        var prisoner = pawn.IsPrisonerOfColony;
        var side = SideWords.Of(!pawn.RaceProps.Humanlike, pawn.Faction == player, prisoner, pawn.IsSlaveOfColony, !prisoner && pawn.HostFaction == player,
            pawn.HostileTo(player), faction is not null);
        var (key, english) = SideWords.Frame(side, faction is not null);
        return Frame(key, english, faction?.Name ?? "", pawn.KindLabel);
    }

    // A deed of the one a remark is about, as a verb phrase with how long ago ("brought down Lester 2 hours ago").
    public static string Deed(Deed deed, long tick)
    {
        var ago = TopicReader.Ago(tick - deed.Tick);
        return deed.Kind switch
        {
            EventKind.Death => Frame("RWAI_ConvDeedKilled", "killed {0} {1}", deed.VictimName, ago),
            EventKind.CarriedOff => Frame("RWAI_ConvDeedCarriedOff", "carried {0} off {1}", deed.VictimName, ago),
            _ => Frame("RWAI_ConvDeedDowned", "brought down {0} {1}", deed.VictimName, ago),
        };
    }

    // A remark's seed: what happened, said as just now; one held through a threat and let go after it, as earlier.
    public static string? RemarkSeed(EventPayload payload, bool afterThreat) => Remarked(payload) is not { } what ? null
        : afterThreat ? Frame("RWAI_ConvRemarkEarlier", "Earlier, while the danger lasted: {0} It is over now.", what)
        : what;

    // The text closed as a sentence, with the language's full stop unless it already ends on a mark.
    private static string Sentence(string text)
    {
        var trimmed = text.TrimEnd();
        return trimmed.Length > 0 && ".!?…。！？؟".Contains(trimmed[^1], StringComparison.Ordinal) ? trimmed : trimmed + Phrases.FullStop;
    }

    // Never a line of what was said: a quoted line reads as a template, and the next talk opens with it again.
    private static string Talked(EventPayload.Conversation c)
    {
        var label = (c.Def is null ? null : DefDatabase<InteractionDef>.GetNamedSilentFail(c.Def)?.label) ?? c.Def ?? c.Trigger;
        return Frame("RWAI_ConvEventTalked", "{0} talked ({1})", Names(c.Speakers), label);
    }

    private static string Names(IEnumerable<PawnRef> pawns) => pawns.Select(p => p.Name).ToCommaList(useAnd: true);
}
