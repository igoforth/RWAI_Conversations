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

// An event a remark may react to, as the feed wrote it; Place is where it happened. A felt one is a thought about
// another pawn: its thinker is the one speaker and the other pawn the one it is about.
internal sealed record WitnessedEvent(long Seq, EventEnvelope Envelope, EventPlace Place)
{
    public string Bucket => RemarkRules.Bucket(Envelope.Kind);

    public string Label => $"remark on {Envelope.Kind} {Seq}";

    public bool Felt => Envelope.Payload is EventPayload.Thought;
}

// Event remarks on the game thread (CONVERSATION.md 26): the feed tells every event it wrote (Written); one that passes
// RemarkRules.Skip is considered on the next frame: the map's pacing (not for a severe event, RemarkRules.Severe), a
// threat on the map (one remark per RemarkRules.CombatIntervalTicks while it lasts, the strongest of the rest held and
// let go once it ends), the speakers (RemarkRules.Speakers over those who saw or heard it and are free: a chitchat or a
// group talk keeps no one, the remark cuts it short), then a situation of its own, which may queue. When every witness
// is in a conversation that matters the remark tries again each RemarkRules.RetrySeconds for as long as a queued talk
// may wait. A thought about another pawn at RemarkRules.FeltMood or worse takes the same path with its thinker as the
// one speaker (RemarkRules.FeltSkip; not when the thinker spoke of that pawn just now, RemarkAbouts). Every reason a
// remark is not offered goes to the dev feed and the session's counts, a witness's own reason with it.
internal sealed class Remarks(Conversations conversations)
{
    public const double ThreatCheckSeconds = 2;

    private readonly RemarkPacer pacer = new();
    private readonly RemarkHolds<WitnessedEvent> holds = new();
    private readonly RemarkAbouts abouts = new();
    // remarks waiting for a witness to come out of a conversation: since when, and when to try next
    private readonly Dictionary<long, Waiting> waits = [];
    private double nextThreatCheck;
    private LoadedLanguage? patternsLanguage;
    private IReadOnlyList<KeyedPattern> patterns = [];
    private HashSet<string>? deniedDefs;

    private sealed record Waiting(WitnessedEvent Event, bool AfterThreat, double Since, long SinceTick, double Next);

    public RemarkCounts Counts { get; } = new();

    // The newest event that passed the rules, for the dev action that remarks on it on demand.
    public WitnessedEvent? Last { get; private set; }

    // The feed's listener, inside the hook that wrote the event: the event's own facts now, the game's the next frame.
    public void Written(long seq, EventEnvelope envelope)
    {
        // a death is remembered for the urgent topics whether or not anyone remarks on it
        if (envelope.Payload is EventPayload.Death death && envelope.Place is { } at) conversations.Deaths.Died(at.Map, death.Pawn.Id, envelope.Tick);
        // and every harm with a doer, for what the doer is said to have done when a remark is about it
        if (Harmed(envelope.Payload) is { } victim && envelope.Pawns.FirstOrDefault(p => p.Role == PawnRole.Doer) is { Role: PawnRole.Doer } doer)
            conversations.Deeds.Add(new Deed(envelope.Kind, doer.Pawn, victim.Id, victim.Name, PawnLookup.Find(victim.Id)?.Faction == Faction.OfPlayer, envelope.Tick));
        // a talk never answers a talk, and is not counted among the events seen
        if (envelope.Kind == EventKind.Conversation || !Situations.Live || AIConversationsMod.Settings?.ColonistsTalk != true) return;
        var label = $"remark on {envelope.Kind} {seq}";
        // a thought is felt by its thinker, never witnessed
        var felt = envelope.Payload is EventPayload.Thought;
        Counts.Saw(envelope.Place is not null, envelope.Perceived || felt);
        var skip = envelope.Payload is EventPayload.Thought thought
            ? RemarkRules.FeltSkip(thought.Mood, thought.Other is { } other && other.Id != thought.Pawn.Id, Declared(envelope.Payload), Denied(envelope.Payload), envelope.Place is not null)
            : RemarkRules.Skip(envelope.Kind, envelope.Severity, Declared(envelope.Payload), Denied(envelope.Payload), envelope.Place is not null, envelope.Perceived);
        if (skip is not null || envelope.Place is not { } place)
        {
            _ = Skip(label, skip ?? "no place");
            return;
        }
        var witnessed = new WitnessedEvent(seq, envelope, place);
        Last = witnessed;
        // a thought comes inside the hook that made it (a death's thoughts before the death's own event), so its line waits
        // a moment for the witnesses' remark, which it then gives way to
        conversations.Defer(() => _ = Consider(witnessed, afterThreat: false, forced: false), felt ? RemarkRules.FeltDelayTicks : 0);
    }

    // Offers a remark on the event now, or says why not. A forced one (the dev action) skips the pacing, the threat and
    // the budget, never a busy or silent speaker, and never waits.
    public SchedulerVerdict? Consider(WitnessedEvent witnessed, bool afterThreat, bool forced)
    {
        var what = witnessed.Label;
        _ = waits.Remove(witnessed.Seq, out var waited);
        if (Find.Maps.Find(m => m.uniqueID == witnessed.Place.Map) is not { } map) return Skip(what, "its map is gone");
        var tick = (long)Find.TickManager.TicksGame;
        var about = About(witnessed, map);
        if (witnessed.Felt && about.Count == 0) return Skip(what, "the one it is about is gone");
        var perceivers = new List<RemarkPerceiver>();
        var byId = new Dictionary<int, Pawn>();
        // who may speak: those who saw or heard it, or a thought's thinker
        var roles = witnessed.Felt ? witnessed.Envelope.Pawns.Where(p => p.Role == PawnRole.Subject) : witnessed.Envelope.Pawns.Where(p => p.Role is PawnRole.Witness or PawnRole.Heard);
        foreach (var seen in roles)
        {
            if (map.mapPawns.AllHumanlikeSpawned.Find(p => p.thingIDNumber == seen.Pawn) is not { } pawn || byId.ContainsKey(pawn.thingIDNumber)) continue;
            // a thinker who already spoke of that pawn just now (it saw the death, the carry-off) says nothing more
            if (witnessed.Felt && !forced && about.Exists(other => abouts.Recent(pawn.thingIDNumber, other.thingIDNumber, tick)))
                return Skip(what, "the thinker spoke of them just now");
            byId[pawn.thingIDNumber] = pawn;
            var closeness = about.Count == 0 ? 0 : about.Max(other => TopicReader.Closeness(pawn, other));
            var (hold, talk) = Hold(pawn);
            perceivers.Add(new RemarkPerceiver(pawn.thingIDNumber, seen.Role == PawnRole.Witness, hold, closeness, pawn.Position.x, pawn.Position.z, talk));
        }
        if (perceivers.Count == 0) return Skip(what, witnessed.Felt ? "the thinker is not on the map now" : "no witness is on the map now");
        // outside a threat the map's windows pace it (not a death or a severe event); during one only the combat interval,
        // and what that holds back waits as the map's hold candidate
        var severe = RemarkRules.Severe(witnessed.Envelope.Kind, witnessed.Envelope.Severity);
        var threat = !afterThreat && GenHostility.AnyHostileActiveThreatToPlayer(map);
        var mapHeld = threat ? null : pacer.MapHeld(map.uniqueID, witnessed.Bucket, tick);
        switch (RemarkRules.Pacing(threat, severe, forced, mapHeld, threat && pacer.CombatReady(map.uniqueID, tick)))
        {
            case RemarkPacing.Throttled:
                return Skip(what, $"throttled ({mapHeld})");
            case RemarkPacing.Hold:
                return HoldThroughThreat(map, witnessed, "held while a threat is active");
            default:
                break;
        }
        var ids = RemarkRules.Speakers(perceivers, witnessed.Place.X, witnessed.Place.Z);
        if (ids.Count == 0)
        {
            var why = string.Join("; ", perceivers.Where(p => !p.Free).Select(p => $"{byId[p.Pawn].LabelShort} {RemarkRules.Word(p.Hold, p.Talk)}"));
            if (!forced && RemarkRules.Waits(perceivers))
            {
                var now = conversations.Now;
                var since = waited?.Since ?? now;
                var sinceTick = waited?.SinceTick ?? tick;
                if (!RemarkRules.WaitOver(now - since, tick - sinceTick))
                {
                    waits[witnessed.Seq] = new Waiting(witnessed, afterThreat, since, sinceTick, now + RemarkRules.RetrySeconds);
                    if (waited is null) Conversations.Feed.Debug($"{what}: waits for a witness to be free ({why})");
                    return null;
                }
            }
            // during a threat a remark no one was free for may still be the one said once it is over
            if (threat && !forced) return HoldThroughThreat(map, witnessed, $"held while a threat is active, {RemarkCounts.NoneFree} ({why})");
            Counts.NoneWasFree(perceivers);
            return Situations.Skipped(what, $"{RemarkCounts.NoneFree} ({why})");
        }
        if (SituationReader.RemarkSeed(witnessed.Envelope.Payload, afterThreat) is not { } seed) return Skip(what, "nothing to say it with");
        var speakers = ids.Select(id => byId[id]).ToList();
        var perceived = ids.Select((id, i) => new PerceivedBy(i, perceivers.Find(p => p.Pawn == id).Saw, witnessed.Felt)).ToList();
        var spec = speakers.Count == 1 ? ConversationCatalog.EventRemark : ConversationCatalog.EventRemarkPair;
        var verdict = conversations.Situation(spec, speakers, seed, forced: forced, perceived: perceived, about: [.. about.Where(p => p.RaceProps.Humanlike)]);
        if (verdict is null)
        {
            Counts.Skipped("not offered");
            return null;
        }
        if (verdict.Admission == Admission.Decline)
        {
            if (threat && !forced) return HoldThroughThreat(map, witnessed, $"held while a threat is active, declined ({verdict.Reason})");
            Counts.Skipped($"declined ({verdict.Reason})");
            return verdict;
        }
        pacer.Offered(map.uniqueID, witnessed.Bucket, tick, threat);
        abouts.Spoke(ids, about.Select(p => p.thingIDNumber), tick);
        Counts.Offer();
        Conversations.Feed.Debug($"{what}: {verdict.Admission} for {string.Join(" and ", speakers.Select(p => p.LabelShort))} ({string.Join(", ", perceived.Select(p => p.Sense))}){(afterThreat ? ", after the threat" : threat ? ", during a threat" : "")}{(severe ? ", severe" : "")}{(waited is null ? "" : ", after waiting")}");
        return verdict;
    }

    // A remark not said during a threat is the map's hold candidate: kept if it is the strongest, let go once the threat
    // ends (Tick); a weaker one, or the one it replaces, is dropped.
    private SchedulerVerdict? HoldThroughThreat(Map map, WitnessedEvent witnessed, string why)
    {
        var replaced = holds.Hold(map.uniqueID, witnessed, witnessed.Envelope.Severity, witnessed.Envelope.Tick);
        if (ReferenceEquals(replaced, witnessed)) return Skip(witnessed.Label, "a threat is active and a stronger remark waits");
        if (replaced is not null) _ = Skip(replaced.Label, "a threat is active and a stronger remark took its place");
        Counts.Skipped("held while a threat is active");
        Conversations.Feed.Debug($"{witnessed.Label}: {why}");
        return null;
    }

    // Each frame: the remarks waiting for a free witness that are due try again; every few real seconds, the maps holding
    // a remark whose threat has ended let it go.
    public void Tick(double now, long tick)
    {
        if (waits.Count > 0)
        {
            foreach (var due in waits.Values.Where(w => w.Next <= now).ToList()) _ = Consider(due.Event, due.AfterThreat, forced: false);
        }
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
        waits.Clear();
        abouts.Clear();
        Counts.Reset();
        Last = null;
    }

    public string Readout() => $"{Counts.Render()}; {holds.Count} held through a threat, {waits.Count} waiting for a free witness";

    private SchedulerVerdict? Skip(string what, string reason)
    {
        Counts.Skipped(reason);
        return Situations.Skipped(what, reason);
    }

    // What keeps the pawn from saying something now (RemarkRules' WitnessHold order), and the def of the conversation
    // that does. A talk that yields keeps no one.
    private (WitnessHold Hold, string? Talk) Hold(Pawn pawn)
    {
        if (pawn.Faction != Faction.OfPlayer) return (WitnessHold.NotColony, null);
        if (Situations.State(pawn) != SpeakerState.Speaks) return (WitnessHold.CannotSpeak, null);
        if (pawn.InMentalState) return (WitnessHold.InBreak, null);
        if (conversations.Blocking(pawn) is { } talk)
        {
            var spec = talk.Conversation.Spec;
            if (spec.Remark) return (WitnessHold.InRemark, null);
            return (talk.Queued ? WitnessHold.QueuedTalk : WitnessHold.InTalk, spec.Def);
        }
        return conversations.Scheduler.SpeakingFirmly(pawn.thingIDNumber) ? (WitnessHold.InTalk, null) : (WitnessHold.Free, null);
    }

    // The pawns the event happened to (its victim, subject and doer, alive or dead), looked up on the map first.
    private static List<Pawn> About(WitnessedEvent witnessed, Map map)
    {
        var found = new List<Pawn>();
        if (witnessed.Envelope.Payload is EventPayload.Thought { Other: { } other })
        {
            if (PawnOn(other.Id, map) is { } felt) found.Add(felt);
            return found;
        }
        foreach (var involved in witnessed.Envelope.Pawns.Where(p => p.Role is PawnRole.Victim or PawnRole.Subject or PawnRole.Doer).OrderBy(p => p.Role == PawnRole.Victim ? 0 : p.Role == PawnRole.Subject ? 1 : 2))
        {
            if (PawnOn(involved.Pawn, map) is { } pawn && !found.Contains(pawn)) found.Add(pawn);
        }
        return found;
    }

    // A pawn by id: on the map, as a corpse there, or anywhere the game still knows it.
    private static Pawn? PawnOn(int id, Map map) =>
        map.mapPawns.AllPawns.Find(p => p.thingIDNumber == id)
        ?? map.listerThings.ThingsInGroup(ThingRequestGroup.Corpse).OfType<Corpse>().Select(c => c.InnerPawn).FirstOrDefault(p => p?.thingIDNumber == id)
        ?? PawnLookup.Find(id);

    private static PawnRef? Harmed(EventPayload payload) => payload switch
    {
        EventPayload.Death d => d.Pawn,
        EventPayload.Downed d => d.Pawn,
        EventPayload.CarriedOff c => c.Pawn,
        _ => null,
    };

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
