using System.Runtime.CompilerServices;
using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using Verse;

namespace AIConversations;

// The game's side of pair knowledge (CONVERSATION.md 25), behind the "What they know of each other" setting: what
// each speaker of a dyad holds of the other (in a group, the initiator and each other speaker of one another), read
// on the submitting worker (the impression as a fact of the prompt, the facts as topic items the draw weighs), and
// what the reply says they learned, written on a worker after the conversation's event. A text in another language
// than the game's is left out and its holder queued for the translator. Knowledge colours how a talk is voiced: the
// ending is rolled before it and stays as rolled.
internal static class PairKnowledge
{
    // What a conversation asked, kept beside it until its reply applies.
    private sealed record Asked(SupportedLanguage Language, IReadOnlyList<KnowsAsk> Pairs);

    // What the worker read for one conversation: the impressions for the prompt, each speaker's fact items, and the
    // holders whose rows held a text in another language.
    public sealed record Read(IReadOnlyList<PairImpression> Impressions, IReadOnlyDictionary<int, IReadOnlyList<TopicItem>> Facts, IReadOnlyList<int> Stale)
    {
        public static Read None { get; } = new([], new Dictionary<int, IReadOnlyList<TopicItem>>(), []);
    }

    // What Begin hands the worker: the speakers' ids and names, the language and the pairs to ask; null when the
    // setting is off or one speaker talks alone.
    public sealed record Plan(IReadOnlyList<int> Pawns, IReadOnlyList<string> Names, SupportedLanguage Language, IReadOnlyList<KnowsAsk> Asks, TopicPhrases Phrases);

    private static readonly ConditionalWeakTable<PendingConversation, Asked> asked = [];

    // one merge at a time, so two talks of one pair landing together each build on the other's row
    private static readonly Lock merging = new();

    public static bool Enabled => AIConversationsMod.Settings?.PairKnowledge == true;

    // On the game thread, in Begin.
    public static Plan? For(PendingConversation conversation, TopicPhrases phrases)
    {
        var speakers = conversation.Speakers;
        // a remark is a reaction in passing, not a talk that teaches anything
        if (!Enabled || speakers.Count < 2 || conversation.Spec.Remark) return null;
        var language = UpdateLanguage.ActiveLanguage;
        var asks = AcquaintanceRules.Asks(true, Conversations.Hosted, speakers.Count);
        asked.AddOrUpdate(conversation, new Asked(language, asks));
        return new Plan([.. speakers.Select(p => p.thingIDNumber)], [.. speakers.Select(p => p.LabelShort)], language, asks, phrases);
    }

    // On the worker: the row of each of the conversation's pairs (AcquaintanceRules.Pairs: both of a dyad, the
    // initiator's in a group), in the plan's language, names rendered.
    public static Read Gather(LedgerSession session, Plan? plan)
    {
        if (plan is null) return Read.None;
        List<PairImpression> impressions = [];
        Dictionary<int, List<TopicItem>> facts = [];
        List<int> stale = [];
        foreach (var (from, to) in AcquaintanceRules.Pairs(plan.Pawns.Count))
        {
            if (Row(session, plan.Pawns[from], plan.Pawns[to]) is not { } stored) continue;
            if (stored.Mismatched(plan.Language) && !stale.Contains(plan.Pawns[from])) stale.Add(plan.Pawns[from]);
            var row = stored.InLanguage(plan.Language).Map(GameNames.Render);
            if (row.Impression is { Length: > 0 } impression) impressions.Add(new PairImpression(from, to, impression));
            var items = AcquaintanceText.FactItems(row, plan.Pawns[from], TextFrame.Format(plan.Phrases.KnownOf, plan.Names[to]));
            if (items.Count == 0) continue;
            if (!facts.TryGetValue(from, out var held)) facts[from] = held = [];
            held.AddRange(items);
        }
        return new Read(impressions, facts.ToDictionary(f => f.Key, f => (IReadOnlyList<TopicItem>)f.Value), stale);
    }

    // On the game thread: the holders whose rows were left out go to the translator.
    public static void Queue(Read read)
    {
        if (read.Stale.Count == 0 || AICoreMod.Profiles?.Translations is not { } translations) return;
        foreach (var pawn in read.Stale) translations.Stale(pawn);
    }

    // On the game thread, once the conversation's event is recorded at seq: each pair the reply says learned something
    // is merged on a worker against the row as stored then. A dead holder writes nothing; a void ending writes, since
    // the talk happened.
    public static void Apply(PendingConversation conversation, IReadOnlyList<KnowsLearned>? learned, long seq, long tick)
    {
        if (!asked.TryGetValue(conversation, out var ask) || learned is not { Count: > 0 } || seq <= 0) return;
        var speakers = conversation.Speakers;
        var pairs = learned
            .Where(k => ask.Pairs.Contains(new KnowsAsk(k.From, k.To)) && Conversations.Alive(speakers[k.From]))
            .Select(k => (Holder: speakers[k.From].thingIDNumber, Other: speakers[k.To].thingIDNumber, Reply: k))
            .ToList();
        if (pairs.Count == 0) return;
        var session = conversation.Session;
        var names = conversation.Names;
        _ = Task.Run(() =>
        {
            try
            {
                lock (merging)
                {
                    Merge(session, pairs, seq, tick, ask.Language, names);
                }
                Conversations.Feed.Debug($"{conversation.Key}: knowledge {string.Join(", ", pairs.Select(p => $"{p.Holder}->{p.Other}{(p.Reply.Learned is null ? "" : " +fact")}{(p.Reply.Impression is null ? "" : " +impression")}"))}");
            }
            catch (Exception ex)
            {
                Conversations.Feed.Warning($"{conversation.Key}: writing what they learned failed: {ex.Message}");
            }
        });
    }

    // Each pair merged against its row as stored now, written, and kept on the shelf.
    private static void Merge(LedgerSession session, List<(int Holder, int Other, KnowsLearned Reply)> pairs, long seq, long tick, SupportedLanguage language, NameSet names)
    {
        foreach (var (holder, other, reply) in pairs)
        {
            var merged = AcquaintanceRules.Merge(Row(session, holder, other), reply, seq, tick, language, names.Tokenize,
                eventSeq => session.Query.LatestSalience(holder, eventSeq)?.Score);
            if (merged is null) continue;
            _ = session.SetState(Acquaintance.Kind, Acquaintance.Key(holder, other), merged.Clipped().ToJson());
            Shelf.Written(session, holder, other, merged);
        }
    }

    public static Acquaintance? Row(LedgerSession session, int holder, int other) =>
        session.LatestState(Acquaintance.Kind, Acquaintance.Key(holder, other)) is { } row ? Acquaintance.FromJson(row.PayloadJson) : null;

    // Every row a pawn holds, for the Profile tab: read on a worker from the session's latest rows at most every
    // RefreshSeconds while the tab asks, kept current from every write, so drawing never queries SQLite.
    public static class Shelf
    {
        public const double RefreshSeconds = 30;

        private static readonly Lock gate = new();
        private static LedgerSession? loadedFor;
        private static Dictionary<(int Holder, int Other), Acquaintance> rows = [];
        private static DateTime loadedAt = DateTime.MinValue;
        private static bool loading;
        private static readonly Dictionary<(int Holder, int Other), Acquaintance> writtenWhileLoading = [];

        public static IReadOnlyList<(int Other, Acquaintance Row)> Of(int holder)
        {
            if (AICoreMod.Ledger?.Session is not { } session) return [];
            lock (gate)
            {
                if (!loading && (!ReferenceEquals(loadedFor, session) || DateTime.UtcNow - loadedAt > TimeSpan.FromSeconds(RefreshSeconds))) Load(session);
                if (!ReferenceEquals(loadedFor, session)) return [];
                return [.. rows.Where(r => r.Key.Holder == holder && !r.Value.IsEmpty).OrderByDescending(r => r.Value.Tick).Select(r => (r.Key.Other, r.Value))];
            }
        }

        public static void Written(LedgerSession session, int holder, int other, Acquaintance row)
        {
            lock (gate)
            {
                if (ReferenceEquals(loadedFor, session)) rows[(holder, other)] = row;
                if (loading) writtenWhileLoading[(holder, other)] = row;
            }
        }

        private static void Load(LedgerSession session)
        {
            loading = true;
            _ = Task.Run(() =>
            {
                Dictionary<(int, int), Acquaintance> read = [];
                try
                {
                    foreach (var row in session.Query.LatestStates(Acquaintance.Kind))
                    {
                        if (Acquaintance.TryKey(row.Key, out var holder, out var other) && Acquaintance.FromJson(row.PayloadJson) is { } known) read[(holder, other)] = known;
                    }
                }
                catch (Exception ex)
                {
                    Conversations.Feed.Warning($"Reading what pawns know of each other failed: {ex.Message}");
                }
                lock (gate)
                {
                    foreach (var (key, row) in writtenWhileLoading) read[key] = row;
                    writtenWhileLoading.Clear();
                    rows = read;
                    loadedFor = session;
                    loadedAt = DateTime.UtcNow;
                    loading = false;
                }
            });
        }
    }
}
