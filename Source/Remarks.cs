using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// Events colonists never remark on, as data a patch or another mod's own def extends (CONVERSATION.md 26): messageKeys
// are the translation keys of messages the game re-sends as routine (a message matches when it holds every literal part
// of the key's text in the game's language, KeyedPattern), defs the names of the defs that made an event (a letter, an
// incident, a message type, a thought, an interaction, a mental state, a tale). A def's own RWAIEventExtension.remark
// is the other way to say it.
public sealed class RemarkDenyDef : Def
{
#pragma warning disable CA1002, MA0016 // the game's XML loader fills list fields
    public List<string> messageKeys = [];
    public List<string> defs = [];
#pragma warning restore CA1002, MA0016
}

// An event a remark may react to, as the feed wrote it; Place is where it happened.
internal sealed record WitnessedEvent(long Seq, EventEnvelope Envelope, EventPlace Place)
{
    public string Bucket => RemarkRules.Bucket(Envelope.Kind);

    public string Label => $"remark on {Envelope.Kind} {Seq}";
}

// Event remarks on the game thread (CONVERSATION.md 26): the feed tells every event it wrote (Written); one that passes
// RemarkRules.Skip is considered on the next frame: the map's pacing, a threat on the map (one remark per
// RemarkRules.CombatIntervalTicks while it lasts, the strongest of the rest held and let go once it ends), the speakers
// (RemarkRules.Speakers over those who saw or heard it), then a situation of its own, which may queue. Every reason a
// remark is not offered goes to the dev feed and the session's counts.
internal sealed class Remarks(Conversations conversations)
{
    public const double ThreatCheckSeconds = 2;

    private readonly RemarkPacer pacer = new();
    private readonly RemarkHolds<WitnessedEvent> holds = new();
    private double nextThreatCheck;
    private LoadedLanguage? patternsLanguage;
    private IReadOnlyList<KeyedPattern> patterns = [];
    private HashSet<string>? deniedDefs;

    public RemarkCounts Counts { get; } = new();

    // The newest event that passed the rules, for the dev action that remarks on it on demand.
    public WitnessedEvent? Last { get; private set; }

    // The feed's listener, inside the hook that wrote the event: the event's own facts now, the game's the next frame.
    public void Written(long seq, EventEnvelope envelope)
    {
        // a talk never answers a talk, and is not counted among the events seen
        if (envelope.Kind == EventKind.Conversation || !Situations.Live || AIConversationsMod.Settings?.ColonistsTalk != true) return;
        var label = $"remark on {envelope.Kind} {seq}";
        Counts.Saw(envelope.Place is not null, envelope.Perceived);
        var skip = RemarkRules.Skip(envelope.Kind, envelope.Severity, Declared(envelope.Payload), Denied(envelope.Payload), envelope.Place is not null, envelope.Perceived);
        if (skip is not null || envelope.Place is not { } place)
        {
            _ = Skip(label, skip ?? "no place");
            return;
        }
        var witnessed = new WitnessedEvent(seq, envelope, place);
        Last = witnessed;
        conversations.Defer(() => _ = Consider(witnessed, afterThreat: false, forced: false));
    }

    // Offers a remark on the event now, or says why not. A forced one (the dev action) skips the pacing, the threat and
    // the budget, never a busy or silent speaker.
    public SchedulerVerdict? Consider(WitnessedEvent witnessed, bool afterThreat, bool forced)
    {
        var what = witnessed.Label;
        if (Find.Maps.Find(m => m.uniqueID == witnessed.Place.Map) is not { } map) return Skip(what, "its map is gone");
        var tick = (long)Find.TickManager.TicksGame;
        if (!forced && pacer.MapHeld(map.uniqueID, witnessed.Bucket, tick) is { } held) return Skip(what, $"throttled ({held})");
        var threat = !afterThreat && GenHostility.AnyHostileActiveThreatToPlayer(map);
        if (threat && !forced && !pacer.CombatReady(map.uniqueID, tick))
        {
            var replaced = holds.Hold(map.uniqueID, witnessed, witnessed.Envelope.Severity, witnessed.Envelope.Tick);
            if (ReferenceEquals(replaced, witnessed)) return Skip(what, "a threat is active and a stronger remark waits");
            if (replaced is not null) _ = Skip(replaced.Label, "a threat is active and a stronger remark took its place");
            Counts.Skipped("held while a threat is active");
            Conversations.Feed.Debug($"{what}: held while a threat is active");
            return null;
        }
        var about = About(witnessed, map);
        var perceivers = new List<RemarkPerceiver>();
        var byId = new Dictionary<int, Pawn>();
        foreach (var seen in witnessed.Envelope.Pawns.Where(p => p.Role is PawnRole.Witness or PawnRole.Heard))
        {
            if (map.mapPawns.AllHumanlikeSpawned.Find(p => p.thingIDNumber == seen.Pawn) is not { } pawn || byId.ContainsKey(pawn.thingIDNumber)) continue;
            byId[pawn.thingIDNumber] = pawn;
            var closeness = about.Count == 0 ? 0 : about.Max(other => TopicReader.Closeness(pawn, other));
            perceivers.Add(new RemarkPerceiver(pawn.thingIDNumber, seen.Role == PawnRole.Witness, Free(pawn, tick, forced), closeness, pawn.Position.x, pawn.Position.z));
        }
        if (perceivers.Count == 0) return Skip(what, "no witness is on the map now");
        var ids = RemarkRules.Speakers(perceivers, witnessed.Place.X, witnessed.Place.Z);
        if (ids.Count == 0) return Skip(what, "no witness is free to speak");
        if (SituationReader.RemarkSeed(witnessed.Envelope.Payload, afterThreat) is not { } seed) return Skip(what, "nothing to say it with");
        var speakers = ids.Select(id => byId[id]).ToList();
        var perceived = ids.Select((id, i) => new PerceivedBy(i, perceivers.Find(p => p.Pawn == id).Saw)).ToList();
        var spec = speakers.Count == 1 ? ConversationCatalog.EventRemark : ConversationCatalog.EventRemarkPair;
        var verdict = conversations.Situation(spec, speakers, seed, forced: forced, perceived: perceived, about: [.. about.Where(p => p.RaceProps.Humanlike)]);
        if (verdict is null)
        {
            Counts.Skipped("not offered");
            return null;
        }
        if (verdict.Admission == Admission.Decline)
        {
            Counts.Skipped($"declined ({verdict.Reason})");
            return verdict;
        }
        pacer.Offered(map.uniqueID, witnessed.Bucket, ids, tick, threat);
        Counts.Offer();
        Conversations.Feed.Debug($"{what}: {verdict.Admission} for {string.Join(" and ", speakers.Select(p => p.LabelShort))} ({string.Join(", ", perceived.Select(p => p.Sense))}){(afterThreat ? ", after the threat" : threat ? ", during a threat" : "")}");
        return verdict;
    }

    // Each frame: every few real seconds, the maps holding a remark whose threat has ended let it go.
    public void Tick(double now, long tick)
    {
        if (holds.Count == 0 || now < nextThreatCheck) return;
        nextThreatCheck = now + ThreatCheckSeconds;
        foreach (var id in holds.Maps.ToList())
        {
            var map = Find.Maps.Find(m => m.uniqueID == id);
            if (map is not null && GenHostility.AnyHostileActiveThreatToPlayer(map)) continue;
            var released = holds.Release(id, tick, out var stale);
            if (released is null)
            {
                if (stale) _ = Skip("held remark", "its event was too long ago when the threat ended");
                continue;
            }
            Conversations.Feed.Debug($"{released.Label}: the threat ended, let go");
            _ = Consider(released, afterThreat: true, forced: false);
        }
    }

    // A remark's reply was applied: spoken over the pawns, or not played (late, apart, a speaker gone).
    public void Applied(PendingConversation conversation, string? notPlayed)
    {
        if (notPlayed is null) Counts.Spoke();
        else Dropped(conversation, $"not played: {notPlayed}");
    }

    // A remark offered that came to nothing: declined from the queue, expired, failed or timed out.
    public void Dropped(PendingConversation conversation, string reason)
    {
        Counts.Drop(reason.StartsWith("not played", StringComparison.Ordinal) ? reason : $"dropped: {reason}");
        Conversations.Feed.Debug($"{conversation.Key}: remark dropped, {reason}");
    }

    public void Reset()
    {
        pacer.Reset();
        holds.Clear();
        Counts.Reset();
        Last = null;
    }

    public string Readout() => $"{Counts.Render()}; {holds.Count} held through a threat";

    private SchedulerVerdict? Skip(string what, string reason)
    {
        Counts.Skipped(reason);
        return Situations.Skipped(what, reason);
    }

    // Free to say something now: the colony's, able to speak, not in a break, in no conversation, and not inside its own
    // remark throttle unless forced.
    private bool Free(Pawn pawn, long tick, bool forced) =>
        pawn.Faction == Faction.OfPlayer
        && Situations.State(pawn) == SpeakerState.Speaks
        && !pawn.InMentalState
        && !conversations.Busy(pawn)
        && !conversations.Scheduler.Speaking(pawn.thingIDNumber)
        && (forced || pacer.PawnReady(pawn.thingIDNumber, tick));

    // The pawns the event happened to (its victim, subject and doer, alive or dead), looked up on the map first.
    private static List<Pawn> About(WitnessedEvent witnessed, Map map)
    {
        var found = new List<Pawn>();
        foreach (var involved in witnessed.Envelope.Pawns.Where(p => p.Role is PawnRole.Victim or PawnRole.Subject or PawnRole.Doer).OrderBy(p => p.Role == PawnRole.Victim ? 0 : p.Role == PawnRole.Subject ? 1 : 2))
        {
            var pawn = map.mapPawns.AllPawns.Find(p => p.thingIDNumber == involved.Pawn)
                ?? map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).OfType<Corpse>().Select(c => c.InnerPawn).FirstOrDefault(p => p?.thingIDNumber == involved.Pawn)
                ?? PawnLookup.Find(involved.Pawn);
            if (pawn is not null && !found.Contains(pawn)) found.Add(pawn);
        }
        return found;
    }

    // The def's own say (RWAIEventExtension.remark) on the def that made the event, or null.
    private static bool? Declared(EventPayload payload) => DefOf(payload)?.GetModExtension<RWAIEventExtension>()?.remark;

    private static Def? DefOf(EventPayload payload) => payload switch
    {
        EventPayload.Incident i => DefDatabase<IncidentDef>.GetNamedSilentFail(i.Def),
        EventPayload.Letter l => DefDatabase<LetterDef>.GetNamedSilentFail(l.Def),
        EventPayload.Message m => DefDatabase<MessageTypeDef>.GetNamedSilentFail(m.Def),
        EventPayload.Thought t => DefDatabase<ThoughtDef>.GetNamedSilentFail(t.Def),
        EventPayload.Interaction i => DefDatabase<InteractionDef>.GetNamedSilentFail(i.Def),
        EventPayload.MentalState m => DefDatabase<MentalStateDef>.GetNamedSilentFail(m.State),
        EventPayload.Tale t => DefDatabase<TaleDef>.GetNamedSilentFail(t.Def),
        _ => null,
    };

    private static string? DefName(EventPayload payload) => payload switch
    {
        EventPayload.Incident i => i.Def,
        EventPayload.Letter l => l.Def,
        EventPayload.Message m => m.Def,
        EventPayload.Thought t => t.Def,
        EventPayload.Interaction i => i.Def,
        EventPayload.MentalState m => m.State,
        EventPayload.Tale t => t.Def,
        _ => null,
    };

    // On the deny list: the def by name, or a message the game built from a listed key.
    private bool Denied(EventPayload payload)
    {
        deniedDefs ??= [.. DefDatabase<RemarkDenyDef>.AllDefsListForReading.SelectMany(d => d.defs)];
        if (DefName(payload) is { } name && deniedDefs.Contains(name)) return true;
        return payload is EventPayload.Message message && Patterns().Any(p => p.Matches(message.Text));
    }

    // The listed message keys as the active language (and English, which an untranslated key falls back to) has them.
    private IReadOnlyList<KeyedPattern> Patterns()
    {
        var active = LanguageDatabase.activeLanguage;
        if (ReferenceEquals(active, patternsLanguage)) return patterns;
        var keys = DefDatabase<RemarkDenyDef>.AllDefsListForReading.SelectMany(d => d.messageKeys).Distinct(StringComparer.Ordinal).ToList();
        var texts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var language in new[] { active, LanguageDatabase.defaultLanguage }.OfType<LoadedLanguage>())
        {
            foreach (var key in keys)
            {
                if (language.TryGetTextFromKey(key, out var text)) _ = texts.Add(text.RawText.StripTags());
            }
        }
        var found = new List<KeyedPattern>();
        foreach (var text in texts)
        {
            if (KeyedPattern.Of(text) is { Parts.Count: > 0 } pattern) found.Add(pattern);
        }
        patterns = found;
        patternsLanguage = active;
        return patterns;
    }
}
