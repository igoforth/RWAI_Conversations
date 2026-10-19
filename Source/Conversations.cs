using System.Diagnostics;
using System.Globalization;
using System.Text;
using AICore;
using AICore.Conversations;
using AICore.Diagnostics;
using AICore.Ledger;
using AICore.Perception;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// A vanilla interaction the hold intercepted and the conversation that will decide it. Game thread state, except Done
// and JobId, which the submitting worker reads and writes.
internal sealed class PendingConversation
{
    public required string Key { get; init; }
    public required TriggerSpec Spec { get; init; }
    public required InteractionDef Def { get; init; }
    public required Pawn Initiator { get; init; }
    public required Pawn Recipient { get; init; }
    public required LedgerSession Session { get; init; }
    public required long TriggerTick { get; init; }
    public required double StartedReal { get; init; }
    public required int Priority { get; init; }
    public bool Forced { get; init; }
    public PlayLogEntry_Interaction? Entry { get; set; }
    // vanilla's thoughts for the def were skipped while the hold was open
    public bool ThoughtsHeld { get; set; }
    // vanilla's fight roll was skipped (it would have run: the recipient is a spawned humanlike)
    public bool FightHeld { get; set; }
    public IReadOnlyList<SideOptions> Sides { get; set; } = [];
    public IReadOnlyList<ConversationEscalation> Escalations { get; set; } = [];
    public float FightPrior { get; set; }
    public bool FightOffered { get; set; }
    public IReadOnlyList<EventPawn> Listeners { get; set; } = [];
    public string Place { get; set; } = "";
    public NameSet Names { get; set; } = NameSet.Empty;
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public volatile bool Done;
    private long jobId = -1;

    public uint? JobId
    {
        get => Interlocked.Read(ref jobId) is var id && id >= 0 ? (uint)id : null;
        set => Interlocked.Exchange(ref jobId, value is { } id ? id : -1);
    }

    public IReadOnlyList<Pawn> Speakers => [Initiator, Recipient];
}

// What a log entry shows under vanilla's sentence: the speakers as the event named them and the stored lines.
internal sealed record LoggedConversation(IReadOnlyList<PawnRef> Speakers, IReadOnlyList<ConversationLine> Lines)
{
    public bool Played { get; set; }
}

// The conversation feature on the game thread: admission through the scheduler, the request built from the game, the
// job, and the reply applied (ConversationApply) or the held vanilla parts run when it fails. One instance for the
// mod's life; a new ledger session starts it over.
internal sealed class Conversations(ConversationSettings settings)
{
    public const double LocalTimeoutSeconds = 30;
    public const double HostedTimeoutSeconds = 45;
    public const long TimeoutTicks = 7_500;
    // lines play only when the reply lands this soon after the trigger
    public const double LateSeconds = 20;
    public const float BubbleRange = 12f;
    public const long ColdShoulderTicks = 30_000;

    private readonly Dictionary<string, PendingConversation> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<int, LoggedConversation> logged = [];
    private readonly Dictionary<(int Offended, int Other), long> coldShoulders = [];
    private readonly Stopwatch real = Stopwatch.StartNew();
    private ConversationScheduler? scheduler;
    private (ModelProvider, ModelSize)? schedulerFor;
    private LedgerSession? session;
    private int counter;

    public static TraceCategory Feed { get; } = DevLog.Category("Conversations");

    public BubbleOverlay Overlay { get; } = new();

    public double Now => real.Elapsed.TotalSeconds;

    public int PendingCount => pending.Count;

    public ConversationScheduler Scheduler
    {
        get
        {
            var provider = AICoreMod.Settings?.Provider ?? ModelProvider.Local;
            var size = AICoreMod.Settings?.ActiveModelSize ?? ModelSize.SMALL;
            if (scheduler is null || schedulerFor != (provider, size))
            {
                scheduler = new ConversationScheduler(BudgetPolicy.For(provider, size), settings.Rate);
                schedulerFor = (provider, size);
            }
            scheduler.Budget.Rate = settings.Rate;
            return scheduler;
        }
    }

    public static bool Hosted => (AICoreMod.Settings?.Provider ?? ModelProvider.Local) != ModelProvider.Local;

    public SchedulerGate Gate()
    {
        var board = AICoreMod.Client.Monitor.Board;
        static bool Other(JobEntry e) => !string.Equals(e.Kind, "Conversation", StringComparison.Ordinal);
        var limit = AICoreMod.Server?.Transport?.Provider?.Limit;
        return new SchedulerGate(
            AICoreMod.Runtime?.Snapshot.Status == ServerStatus.Online,
            limit is null || string.Equals(limit, "ok", StringComparison.Ordinal),
            AICoreMod.Settings?.RecordEvents ?? true,
            settings.ColonistsTalk && AIConversationsMod.CoreVersionProblem is null,
            board.Queued.Count(Other),
            board.InFlight.Count(Other));
    }

    // The hold's question: may this interaction become a conversation? Admits through the scheduler and returns the
    // pending conversation, or null for vanilla to run untouched.
    public PendingConversation? Offer(Pawn initiator, Pawn recipient, InteractionDef def, bool forced)
    {
        if (ConversationCatalog.For(def.defName) is not { } spec) return null;
        if (AICoreMod.Ledger?.Session is not { } current) return null;
        Sync(current);
        if (initiator.Faction != Faction.OfPlayer || !recipient.RaceProps.Humanlike || !initiator.RaceProps.Humanlike) return null;
        var tick = (long)Find.TickManager.TicksGame;
        var onScreen = SituationReader.OnScreen(initiator) || SituationReader.OnScreen(recipient);
        var selected = SituationReader.Selected(initiator) || SituationReader.Selected(recipient);
        var key = string.Create(CultureInfo.InvariantCulture, $"c{++counter}:{initiator.thingIDNumber}:{recipient.thingIDNumber}");
        var candidate = new ConversationCandidate(
            key, spec.Tier, spec.Severity, [initiator.thingIDNumber, recipient.thingIDNumber],
            Intercepted: true,
            Chitchat: spec.IsChitchat,
            OnScreen: onScreen,
            Selected: selected,
            History: SituationReader.History(initiator, recipient),
            PairKey: ConversationKeys.Pair(spec.Def, initiator.thingIDNumber, recipient.thingIDNumber),
            PairThrottleTicks: spec.PairThrottleTicks,
            Forced: forced);
        var verdict = Scheduler.Offer(candidate, Gate(), Now, tick);
        Feed.Debug($"{spec.Def} {initiator.LabelShort} -> {recipient.LabelShort}: {verdict.Admission} ({verdict.Reason})");
        if (!verdict.Admitted) return null;
        var conversation = new PendingConversation
        {
            Key = key,
            Spec = spec,
            Def = def,
            Initiator = initiator,
            Recipient = recipient,
            Session = current,
            TriggerTick = tick,
            StartedReal = Now,
            Priority = candidate.Priority,
            Forced = forced,
        };
        pending[key] = conversation;
        return conversation;
    }

    // The interaction did not happen (TryInteractWith refused it): the admission is taken back.
    public void Withdraw(PendingConversation conversation)
    {
        conversation.Done = true;
        _ = pending.Remove(conversation.Key);
        Scheduler.Withdraw(conversation.Key, conversation.TriggerTick);
    }

    // The interaction happened and its log entry exists (or, for a forced pair the game would not let talk, none):
    // builds the request on the game thread and submits it from a worker that first reads the shared events.
    public void Begin(PendingConversation conversation)
    {
        var initiator = conversation.Initiator;
        var recipient = conversation.Recipient;
        var spec = conversation.Spec;
        var seed = conversation.Entry?.ToGameStringFromPOV(initiator).StripTags()
            ?? SituationReader.Frame("RWAI_ConvLabeled", "{0}: {1}", new[] { initiator.LabelShort, recipient.LabelShort }.ToCommaList(useAnd: true), conversation.Def.label) + SituationReader.Phrases.FullStop;
        var scene = SituationReader.Scene(initiator);
        conversation.Place = SituationReader.Place(scene);
        var listeners = initiator.Spawned
            ? Witnesses.Around(initiator.Map, initiator.Position, PerceptionKind.Speech, [initiator.thingIDNumber, recipient.thingIDNumber])
            : [];
        conversation.Listeners = listeners;
        var listenerPawns = listeners.Take(SituationReader.MaxListeners)
            .Select(l => initiator.Map?.mapPawns.AllHumanlikeSpawned.FirstOrDefault(p => p.thingIDNumber == l.Pawn))
            .OfType<Pawn>()
            .ToList();
        var lower = Math.Min(initiator.relations?.OpinionOf(recipient) ?? 0, recipient.relations?.OpinionOf(initiator) ?? 0);
        conversation.FightPrior = recipient.RaceProps.Humanlike && recipient.Spawned ? recipient.interactions.SocialFightChance(conversation.Def, initiator) : 0f;
        var tally = DriftTally.FromJson(conversation.Session.LatestState(DriftTally.StateKind, DecisionOdds.Name(DecisionKind.SocialFight))?.PayloadJson);
        conversation.FightOffered = conversation.FightPrior > 0f && DecisionOdds.YesOffered(DecisionKind.SocialFight, conversation.FightPrior, tally);
        conversation.Sides = spec.DyadSides();
        conversation.Escalations = ConversationCatalog.Offered(spec, lower, conversation.FightOffered);
        List<NamedText> names = [.. GameNames.Of(initiator), .. GameNames.Of(recipient), .. listenerPawns.SelectMany(GameNames.Of), .. GameNames.Colony()];
        conversation.Names = new NameSet(names);
        var speakers = new List<ConversationSpeaker>
        {
            Speaker(initiator, recipient, listenerPawns),
            Speaker(recipient, initiator, listenerPawns),
        };
        var fight = conversation.Escalations.Contains(ConversationEscalation.SocialFight) ? new ConversationFight(conversation.FightPrior, DecisionOdds.Floor(DecisionKind.SocialFight)) : null;
        var trigger = new ConversationTrigger("interaction", spec.Def, conversation.Def.label ?? spec.Def, spec.Tier, spec.Severity, seed, null, null, conversation.Sides, conversation.Escalations, fight);
        var phrases = SituationReader.Phrases;
        var sceneText = SituationText.Scene(scene, phrases);
        var sharedSeqs = SituationReader.SharedSeqs(conversation.Session, initiator, recipient, conversation.TriggerTick);
        var listenerWire = listenerPawns.Select(p => new ConversationListener(p.thingIDNumber, p.LabelShort, SituationReader.Activity(p) ?? KeyedText.Text("RWAI_ConvNearby") ?? "nearby")).ToList();
        var lines = LineBounds.Dyad;
        var tick = conversation.TriggerTick;
        _ = Task.Run(() => Submit(conversation, trigger, speakers, listenerWire, sceneText, sharedSeqs, lines, names, tick, phrases));
    }

    private static ConversationSpeaker Speaker(Pawn pawn, Pawn other, IEnumerable<Pawn> listeners) => new(
        pawn.thingIDNumber,
        pawn.LabelShort,
        pawn.gender == Gender.None ? null : pawn.gender.GetLabel(),
        pawn.ageTracker.AgeBiologicalYears,
        SituationReader.Card(pawn),
        SituationText.Speaker(SituationReader.Speaker(pawn, listeners.Prepend(other)), SituationReader.Phrases));

    // On a worker: the shared events' payloads, then the job. A conversation the timeout already settled is not sent.
    private void Submit(PendingConversation conversation, ConversationTrigger trigger, List<ConversationSpeaker> speakers, List<ConversationListener> listeners,
        string scene, IReadOnlyList<long> sharedSeqs, LineBounds lines, List<NamedText> names, long tick, SituationPhrases phrases)
    {
        try
        {
            var shared = "";
            if (sharedSeqs.Count > 0)
            {
                var events = conversation.Session.Query.EventsBySeq(sharedSeqs).OrderByDescending(e => e.Seq);
                shared = SituationText.Events(events.Select(e => SituationReader.Describe(e, tick)).OfType<string>(), SituationText.Measure(scene), phrases);
            }
            if (conversation.Done) return;
            var job = new Job.Conversation(conversation.Key, trigger, speakers, listeners, scene, shared, lines, names);
            var id = AICoreMod.Client.Submit<JobResult.Conversation>(job,
                result => GameThread.Perform(() => Answered(conversation, result)),
                (outcome, reason) => _ = GameThread.Perform(() => Failed(conversation, $"{outcome}: {reason}")));
            if (id is null) _ = GameThread.Perform(() => Failed(conversation, "the job backlog is full"));
            else conversation.JobId = id;
        }
        catch (Exception ex)
        {
            _ = GameThread.Perform(() => Failed(conversation, ex.Message));
        }
    }

    private void Answered(PendingConversation conversation, JobResult.Conversation result)
    {
        if (conversation.Done) return;
        conversation.Done = true;
        _ = pending.Remove(conversation.Key);
        var duration = conversation.Clock.Elapsed;
        Scheduler.Finished(conversation.Key, duration);
        if (!ReferenceEquals(AICoreMod.Ledger?.Session, conversation.Session) || Current.ProgramState != ProgramState.Playing)
        {
            Feed.Info($"{conversation.Key}: the game changed while it was written; dropped");
            return;
        }
        try
        {
            if (!ConversationApply.Apply(this, conversation, result)) Fallback(conversation, "the reply held no lines");
        }
        catch (Exception ex)
        {
            AIConversationsMod.Log.Error($"Applying conversation {conversation.Key} failed: {ex}");
        }
    }

    private void Failed(PendingConversation conversation, string reason)
    {
        if (conversation.Done) return;
        conversation.Done = true;
        _ = pending.Remove(conversation.Key);
        Scheduler.Finished(conversation.Key);
        if (reason.Contains("429", StringComparison.Ordinal) || reason.Contains("limit", StringComparison.OrdinalIgnoreCase) || reason.Contains("throttl", StringComparison.OrdinalIgnoreCase))
            Scheduler.Throttled(Now);
        if (!ReferenceEquals(AICoreMod.Ledger?.Session, conversation.Session)) return;
        Fallback(conversation, reason);
    }

    // What the hold kept from vanilla, run now in vanilla's order: the def's thoughts, the fight roll (and the fight's
    // sentence on the entry), then the Interaction event the log hook left alone. The worker's own outcome ran inside
    // TryInteractWith for every phase 1 def, since none is consequential.
    public static void Fallback(PendingConversation conversation, string reason)
    {
        Feed.Info($"{conversation.Key}: vanilla runs ({reason})");
        var initiator = conversation.Initiator;
        var recipient = conversation.Recipient;
        var def = conversation.Def;
        if (conversation.ThoughtsHeld)
        {
            if (def.initiatorThought is { } mine && Alive(initiator) && Alive(recipient)) Pawn_InteractionsTracker.AddInteractionThought(initiator, recipient, mine);
            if (def.recipientThought is { } theirs && recipient.needs?.mood is not null && Alive(initiator) && Alive(recipient)) Pawn_InteractionsTracker.AddInteractionThought(recipient, initiator, theirs);
        }
        if (conversation.FightHeld && recipient.Spawned && initiator.Spawned && Alive(recipient) && recipient.interactions.CheckSocialFightStart(def, initiator) && conversation.Entry is { } entry)
        {
            entry.extraSentencePacks ??= [];
            entry.extraSentencePacks.Add(RulePackDefOf.Sentence_SocialFightStarted);
            entry.ResetCache();
        }
        if (conversation.Entry is { } logged) _ = InteractionCapture.Record(logged);
    }

    public static bool Alive(Pawn pawn) => pawn is { Dead: false, Destroyed: false };

    // Every frame from the UI update: the overlay's clock, the timeouts and the session.
    public void Tick()
    {
        // Find.TickManager reads Current.Game, which is null at the main menu
        Overlay.Advance(Now, Current.Game?.tickManager?.Paused ?? true);
        if (Current.ProgramState != ProgramState.Playing)
        {
            if (pending.Count > 0 || session is not null) Sync(null);
            return;
        }
        var current = AICoreMod.Ledger?.Session;
        if (!ReferenceEquals(current, session)) Sync(current);
        if (AICoreMod.Server?.Transport?.Provider?.Limit is { } limit) Scheduler.Limit(limit);
        if (pending.Count == 0) return;
        var now = Now;
        var tick = (long)(Current.Game?.tickManager?.TicksGame ?? 0);
        var timeout = Hosted ? HostedTimeoutSeconds : LocalTimeoutSeconds;
        foreach (var conversation in pending.Values.Where(c => now - c.StartedReal >= timeout || tick - c.TriggerTick >= TimeoutTicks).ToList())
        {
            if (conversation.JobId is { } id) AICoreMod.Client.Cancel(id);
            Failed(conversation, "timed out");
        }
    }

    // The pawns waiting for their words, for the overlay's dots.
    public IEnumerable<(Pawn Pawn, double Seconds)> Waiting()
    {
        var now = Now;
        return pending.Values.Where(c => c.Entry is not null || c.Forced).Select(c => (c.Initiator, now - c.StartedReal));
    }

    // A new ledger session (or none): nothing pending carries over and the log index is filled again.
    private void Sync(LedgerSession? current)
    {
        if (ReferenceEquals(current, session)) return;
        foreach (var conversation in pending.Values)
        {
            conversation.Done = true;
            if (conversation.JobId is { } id) AICoreMod.Client.Cancel(id);
        }
        pending.Clear();
        logged.Clear();
        coldShoulders.Clear();
        Overlay.Clear();
        scheduler?.Reset();
        session = current;
        if (current is not null) LoadLogIndex(current);
    }

    // The conversations of the entries still in the play log, read once per session on a worker.
    private void LoadLogIndex(LedgerSession current)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var events = current.Query.EventsByKind(EventKind.Conversation, Verse.PlayLog.Capacity * 2);
                _ = GameThread.Perform(() =>
                {
                    if (!ReferenceEquals(current, session) || Find.PlayLog is null) return;
                    var entries = Find.PlayLog.AllEntries.OfType<PlayLogEntry_Interaction>().ToDictionary(e => e.LogID);
                    foreach (var stored in events)
                    {
                        if (stored.DecodePayload() is not EventPayload.Conversation { LogId: { } logId } c || !entries.TryGetValue(logId, out var entry) || logged.ContainsKey(logId)) continue;
                        logged[logId] = new LoggedConversation(c.Speakers, c.Lines) { Played = true };
                        entry.ResetCache();
                    }
                });
            }
            catch (Exception ex)
            {
                AIConversationsMod.Log.Warning($"Reading the conversations of the play log failed: {ex.Message}");
            }
        });
    }

    public void Logged(int logId, LoggedConversation conversation) => logged[logId] = conversation;

    // The lines a log entry shows under vanilla's sentence, or null; Interaction Bubbles draws log text in a bubble of
    // its own, so with it active an entry the overlay already played keeps vanilla's sentence alone.
    public string? LogText(int logId)
    {
        if (!logged.TryGetValue(logId, out var conversation) || conversation.Lines.Count == 0) return null;
        if (conversation.Played && AIConversationsMod.InteractionBubblesActive) return null;
        var text = new StringBuilder();
        foreach (var line in conversation.Lines)
        {
            var speaker = line.Speaker >= 0 && line.Speaker < conversation.Speakers.Count ? conversation.Speakers[line.Speaker] : null;
            var name = speaker is null ? "?" : GameNames.Directory.Resolve(NameKeys.Pawn(speaker.Id)) ?? speaker.Name;
            text.Append("\n  ").Append(name).Append(": \"").Append(GameNames.Render(line.Text)).Append('"');
        }
        return text.ToString();
    }

    public void ColdShoulder(Pawn offended, Pawn other, long tick) => coldShoulders[(offended.thingIDNumber, other.thingIDNumber)] = tick + ColdShoulderTicks;

    // Whether either pawn refuses random talk with the other.
    public bool Cold(Pawn a, Pawn b)
    {
        if (coldShoulders.Count == 0) return false;
        var tick = (long)Find.TickManager.TicksGame;
        return (coldShoulders.TryGetValue((a.thingIDNumber, b.thingIDNumber), out var until) && tick < until)
            || (coldShoulders.TryGetValue((b.thingIDNumber, a.thingIDNumber), out until) && tick < until);
    }

    public string Readout() => $"{Scheduler.Snapshot(Now).Render()}; {pending.Count} pending, {logged.Count} in the log, {Overlay.Describe()}";

    // Rendered for the dev dump and the feed: "Ada: ..." per line with the names as they read now.
    public static string Render(EventPayload.Conversation c)
    {
        var text = new StringBuilder();
        text.Append(c.Def ?? c.Trigger).Append(": ").AppendJoin(", ", c.Speakers.Select(s => s.Name)).Append(" (").Append(c.Escalation).Append(")\n");
        foreach (var line in c.Lines)
        {
            var speaker = line.Speaker >= 0 && line.Speaker < c.Speakers.Count ? c.Speakers[line.Speaker].Name : "?";
            text.Append("  ").Append(speaker).Append(": ").Append(GameNames.Render(line.Text)).Append('\n');
        }
        foreach (var side in c.Sides ?? []) text.Append("  side ").Append(side.From).Append("->").Append(side.To).Append(": ").Append(side.Thought).Append(' ').Append(side.Opinion).Append('\n');
        return text.ToString();
    }

}
