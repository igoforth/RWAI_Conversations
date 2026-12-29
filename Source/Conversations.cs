using System.Diagnostics;
using System.Globalization;
using System.Text;
using AICore;
using AICore.Conversations;
using AICore.Diagnostics;
using AICore.Ledger;
using AICore.Perception;
using AICore.Profiles;
using AICore.Providers;
using RimWorld;
using Verse;

namespace AIConversations;

// A conversation on its way: a vanilla interaction the hold intercepted, or a situation that accompanies what the game
// did (a fight's aftermath, a mental break, a recruit attempt's result). Speakers run initiator first; a monologue has
// one. Game thread state, except Done and JobId, which the submitting worker reads and writes.
internal sealed class PendingConversation
{
    public required string Key { get; init; }
    public required TriggerSpec Spec { get; init; }
    // the vanilla interaction, or null for a situation
    public InteractionDef? Def { get; init; }
    public required IReadOnlyList<Pawn> Speakers { get; init; }
    public required LedgerSession Session { get; init; }
    public required long TriggerTick { get; init; }
    public required double StartedReal { get; set; }
    public required int Priority { get; init; }
    public bool Forced { get; init; }
    // the beat the situation wrote ("Ada and Bo pick themselves up after their fist fight."), else the def's own
    public string? Seed { get; init; }
    // a remark's speakers' senses of its event, and the pawns it happened to (their stances join each speaker's)
    public IReadOnlyList<PerceivedBy>? Perceived { get; init; }
    public IReadOnlyList<Pawn> About { get; init; } = [];
    // the one of them the prompt carries a card of and the event stores as talked about (a remark's victim or subject)
    public Pawn? AboutPawn { get; set; }
    // whether the situation's moment still holds (a break line's break goes on); null when nothing but the speakers'
    // being together decides
    public Func<bool>? Holds { get; init; }
    // the outcome the game decided before the words: rolled at admission for a romance, proposal or breakup, read
    // from vanilla's settled worker for a recruit attempt; a rolled fight replaces it in Begin
    public ConversationEnding? Ending { get; set; }
    // an ordered romance (Biotech's "try romance"), whose job vanilla's worker reads
    public bool Ordered { get; init; }
    public PlayLogEntry_Interaction? Entry { get; set; }
    // vanilla's thoughts for the def were skipped while the hold was open
    public bool ThoughtsHeld { get; set; }
    // the consequential worker's Interacted was held; it runs on apply (or in the fallback)
    public bool WorkerHeld { get; set; }
    // vanilla's fight roll, made by the hold and held back: true when it started a fight, null when vanilla never got
    // to roll (the recipient was not a spawned humanlike, or the pair was forced without an interaction)
    public bool? FightRoll { get; set; }
    public IReadOnlyList<SideOptions> Sides { get; set; } = [];
    public IReadOnlyList<ConversationEscalation> Escalations { get; set; } = [];
    public LineBounds Lines { get; set; } = LineBounds.Dyad(ConversationCatalog.ChitchatSpec.Budget);
    public IReadOnlyList<EventPawn> Listeners { get; set; } = [];
    public string Place { get; set; } = "";
    public NameSet Names { get; set; } = NameSet.Empty;
    // vanilla's chitchat topic the beat carries, or null when the speakers drew items instead
    public string? VanillaTopic { get; set; }
    // the items drawn for the speakers, in the order the request's topics carry them (written by the worker before the
    // job is submitted, read when the reply applies)
    public IReadOnlyList<(int Speaker, TopicItem Item)> Drawn { get; set; } = [];
    public Stopwatch Clock { get; } = Stopwatch.StartNew();
    public volatile bool Done;
    private long jobId = -1;

    public uint? JobId
    {
        get => Interlocked.Read(ref jobId) is var id && id >= 0 ? (uint)id : null;
        set => Interlocked.Exchange(ref jobId, value is { } id ? id : -1);
    }

    public Pawn Initiator => Speakers[0];

    // the other speaker of a dyad; null for a monologue
    public Pawn? Recipient => Speakers.Count > 1 ? Speakers[1] : null;

    // nothing of vanilla's waits on it: words only, and a failure means no words
    public bool Accompanies => Def is null || !ConversationCatalog.Held.Contains(Spec);

    // a remark may cut it short (TriggerSpec.Yields), unless vanilla's roll made it a fight
    public bool Yields => Spec.Yields && FightRoll != true;
}

// What a log entry shows under vanilla's sentence: the speakers as the event named them and the stored lines.
internal sealed record LoggedConversation(IReadOnlyList<PawnRef> Speakers, IReadOnlyList<ConversationLine> Lines)
{
    public bool Played { get; set; }
}

// The conversation feature on the game thread: admission through the scheduler, the request built from the game, the
// job, and the reply applied (ConversationApply) or the held vanilla parts run when it fails. Interactions the hold
// intercepts are admitted at once or not at all; situations queue for the budget and are taken from the queue each
// frame. One instance for the mod's life; a new ledger session starts it over.
internal sealed class Conversations(ConversationSettings settings)
{
    public const double LocalTimeoutSeconds = 30;
    public const double HostedTimeoutSeconds = 45;
    public const long TimeoutTicks = 7_500;
    public const float BubbleRange = 12f;
    public const long ColdShoulderTicks = 30_000;
    // the conversations a session reads back for the told index and the pairs' past talks
    public const int TopicEvents = 2_000;
    // a fight's two ends (each fighter's state ends) count as one aftermath inside this many ticks
    public const long AftermathTicks = 600;

    private readonly Dictionary<string, PendingConversation> pending = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingConversation> waiting = new(StringComparer.Ordinal);
    private readonly Dictionary<int, LoggedConversation> logged = [];
    private readonly Dictionary<(int Offended, int Other), long> coldShoulders = [];
    private readonly Dictionary<(int Low, int High), long> breakupsHeld = [];
    private readonly Dictionary<(int Low, int High), long> aftermaths = [];
    private readonly List<(long Due, Action Run)> deferred = [];
    private readonly Stopwatch real = Stopwatch.StartNew();
    private readonly GroupPacer groups = new();
    private ConversationScheduler? scheduler;
    private Remarks? remarks;
    private (ModelProvider, ModelSize)? schedulerFor;
    private LedgerSession? session;
    private int counter;

    // What each pawn told whom and what each pair talked about, for this session (TopicLedger).
    public TopicLedger Topics { get; private set; } = new();

    public static TraceCategory Feed { get; } = DevLog.Category("Conversations");

    public BubbleOverlay Overlay { get; } = new();

    // Event remarks: what the feed's events make colonists say (CONVERSATION.md 26).
    public Remarks Remarks => remarks ??= new Remarks(this);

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
        var limit = AICoreMod.Hosts?.Active?.Status.Limit ?? ProviderLimit.Ok;
        var recording = AICoreMod.Settings?.RecordEvents ?? true;
        var enabled = settings.ColonistsTalk && AIConversationsMod.CoreVersionProblem is null;
        var online = AICoreMod.Runtime?.Snapshot.Status == ServerStatus.Online
            && (!enabled || !recording || AICoreMod.NoticeRead(ProviderNotice.ConversationsVersion));
        return new SchedulerGate(
            online,
            limit == ProviderLimit.Ok,
            recording,
            enabled,
            board.Queued.Count(Other),
            board.InFlight.Count(Other));
    }

    // The hold's question: may this interaction become a conversation? Admits through the scheduler and returns the
    // pending conversation, or null for vanilla to run untouched, with the refusal's reason. A romance, proposal or
    // breakup is rolled here, at vanilla's odds, and the roll is the conversation's ending (the dev action may name the
    // ending instead).
    public PendingConversation? Offer(Pawn initiator, Pawn recipient, InteractionDef def, bool forced, out string? refusal, bool ordered = false, ConversationEnding? askedEnding = null)
    {
        refusal = Refusal(initiator, recipient, def, out var spec);
        if (refusal is not null || spec is null || AICoreMod.Ledger?.Session is not { } current) return null;
        var tick = (long)Find.TickManager.TicksGame;
        var key = NextKey(initiator, recipient);
        var candidate = Candidate(key, spec, [initiator, recipient], intercepted: true, forced);
        var verdict = Scheduler.Offer(candidate, Gate(), Now, tick);
        Feed.Debug($"{spec.Def} {initiator.LabelShort} -> {recipient.LabelShort}: {verdict.Admission} ({verdict.Reason})");
        if (!verdict.Admitted)
        {
            refusal = $"the scheduler declined ({verdict.Reason})";
            return null;
        }
        ConversationEnding? ending = null;
        if (spec.Consequential)
        {
            var chance = Outcomes.Chance(spec, initiator, recipient);
            ending = askedEnding ?? ConversationOdds.Roll(spec.Def, chance, Rand.Value);
            Feed.Debug($"{key}: {spec.Def} {(ending is { } e ? ConversationWords.Of(e) : "?")} at {chance:P1}{(askedEnding is null ? "" : " (asked)")}");
        }
        var conversation = new PendingConversation
        {
            Key = key,
            Spec = spec,
            Def = def,
            Speakers = [initiator, recipient],
            Session = current,
            TriggerTick = tick,
            StartedReal = Now,
            Priority = candidate.Priority,
            Forced = forced,
            Ordered = ordered,
            Ending = ending,
        };
        pending[key] = conversation;
        return conversation;
    }

    // Why the interaction is not one this feature voices, or null when the scheduler may weigh it.
    private string? Refusal(Pawn initiator, Pawn recipient, InteractionDef def, out TriggerSpec? spec)
    {
        spec = ConversationCatalog.For(def.defName);
        if (spec is null) return $"{def.defName} is not voiced";
        if (spec.Consequential && !settings.VoiceRomances) return "words for romances, proposals and breakups are off";
        if (AICoreMod.Ledger?.Session is not { } current) return "no ledger session";
        Sync(current);
        if (initiator.Faction != Faction.OfPlayer) return $"{initiator.LabelShort} is not the colony's";
        return recipient.RaceProps.Humanlike && initiator.RaceProps.Humanlike ? null : "a pawn is not humanlike";
    }

    // A situation that accompanies what the game did: admitted now, or queued for the budget and started from Tick
    // once a token and the lane allow; it starts with the speakers as they are then. Returns the verdict for the dev
    // feed.
    public SchedulerVerdict? Situation(TriggerSpec spec, IReadOnlyList<Pawn> speakers, string seed, ConversationEnding? ending = null,
        InteractionDef? def = null, PlayLogEntry_Interaction? entry = null, bool forced = false, Func<bool>? holds = null,
        IReadOnlyList<PerceivedBy>? perceived = null, IReadOnlyList<Pawn>? about = null)
    {
        var what = $"{spec.Def} {string.Join(", ", speakers.Select(p => p.LabelShort))}";
        if (AICoreMod.Ledger?.Session is not { } current || speakers.Count == 0) return Situations.Skipped(what, "no ledger session");
        Sync(current);
        if (!speakers.Any(p => p.Faction == Faction.OfPlayer)) return Situations.Skipped(what, "no speaker is the colony's");
        if (!speakers.All(p => p.RaceProps.Humanlike)) return Situations.Skipped(what, "a speaker is not humanlike");
        var tick = (long)Find.TickManager.TicksGame;
        var key = NextKey(speakers[0], speakers.Count > 1 ? speakers[1] : speakers[0]);
        var candidate = Candidate(key, spec, speakers, intercepted: false, forced);
        var verdict = Scheduler.Offer(candidate, Gate(), Now, tick);
        Feed.Debug($"{what}: {verdict.Admission} ({verdict.Reason})");
        if (verdict.Admission == Admission.Decline) return verdict;
        var conversation = new PendingConversation
        {
            Key = key,
            Spec = spec,
            Def = def,
            Speakers = speakers,
            Session = current,
            TriggerTick = tick,
            StartedReal = Now,
            Priority = candidate.Priority,
            Forced = forced,
            Seed = seed,
            Ending = ending,
            Entry = entry,
            Holds = holds,
            Perceived = perceived,
            About = about ?? [],
        };
        if (verdict.Admitted) Start(conversation);
        else waiting[key] = conversation;
        return verdict;
    }

    private string NextKey(Pawn a, Pawn b) => string.Create(CultureInfo.InvariantCulture, $"c{++counter}:{a.thingIDNumber}:{b.thingIDNumber}");

    // A group's throttle holds its whole set of pawns. A group and a remark wait like chitchat for a speaker in view and a
    // bucket over half full; they follow no event, so their speakers' cooldowns hold them back.
    private static ConversationCandidate Candidate(string key, TriggerSpec spec, IReadOnlyList<Pawn> speakers, bool intercepted, bool forced)
    {
        var (a, b) = (speakers[0], speakers.Count > 1 ? speakers[1] : speakers[0]);
        var pairKey = spec.Group
            ? ConversationKeys.Group(spec.Def, speakers.Select(p => p.thingIDNumber))
            : ConversationKeys.Pair(spec.Def, a.thingIDNumber, b.thingIDNumber);
        return new ConversationCandidate(
            key, spec.Tier, spec.Severity, [.. speakers.Select(p => p.thingIDNumber)],
            Intercepted: intercepted,
            Chitchat: spec.IsChitchat,
            OnScreen: speakers.Any(SituationReader.OnScreen),
            Selected: speakers.Any(SituationReader.Selected),
            History: !spec.Group && a != b && SituationReader.History(a, b),
            PairKey: spec.PairThrottleTicks > 0 ? pairKey : null,
            PairThrottleTicks: spec.PairThrottleTicks,
            Forced: forced,
            // a situation voices what the game just did, which the talk before it may have led to
            FollowsEvent: !intercepted && !spec.Ambient,
            Ambient: spec.Ambient,
            Yields: spec.Yields,
            Interrupts: spec.Remark);
    }

    // Whether the pawn speaks in a conversation on its way: written, or queued for the budget.
    public bool Busy(Pawn pawn) => pending.Values.Concat(waiting.Values).Any(c => !c.Done && c.Speakers.Contains(pawn));

    // The conversation on its way that keeps the pawn from remarking (one that does not yield), and whether it is queued
    // rather than written; null when there is none.
    public (PendingConversation Conversation, bool Queued)? Blocking(Pawn pawn)
    {
        if (pending.Values.FirstOrDefault(c => !c.Done && !c.Yields && c.Speakers.Contains(pawn)) is { } written) return (written, false);
        return waiting.Values.FirstOrDefault(c => !c.Done && !c.Yields && c.Speakers.Contains(pawn)) is { } queued ? (queued, true) : null;
    }

    // The deaths the feed wrote lately, per map, for the urgent topics (UrgentTopics).
    public RecentDeaths Deaths { get; } = new();

    // What pawns did lately to the colony's people (deaths, downings, carry-offs), for a remark's about card.
    public RecentDeeds Deeds { get; } = new();

    // A remark begins: every talk that yields and shares a speaker with it is cut short. One written is cancelled and
    // fails (a held chitchat runs vanilla's parts, a group talk leaves no words), one queued leaves the queue, and one
    // playing stops (its lines stay stored).
    private void CutShort(PendingConversation remark)
    {
        var speakers = remark.Speakers;
        foreach (var talk in pending.Values.Where(c => c != remark && !c.Done && c.Yields && c.Speakers.Any(speakers.Contains)).ToList())
        {
            if (talk.JobId is { } id) AICoreMod.Client.Cancel(id);
            Feed.Debug($"{talk.Key}: {talk.Spec.Def} cut short by {remark.Key}");
            Failed(talk, $"cut short by a remark ({remark.Key})");
        }
        foreach (var talk in waiting.Values.Where(c => c.Yields && c.Speakers.Any(speakers.Contains)).ToList())
        {
            _ = waiting.Remove(talk.Key);
            _ = Scheduler.Unqueue(talk.Key);
            Feed.Debug($"{talk.Key}: {talk.Spec.Def} taken from the queue for {remark.Key}");
        }
        foreach (var key in Overlay.Cut(speakers)) Feed.Debug($"{key}: stopped playing for {remark.Key}");
    }

    // Whether a group talk could be admitted at all now: the gate's switches, before the scan reads the map.
    public bool GroupsOn => Gate() is { Online: true, LimitOk: true, Recording: true, Enabled: true };

    // An admitted situation begins: pending from now, with its real-time clock started now.
    private void Start(PendingConversation conversation)
    {
        conversation.StartedReal = Now;
        if (conversation.Spec.Remark) CutShort(conversation);
        pending[conversation.Key] = conversation;
        try
        {
            Begin(conversation);
        }
        catch (Exception ex)
        {
            AIConversationsMod.Log.Error($"Starting conversation {conversation.Key} failed: {ex}");
            Failed(conversation, "it could not start");
        }
    }

    // The interaction did not happen (TryInteractWith refused it): the admission is taken back.
    public void Withdraw(PendingConversation conversation)
    {
        conversation.Done = true;
        _ = pending.Remove(conversation.Key);
        Scheduler.Withdraw(conversation.Key, conversation.TriggerTick);
    }

    // Runs on the next frame, once the game has finished what it was doing (a fight's two ends both ran), or once the
    // game has run `ticks` more ticks.
    public void Defer(Action action, int ticks = 0) => deferred.Add(((Current.Game?.tickManager?.TicksGame ?? 0) + ticks, action));

    // The conversation can start: its log entry exists (or, for a forced pair the game would not let talk, none).
    // Builds the request on the game thread and submits it from a worker that first reads the shared events.
    public void Begin(PendingConversation conversation)
    {
        var speakers = conversation.Speakers;
        var initiator = conversation.Initiator;
        var recipient = conversation.Recipient;
        var spec = conversation.Spec;
        var tick = conversation.TriggerTick;
        var logId = conversation.Entry?.LogID;
        if (conversation.Ordered) Outcomes.OrderedRomanceStarted(initiator);
        // vanilla's roll made this talk a fight: it no longer yields to a remark
        if (conversation.FightRoll == true && spec.Yields) Scheduler.Firm(conversation.Key, Now);
        // what cannot wait, per speaker (a remark draws nothing, so it reads none)
        var urgentNamed = new List<Pawn>();
        IReadOnlyList<IReadOnlyList<TopicSituation>> urgent = spec.Remark ? [] : [.. speakers.Select(p => TopicReader.Urgent(p, speakers, Deaths, tick, urgentNamed))];
        var anyUrgent = urgent.Any(u => u.Count > 0);
        if (spec.IsChitchat && recipient is not null && TopicSampler.VanillaTopicTurn(logId, tick, anyUrgent))
            conversation.VanillaTopic = TopicReader.VanillaTopic(conversation.Entry, initiator, logId, tick);
        var seed = conversation.Seed
            ?? (conversation.VanillaTopic is { } topic && recipient is not null
                ? SituationReader.BeatTopic(initiator, recipient, topic)
                : SituationReader.Beat(spec.Def, conversation.Def?.label ?? spec.Def, initiator, recipient ?? initiator));
        var scene = SituationReader.Scene(initiator);
        conversation.Place = SituationReader.Place(scene);
        var ids = speakers.Select(p => p.thingIDNumber).ToList();
        var listeners = initiator.Spawned ? Witnesses.Around(initiator.Map, initiator.Position, PerceptionKind.Speech, ids) : [];
        conversation.Listeners = listeners;
        var listenerPawns = listeners.Take(spec.Group ? SituationReader.MaxGroupListeners : SituationReader.MaxListeners)
            .Select(l => initiator.Map?.mapPawns.AllHumanlikeSpawned.FirstOrDefault(p => p.thingIDNumber == l.Pawn))
            .OfType<Pawn>()
            .ToList();
        var lower = recipient is null ? 0 : Math.Min(initiator.relations?.OpinionOf(recipient) ?? 0, recipient.relations?.OpinionOf(initiator) ?? 0);
        var rolled = conversation.FightRoll == true;
        // vanilla's fight roll skips the worker, so a consequential talk the roll took over ends in the fight alone
        if (rolled) conversation.Ending = ConversationEnding.SocialFight;
        conversation.Sides = spec.Sides(speakers.Count);
        conversation.Escalations = ConversationCatalog.Offered(spec, lower, rolled);
        conversation.Lines = ConversationCatalog.Lines(spec, rolled, speakers.Count);
        conversation.AboutPawn = spec.Remark ? conversation.About.FirstOrDefault(p => !speakers.Contains(p)) : null;
        List<NamedText> names = [.. speakers.SelectMany(GameNames.Of), .. listenerPawns.SelectMany(GameNames.Of), .. conversation.About.SelectMany(GameNames.Of),
            .. urgentNamed.SelectMany(GameNames.Of), .. GameNames.Colony(),
        ];
        conversation.Names = new NameSet(names);
        // in a group each speaker's stances name the other speakers only, which keeps five of them inside the local context
        // a remark's speakers also stand toward the ones its event happened to
        IEnumerable<Pawn> others = spec.Group ? speakers : speakers.Concat(listenerPawns).Concat(conversation.About.Where(p => !speakers.Contains(p)));
        var facts = speakers.Select(p => SituationReader.Speaker(p, others)).ToList();
        // a dyad's card tells what its speaker would tell the other; a group's what it would tell the least close of
        // everyone present, listeners included, its origin held to the group's share (GroupRules.OriginChars); a remark
        // is a public moment, so only what its speaker would tell anyone
        IReadOnlyList<Pawn> audience = spec.Group ? [.. speakers, .. listenerPawns] : spec.Remark ? [] : speakers;
        var maxOrigin = spec.Group ? GroupRules.OriginChars(speakers.Count) : ProfileLimits.MaxOrigin;
        var wire = speakers.Select((p, i) => Speaker(p, facts[i], audience, maxOrigin)).ToList();
        IReadOnlyList<TopicPlan> plans = [];
        IReadOnlyList<string> talked = [];
        if (spec.Group)
        {
            var counts = TopicSampler.GroupCounts(speakers.Count, Small);
            plans = [.. speakers.Select((p, i) => TopicReader.Plan(i, p, i == 0 ? speakers[1] : initiator, counts[i], facts[i], conversation.Session, tick, TopicSampler.Seed(logId, tick, p.thingIDNumber), urgent[i], audience))];
            talked = TopicReader.Talked(Topics, speakers, tick);
        }
        else if (recipient is not null && !spec.Remark)
        {
            var (initiatorCount, recipientCount) = conversation.VanillaTopic is null ? TopicSampler.Counts(spec.Def, Small, TopicSampler.Seed(logId, tick, recipient.thingIDNumber)) : (0, 0);
            plans =
            [
                TopicReader.Plan(0, initiator, recipient, initiatorCount, facts[0], conversation.Session, tick, TopicSampler.Seed(logId, tick, initiator.thingIDNumber), urgent[0]),
                TopicReader.Plan(1, recipient, initiator, recipientCount, facts[1], conversation.Session, tick, TopicSampler.Seed(logId, tick, recipient.thingIDNumber), urgent[1]),
            ];
            talked = TopicReader.Talked(Topics, initiator, recipient, tick);
        }
        var label = conversation.Def?.label ?? spec.Def;
        // a group's reply fills only the sides it has a choice in; the fixed ones (an initiator's chitchat) apply as offered
        IReadOnlyList<SideOptions> asked = spec.Group ? [.. conversation.Sides.Where(s => s.HasChoice)] : conversation.Sides;
        // the one a remark is about: its public card, who it is to the colony and what it did to the speakers' people just before
        var about = conversation.AboutPawn is { } aboutPawn
            ? new ConversationAbout(aboutPawn.thingIDNumber, aboutPawn.LabelShort, SituationReader.PublicCard(aboutPawn), aboutPawn.gender == Gender.None ? null : aboutPawn.gender.GetLabel(),
                SituationReader.Side(aboutPawn), [.. Deeds.By(aboutPawn.thingIDNumber, ids, tick).Select(d => SituationReader.Deed(d, tick))])
            : null;
        var trigger = new ConversationTrigger(spec.Trigger, conversation.Def?.defName, label, spec.Tier, ConversationSeverity.Base(spec, conversation.Ending), seed, about,
            asked, conversation.Escalations, conversation.Ending, conversation.Perceived);
        var phrases = SituationReader.Phrases;
        var sceneText = SituationText.Scene(scene, phrases);
        // a remark's own event is its seed, so it reads no other
        var sharedSeqs = recipient is null || spec.Remark ? [] : spec.Group
            ? SituationReader.SharedSeqs(conversation.Session, speakers, conversation.TriggerTick)
            : SituationReader.SharedSeqs(conversation.Session, initiator, recipient, conversation.TriggerTick);
        var listenerWire = listenerPawns.Select(p => new ConversationListener(p.thingIDNumber, p.LabelShort, SituationReader.Activity(p) ?? KeyedText.Text("RWAI_ConvNearby") ?? "nearby")).ToList();
        var lines = conversation.Lines;
        var request = new TopicRequest(plans, talked, Topics, TopicReader.Phrases, PairKnowledge.For(conversation, TopicReader.Phrases));
        _ = Task.Run(() => Submit(conversation, trigger, wire, listenerWire, sceneText, sharedSeqs, lines, tick, phrases, request));
    }

    // The local 2B draws fewer topics (CONVERSATION.md 16.8).
    private static bool Small => (AICoreMod.Settings?.Provider ?? ModelProvider.Local) == ModelProvider.Local && AICoreMod.Settings?.ActiveModelSize == ModelSize.MINI;

    private static ConversationSpeaker Speaker(Pawn pawn, SpeakerFacts facts, IEnumerable<Pawn> audience, int maxOrigin) => new(
        pawn.thingIDNumber,
        pawn.LabelShort,
        pawn.gender == Gender.None ? null : pawn.gender.GetLabel(),
        pawn.ageTracker.AgeBiologicalYears,
        SituationReader.Card(pawn, audience, maxOrigin),
        SituationText.Speaker(facts, SituationReader.Phrases));

    // What the worker draws the topics from: the speakers' plans, the pair's past talks rendered, the told index and the
    // topics' labels.
    private sealed record TopicRequest(IReadOnlyList<TopicPlan> Plans, IReadOnlyList<string> Talked, TopicLedger Told, TopicPhrases Phrases, PairKnowledge.Plan? Knowledge);

    // On a worker: the shared events' payloads and the topics, then the job. A conversation the timeout already settled
    // is not sent.
    private void Submit(PendingConversation conversation, ConversationTrigger trigger, List<ConversationSpeaker> speakers, List<ConversationListener> listeners,
        string scene, IReadOnlyList<long> sharedSeqs, LineBounds lines, long tick, SituationPhrases phrases, TopicRequest topics)
    {
        try
        {
            var shared = "";
            if (sharedSeqs.Count > 0)
            {
                var events = conversation.Session.Query.EventsBySeq(sharedSeqs).OrderByDescending(e => e.Seq);
                shared = SituationText.Events(events.Select(e => SituationReader.Describe(e, tick)).OfType<string>(), SituationText.Measure(scene), phrases);
            }
            // what the speakers know of each other (pair knowledge): impressions for the prompt, facts for the draw
            var known = PairKnowledge.Read.None;
            try
            {
                known = PairKnowledge.Gather(conversation.Session, topics.Knowledge);
                if (known.Stale.Count > 0) _ = GameThread.Perform(() => PairKnowledge.Queue(known));
            }
            catch (Exception ex)
            {
                Feed.Warning($"{conversation.Key}: reading what they know of each other failed: {ex.Message}");
            }
            // a draw that cannot read the ledger leaves the talk to the scene rather than to vanilla
            List<(int Speaker, TopicItem Item)> drawn;
            try
            {
                drawn = TopicReader.Draw(conversation.Session, topics.Plans, conversation.Spec.Def, tick, topics.Told, topics.Phrases, known.Facts);
            }
            catch (Exception ex)
            {
                Feed.Warning($"{conversation.Key}: drawing topics failed: {ex.Message}");
                drawn = [];
            }
            conversation.Drawn = drawn;
            if (drawn.Count > 0 || conversation.VanillaTopic is not null)
                Feed.Debug($"{conversation.Key}: topics {TopicReader.Describe(drawn)}{(conversation.VanillaTopic is { } vanilla ? $", vanilla's {vanilla}" : "")}");
            if (conversation.Done) return;
            var offers = drawn.Select(d => new TopicOffer(d.Speaker, d.Item.Label, d.Item.Text)).ToList();
            var job = new Job.Conversation(conversation.Key, trigger, speakers, listeners, scene, shared, lines, topics.Talked, offers,
                known.Impressions, topics.Knowledge?.Asks ?? []);
            var id = AICoreMod.Client.Submit<JobResult.Conversation>(job,
                result => GameThread.Perform(() => Answered(conversation, result)),
                (outcome, reason) => _ = GameThread.Perform(() => Failed(conversation, $"{outcome}: {reason}")));
            if (id is null) _ = GameThread.Perform(() => Failed(conversation, "the job backlog is full"));
            else
            {
                conversation.JobId = id;
                // cut short (a remark) while it was being sent
                if (conversation.Done) AICoreMod.Client.Cancel(id.Value);
            }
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
            if (ConversationApply.Apply(this, conversation, result)) return;
            if (conversation.Spec.Remark) Remarks.Dropped(conversation, "the reply held no lines");
            Fallback(conversation, "the reply held no lines");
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
        if (conversation.Spec.Remark) Remarks.Dropped(conversation, reason);
        Fallback(conversation, reason);
    }

    // What the hold kept from vanilla, run now in vanilla's order: the def's thoughts, the fight its roll started (and
    // the fight's sentence on the entry) while it can still start, a consequential worker (Outcomes.Fallback), then the
    // Interaction event the log hook left alone. A situation held nothing: its failure only means no words.
    public static void Fallback(PendingConversation conversation, string reason)
    {
        Feed.Info($"{conversation.Key}: {(conversation.Accompanies ? "no words" : "vanilla runs")} ({reason})");
        if (conversation.Accompanies || conversation.Recipient is not { } recipient) return;
        var initiator = conversation.Initiator;
        var def = conversation.Def!;
        if (conversation.ThoughtsHeld)
        {
            if (def.initiatorThought is { } mine && Alive(initiator) && Alive(recipient)) Pawn_InteractionsTracker.AddInteractionThought(initiator, recipient, mine);
            if (def.recipientThought is { } theirs && recipient.needs?.mood is not null && Alive(initiator) && Alive(recipient)) Pawn_InteractionsTracker.AddInteractionThought(recipient, initiator, theirs);
        }
        if (ConversationEffects.FightOnFallback(conversation.FightRoll, Alive(initiator) && Alive(recipient), ConversationApply.FightPossible(initiator, recipient)))
            ConversationApply.StartFight(conversation);
        var letter = conversation.WorkerHeld && conversation.FightRoll != true ? Outcomes.Fallback(conversation) : null;
        if (conversation.Entry is { } logged) _ = InteractionCapture.Record(logged);
        letter?.Send(conversation);
    }

    public static bool Alive(Pawn pawn) => pawn is { Dead: false, Destroyed: false };

    // Every frame from the UI update: the overlay's clock, what was deferred, the queued situations, the timeouts and the
    // session.
    public void Tick()
    {
        // Find.TickManager reads Current.Game, which is null at the main menu
        Overlay.Advance(Now, Current.Game?.tickManager?.Paused ?? true);
        if (Current.ProgramState != ProgramState.Playing)
        {
            if (pending.Count > 0 || waiting.Count > 0 || session is not null) Sync(null);
            deferred.Clear();
            return;
        }
        var current = AICoreMod.Ledger?.Session;
        if (!ReferenceEquals(current, session)) Sync(current);
        if (AICoreMod.Hosts?.Active?.Status.Limit is { } limit) Scheduler.Limit(limit);
        var now = Now;
        var tick = (long)(Current.Game?.tickManager?.TicksGame ?? 0);
        RunDeferred(tick);
        if (waiting.Count > 0) TakeWaiting(now, tick);
        GroupTalk.Scan(this, groups, now, tick);
        Remarks.Tick(now, tick);
        if (pending.Count == 0) return;
        var timeout = Hosted ? HostedTimeoutSeconds : LocalTimeoutSeconds;
        foreach (var conversation in pending.Values.Where(c => now - c.StartedReal >= timeout || tick - c.TriggerTick >= TimeoutTicks).ToList())
        {
            if (conversation.JobId is { } id) AICoreMod.Client.Cancel(id);
            Failed(conversation, "timed out");
        }
    }

    private void RunDeferred(long tick)
    {
        if (deferred.Count == 0) return;
        var run = deferred.Where(d => d.Due <= tick).Select(d => d.Run).ToList();
        if (run.Count == 0) return;
        _ = deferred.RemoveAll(d => d.Due <= tick);
        foreach (var action in run)
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                AIConversationsMod.LogOnce("deferred", $"A conversation trigger failed: {ex}");
            }
        }
    }

    // The queued situations the scheduler now lets go, each begun with its speakers as they are now; the ones it shed
    // or let expire are forgotten.
    private void TakeWaiting(double now, long tick)
    {
        foreach (var key in waiting.Keys.Where(k => !Scheduler.IsQueued(k)).ToList())
        {
            if (waiting.Remove(key, out var gone) && gone.Spec.Remark) Remarks.Dropped(gone, "the queue let it expire");
        }
        while (waiting.Count > 0 && Scheduler.TakeQueued(Gate(), now, tick) is { } candidate)
        {
            if (!waiting.Remove(candidate.Key, out var conversation))
            {
                Scheduler.Finished(candidate.Key);
                continue;
            }
            if (!conversation.Speakers.All(Alive) || conversation.Holds?.Invoke() == false)
            {
                var why = conversation.Speakers.All(Alive) ? "its moment passed" : "a speaker died";
                Feed.Debug($"{conversation.Key}: {conversation.Spec.Def} dropped from the queue, {why}");
                if (conversation.Spec.Remark) Remarks.Dropped(conversation, why);
                Scheduler.Withdraw(candidate.Key, tick);
                continue;
            }
            Start(conversation);
        }
    }

    // A breakup the pair talked out keeps their next one away for a while (the chat loop's pick weighs it 0).
    public void HoldBreakup(Pawn a, Pawn b, long until) => breakupsHeld[Pair(a, b)] = until;

    public bool BreakupHeld(Pawn a, Pawn b) =>
        breakupsHeld.Count > 0 && breakupsHeld.TryGetValue(Pair(a, b), out var until) && Find.TickManager.TicksGame < until;

    // Whether this fight's aftermath was already offered (each fighter's state ends on its own).
    public bool AftermathSeen(Pawn a, Pawn b, long tick)
    {
        var pair = Pair(a, b);
        if (aftermaths.TryGetValue(pair, out var at) && tick - at < AftermathTicks) return true;
        aftermaths[pair] = tick;
        return false;
    }

    private static (int Low, int High) Pair(Pawn a, Pawn b) =>
        a.thingIDNumber < b.thingIDNumber ? (a.thingIDNumber, b.thingIDNumber) : (b.thingIDNumber, a.thingIDNumber);

    // The pawns waiting for their words, for the overlay's dots.
    public IEnumerable<(Pawn Pawn, double Seconds)> Waiting()
    {
        var now = Now;
        return pending.Values.Where(c => c.Entry is not null || c.Forced || c.Accompanies).Select(c => (c.Initiator, now - c.StartedReal));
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
        waiting.Clear();
        logged.Clear();
        Topics = new TopicLedger();
        coldShoulders.Clear();
        breakupsHeld.Clear();
        aftermaths.Clear();
        deferred.Clear();
        Overlay.Clear();
        scheduler?.Reset();
        groups.Reset();
        Remarks.Reset();
        Deaths.Clear();
        Deeds.Clear();
        session = current;
        if (current is not null) LoadLogIndex(current);
    }

    // The session's conversations, read once on a worker as the session opens: the told index and the pairs' past talks
    // from the newest TopicEvents, which replace the empty index the session started with, and the lines of the
    // entries still in the play log.
    private void LoadLogIndex(LedgerSession current)
    {
        _ = Task.Run(() =>
        {
            try
            {
                var events = current.Query.EventsByKind(EventKind.Conversation, Math.Max(TopicEvents, Verse.PlayLog.Capacity * 2));
                var read = TopicLedger.From(events);
                _ = GameThread.Perform(() =>
                {
                    if (!ReferenceEquals(current, session)) return;
                    Topics = read;
                    Feed.Debug($"topic index read: {read.Count} tellings and talks from {events.Count} conversations");
                    if (Find.PlayLog is null) return;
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

    // The lines a log entry shows under vanilla's sentence, or null: speech in quotes, a thought in italics without
    // them (a held worker's letter opens with this text, so it shows them the same way). Interaction Bubbles draws log
    // text in a bubble of its own, so with it active an entry the overlay already played keeps vanilla's sentence alone.
    public string? LogText(int logId)
    {
        if (!logged.TryGetValue(logId, out var conversation) || conversation.Lines.Count == 0) return null;
        if (conversation.Played && AIConversationsMod.InteractionBubblesActive) return null;
        var text = new StringBuilder();
        foreach (var line in conversation.Lines)
        {
            var speaker = line.Speaker >= 0 && line.Speaker < conversation.Speakers.Count ? conversation.Speakers[line.Speaker] : null;
            var name = speaker is null ? "?" : GameNames.Directory.Resolve(NameKeys.Pawn(speaker.Id)) ?? speaker.Name;
            text.Append("\n  ").Append(name).Append(": ");
            if (line.Thought == true) text.Append("<i>").Append(GameNames.Render(line.Text)).Append("</i>");
            else text.Append('"').Append(GameNames.Render(line.Text)).Append('"');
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

    public string Readout() => $"{Scheduler.Snapshot(Now).Render()}; {pending.Count} pending, {waiting.Count} waiting, {logged.Count} in the log, {Overlay.Describe()}";

    // Rendered for the dev dump and the feed: "Ada: ..." per line, "Ada (thought): ..." for a thought, with the names
    // as they read now.
    public static string Render(EventPayload.Conversation c)
    {
        var text = new StringBuilder();
        text.Append(c.Def ?? c.Trigger).Append(": ").AppendJoin(", ", c.Speakers.Select(s => s.Name)).Append(" (").Append(c.Escalation).Append(c.Ending is { } ending ? $", {ending}" : "").Append(")\n");
        if (c.Gist is { } gist) text.Append("  gist: ").Append(GameNames.Render(gist)).Append('\n');
        if (c.Topics is { Count: > 0 } used) text.Append("  topics: ").AppendJoin(", ", used.Select(t => $"{t.Speaker}:{t.Kind}:{t.Key}{(t.Told ? " told" : "")}")).Append('\n');
        foreach (var line in c.Lines)
        {
            var speaker = line.Speaker >= 0 && line.Speaker < c.Speakers.Count ? c.Speakers[line.Speaker].Name : "?";
            text.Append("  ").Append(speaker).Append(line.Thought == true ? " (thought): " : ": ").Append(GameNames.Render(line.Text)).Append('\n');
        }
        foreach (var side in c.Sides ?? []) text.Append("  side ").Append(side.From).Append("->").Append(side.To).Append(": ").Append(side.Thought).Append(' ').Append(side.Opinion).Append('\n');
        return text.ToString();
    }

}
