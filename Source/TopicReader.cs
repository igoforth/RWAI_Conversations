using System.Globalization;
using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// What one speaker brings into a conversation, read on the game thread: its profile parts in the current language, what
// stands out about it now, a recent event the listener did not see, how close it is to the listener, and how many items
// it draws under which seed. The worker reads the ledger for the rest (Draw).
internal sealed record TopicPlan(
    int Speaker,
    int Pawn,
    int Listener,
    PawnRecords Records,
    IReadOnlyList<TopicSituation> Situation,
    long? SawSeq,
    double Closeness,
    int Count,
    int Seed);

// The game's side of topic sampling (CONVERSATION.md 16 and 19): the plans read on the game thread, the draw on the
// worker from the speaker's scored events and the plans, the pair's past talks for the "already talked about" line,
// vanilla's chitchat topic, and the labels in the game's language (the RWAI_ConvTopic* keys).
internal static class TopicReader
{
    // how far back something the speaker saw and the listener did not counts, and how near a thing stands out
    public const long SawWindowTicks = DecayPolicy.TicksPerDay;
    public const int SawSeverity = 2;
    public const float NearbyRadius = 5f;
    public const int MinFeelingMood = 5;
    public const string DenyKey = "RWAI_ConvTopicDeny";

    private static LoadedLanguage? phrasesLanguage;
    private static TopicPhrases phrases = TopicPhrases.English;
    private static IReadOnlyList<string> deny = [];

    public static TopicPhrases Phrases
    {
        get
        {
            Refresh();
            return phrases;
        }
    }

    public static IReadOnlyList<string> Deny
    {
        get
        {
            Refresh();
            return deny;
        }
    }

    private static void Refresh()
    {
        var active = LanguageDatabase.activeLanguage;
        if (active is null || ReferenceEquals(active, phrasesLanguage)) return;
        var e = TopicPhrases.English;
        phrases = new TopicPhrases
        {
            Shared = KeyedText.Frame("RWAI_ConvTopicShared", e.Shared),
            ToTell = KeyedText.Frame("RWAI_ConvTopicToTell", e.ToTell),
            SharedPlain = Word("RWAI_ConvTopicSharedPlain", e.SharedPlain),
            ToTellPlain = Word("RWAI_ConvTopicToTellPlain", e.ToTellPlain),
            Want = Word("RWAI_ConvTopicWant", e.Want),
            Fear = Word("RWAI_ConvTopicFear", e.Fear),
            Habit = Word("RWAI_ConvTopicHabit", e.Habit),
            Secret = Word("RWAI_ConvTopicSecret", e.Secret),
            Feeling = Word("RWAI_ConvTopicFeeling", e.Feeling),
            Gear = Word("RWAI_ConvTopicGear", e.Gear),
            Job = Word("RWAI_ConvTopicJob", e.Job),
            Nearby = Word("RWAI_ConvTopicNearby", e.Nearby),
            Urgent = Word("RWAI_ConvTopicUrgent", e.Urgent),
            KnownOf = KeyedText.Frame("RWAI_ConvTopicKnownOf", e.KnownOf),
            ClauseSeparator = SituationReader.Phrases.ClauseSeparator,
        };
        // the active language's words, and English's, which a topic resolved from untranslated rules may still hold
        List<string> words = [.. ChitchatTopics.Words(KeyedText.Text(DenyKey))];
        if (!KeyedText.IsDefaultLanguage && LanguageDatabase.defaultLanguage?.TryGetTextFromKey(DenyKey, out var english) == true)
            words.AddRange(ChitchatTopics.Words(english.RawText));
        deny = words;
        phrasesLanguage = active;
    }

    private static string Word(string key, string english) => KeyedText.Text(key) is { Length: > 0 } text ? text.Trim() : english;

    // Vanilla's chitchat subject: the log entry's own when it can be read, else one the game's rules resolve under the
    // trigger's seed; null when there is none or it is on the deny list.
    public static string? VanillaTopic(PlayLogEntry_Interaction? entry, Pawn initiator, int? logId, long tick)
    {
        string? topic = null;
        try
        {
            if (entry is not null) topic = TopicCapture.Subject(entry, initiator);
            topic ??= TopicCapture.Light(TopicSampler.Seed(logId, tick, initiator.thingIDNumber));
        }
        catch (Exception ex)
        {
            Conversations.Feed.Warning($"Reading the chitchat topic failed: {ex.Message}");
            return null;
        }
        topic = topic?.Trim().TrimEnd('.', '。');
        return ChitchatTopics.Allowed(topic, Deny) ? topic : null;
    }

    // A tie that brings the pair closer than opinion says.
    public static TopicTie Tie(Pawn pawn, Pawn other)
    {
        if (LovePartnerRelationUtility.LovePartnerRelationExists(pawn, other)) return TopicTie.Partner;
        var relations = pawn.GetRelations(other).ToList();
        if (relations.Exists(r => r == PawnRelationDefOf.Parent || r == PawnRelationDefOf.Child || r == PawnRelationDefOf.Sibling || r == PawnRelationDefOf.HalfSibling))
            return TopicTie.CloseKin;
        return relations.Exists(r => r.familyByBloodRelation) ? TopicTie.Kin : TopicTie.None;
    }

    // How close the pawn is to the one it speaks to (TopicWeights.Closeness): its opinion, raised by a tie.
    public static double Closeness(Pawn pawn, Pawn listener) => TopicWeights.Closeness(pawn.relations?.OpinionOf(listener) ?? 0, Tie(pawn, listener));

    // How close the pawn is to the least close of an audience (itself left out); with no one else, a stranger's 0.
    public static double LeastClose(Pawn pawn, IEnumerable<Pawn> audience) =>
        TopicWeights.LeastClose(audience.Where(other => other != pawn).Select(other => Closeness(pawn, other)));

    // The speaker's plan for one listener: count items under seed, what cannot wait (Urgent) among the situational ones.
    // In a group everyone present hears what it brings up, so how willing it is goes by the least close of the audience
    // rather than by the listener alone.
    public static TopicPlan Plan(int speaker, Pawn pawn, Pawn listener, int count, SpeakerFacts facts, LedgerSession session, long tick, int seed,
        IReadOnlyList<TopicSituation> urgent, IEnumerable<Pawn>? audience = null)
    {
        var records = count > 0 && AICoreMod.Profiles is { } profiles ? profiles.PromptRecords(pawn.thingIDNumber) : new PawnRecords(null, null, null, null);
        var closeness = audience is null ? Closeness(pawn, listener) : LeastClose(pawn, audience);
        return new TopicPlan(speaker, pawn.thingIDNumber, listener.thingIDNumber, records,
            count > 0 ? [.. urgent, .. Situation(pawn, facts)] : [], count > 0 ? SawSeq(session, pawn, listener, tick) : null, closeness, count, seed);
    }

    // What cannot wait around the pawn (UrgentTopics), most pressing first: someone it cares for lying downed (not in a
    // bed) within UrgentTopics.Radius on its map, with the time until it bleeds out when that is under a day; a death on
    // its map in the last hours of someone it knew (a fellow of its faction, a relation, anyone it holds an opinion of);
    // enemies about (GenHostility.AnyHostileActiveThreatToPlayer). The talk's own speakers are never the subject. The
    // pawns named are added to `named`, for the job's names.
    public static IReadOnlyList<TopicSituation> Urgent(Pawn pawn, IReadOnlyList<Pawn> speakers, RecentDeaths deaths, long tick, ICollection<Pawn> named)
    {
        if (pawn.MapHeld is not { } map) return [];
        var at = pawn.PositionHeld;
        var moments = new List<UrgentMoment>();
        var subjects = new Dictionary<int, Pawn>();
        foreach (var other in map.mapPawns.AllPawnsSpawned)
        {
            if (other == pawn || !other.RaceProps.Humanlike || other.Dead || !other.Downed || other.InBed() || speakers.Contains(other)) continue;
            if (!other.Position.InHorDistOf(at, UrgentTopics.Radius) || !UrgentTopics.Cares(Closeness(pawn, other))) continue;
            var deathless = ModsConfig.BiotechActive && other.genes?.HasActiveGene(GeneDefOf.Deathless) == true;
            moments.Add(new UrgentMoment(UrgentKind.Downed, other.thingIDNumber, deathless ? null : UrgentTopics.Bleeding(HealthUtility.TicksUntilDeathDueToBloodLoss(other))));
            subjects[other.thingIDNumber] = other;
        }
        foreach (var (id, died) in deaths.On(map.uniqueID, tick))
        {
            if (PawnLookup.Find(id) is not { } dead || speakers.Contains(dead) || !Knew(pawn, dead)) continue;
            moments.Add(new UrgentMoment(UrgentKind.Died, id, Ago: tick - died));
            subjects[id] = dead;
        }
        if (GenHostility.AnyHostileActiveThreatToPlayer(map)) moments.Add(new UrgentMoment(UrgentKind.Threat, map.uniqueID));
        var items = new List<TopicSituation>();
        foreach (var moment in UrgentTopics.Pick(moments))
        {
            if (moment.Kind != UrgentKind.Threat && subjects.TryGetValue(moment.Subject, out var subject) && !named.Contains(subject)) named.Add(subject);
            var text = moment.Kind switch
            {
                UrgentKind.Downed when moment.TicksLeft is { } left => SituationReader.Frame("RWAI_ConvUrgentBleeding", "{0} lies downed nearby, bleeding: about {1} left without tending.",
                    subjects[moment.Subject].LabelShort, left.ToStringTicksToPeriod()),
                UrgentKind.Downed => SituationReader.Frame("RWAI_ConvUrgentDowned", "{0} lies downed nearby.", subjects[moment.Subject].LabelShort),
                UrgentKind.Died => SituationReader.Frame("RWAI_ConvUrgentDied", "{0} died {1}.", subjects[moment.Subject].LabelShort, Ago(moment.Ago)),
                _ => KeyedText.Text("RWAI_ConvUrgentThreat") ?? "Enemies are near; the colony is in danger.",
            };
            items.Add(new TopicSituation(TopicKind.Urgent, UrgentTopics.Key(moment), text));
        }
        return items;
    }

    // Whether the pawn knew the dead: one of its own faction, a relation, or anyone it holds an opinion of.
    private static bool Knew(Pawn pawn, Pawn dead) =>
        (dead.Faction is { } faction && faction == pawn.Faction)
        || pawn.relations?.DirectRelations.Exists(r => r.otherPawn == dead) == true
        || (pawn.relations?.OpinionOf(dead) ?? 0) != 0;

    // What stands out about the pawn now: how it feels (its needs past their thresholds, else a strong mood thought),
    // its weapon or finest garment, what it is doing, and the finest thing near it in the same room.
    public static List<TopicSituation> Situation(Pawn pawn, SpeakerFacts facts)
    {
        var p = SituationReader.Phrases;
        List<TopicSituation> items = [];
        var feeling = facts.Needs.Count > 0
            ? string.Join(p.ListSeparator, facts.Needs)
            : StrongThought(pawn);
        if (!string.IsNullOrWhiteSpace(feeling)) items.Add(new TopicSituation(TopicKind.Feeling, feeling, feeling));
        var gear = pawn.equipment?.Primary as Thing ?? pawn.apparel?.WornApparel.OrderByDescending(a => a.MarketValue).FirstOrDefault();
        if (gear is not null) items.Add(new TopicSituation(TopicKind.Gear, gear.def.defName, gear.LabelNoCount.StripTags()));
        if (facts.Activity is { Length: > 0 } activity && pawn.CurJobDef is { } job)
            items.Add(new TopicSituation(TopicKind.Job, job.defName, activity.Trim().TrimEnd('.', '。')));
        if (Nearby(pawn) is { } thing) items.Add(new TopicSituation(TopicKind.Nearby, thing.def.defName, thing.LabelNoCount.StripTags()));
        return items;
    }

    private static string? StrongThought(Pawn pawn)
    {
        if (pawn.needs?.mood?.thoughts is not { } thoughts) return null;
        var groups = new List<Thought>();
        thoughts.GetDistinctMoodThoughtGroups(groups);
        return groups
            .Select(g => (Thought: g, Offset: thoughts.MoodOffsetOfGroup(g)))
            .Where(t => Math.Abs(t.Offset) >= MinFeelingMood)
            .OrderByDescending(t => Math.Abs(t.Offset))
            .Select(t => t.Thought.LabelCap.ToString().StripTags())
            .FirstOrDefault();
    }

    // The most valuable item or building within NearbyRadius in the pawn's room, walls, rock and plants aside.
    private static Thing? Nearby(Pawn pawn)
    {
        if (!pawn.Spawned || pawn.Map is not { } map) return null;
        var room = pawn.GetRoom();
        return GenRadial.RadialDistinctThingsAround(pawn.Position, map, NearbyRadius, true)
            .Where(t => t != pawn && t.def.category is ThingCategory.Item or ThingCategory.Building
                && t.def.passability != Traversability.Impassable && !t.def.IsBlueprint && !t.def.IsFrame && t.def.building?.isNaturalRock != true
                && (room is null || t.GetRoom() == room))
            .OrderByDescending(t => t.MarketValue)
            .FirstOrDefault();
    }

    // The newest event within SawWindowTicks the pawn took part in and the listener did not: not a conversation or a
    // thought, at SawSeverity or more.
    public static long? SawSeq(LedgerSession session, Pawn pawn, Pawn listener, long tick)
    {
        var since = Math.Max(0, tick - SawWindowTicks);
        var theirs = session.Projection.EventsForPawn(listener.thingIDNumber, since, 100).Select(e => e.Seq).ToHashSet();
        var seen = session.Projection.EventsForPawn(pawn.thingIDNumber, since, 100)
            .FirstOrDefault(e => !theirs.Contains(e.Seq) && e.Kind is not (EventKind.Conversation or EventKind.Thought) && e.Severity >= SawSeverity);
        return seen.Seq > 0 ? seen.Seq : null;
    }

    // The pair's last few talks for the "already talked about" line, newest first: each gist with how long ago, or,
    // for a talk from before gists, its kind.
    public static List<string> Talked(TopicLedger ledger, Pawn a, Pawn b, long tick) => Talked(ledger.Talks(a.thingIDNumber, b.thingIDNumber, tick), tick);

    // A group's last few talks: any two of them talked, each conversation once.
    public static List<string> Talked(TopicLedger ledger, IReadOnlyList<Pawn> group, long tick) =>
        Talked(ledger.GroupTalks([.. group.Select(p => p.thingIDNumber)], tick), tick);

    private static List<string> Talked(IEnumerable<PairTalk> talks, long tick)
    {
        List<string> talked = [];
        foreach (var talk in talks)
        {
            var what = talk.Gist is { Length: > 0 } gist
                ? GameNames.Render(gist)
                : (talk.Def is null ? null : DefDatabase<InteractionDef>.GetNamedSilentFail(talk.Def)?.label) ?? talk.Def;
            if (string.IsNullOrWhiteSpace(what)) continue;
            talked.Add(SituationReader.Frame("RWAI_ConvTalkedItem", "{0} ({1})", what.Trim().TrimEnd('.', '。'), Ago(tick - talk.Tick)));
        }
        return talked;
    }

    public static string Ago(long ticks) => "TimeAgo".Translate(((int)Math.Clamp(ticks, 0, int.MaxValue)).ToStringTicksToPeriodVague()).Resolve();

    // On a worker: each speaker's pool from its plan and its scored events, weighed for its listener and the def, and
    // drawn; an item one speaker drew is not drawn again for the other. Facts are each speaker's pair-knowledge items
    // (PairKnowledge), weighed with the rest. The offers go on the wire in speaker order.
    public static List<(int Speaker, TopicItem Item)> Draw(LedgerSession session, IReadOnlyList<TopicPlan> plans, string def, long tick, TopicLedger told, TopicPhrases labels,
        IReadOnlyDictionary<int, IReadOnlyList<TopicItem>>? facts = null)
    {
        var drawn = new List<(int Speaker, TopicItem Item)>();
        var taken = new HashSet<string>(StringComparer.Ordinal);
        foreach (var plan in plans.Where(p => p.Count > 0).OrderBy(p => p.Speaker))
        {
            IEnumerable<TopicItem> pool = TopicPool.Build(Memories(session, plan, tick), Profile(session, plan), Situation(session, plan, tick), labels);
            if (facts is not null && facts.TryGetValue(plan.Speaker, out var known)) pool = pool.Concat(known);
            var weighted = pool.Select(item => (item, item.Base
                * TopicWeights.Willing(item.Openness, plan.Closeness)
                * TopicWeights.Fit(def, item, plan.Speaker == 0)
                * told.Told(plan.Pawn, plan.Listener, item, tick)));
            foreach (var item in TopicSampler.Draw(weighted, plan.Count, plan.Seed, string.Equals(def, "DeepTalk", StringComparison.Ordinal), taken))
            {
                drawn.Add((plan.Speaker, item));
                _ = taken.Add(item.Id);
            }
        }
        return drawn;
    }

    // The speaker's scored events, each as a line, with its reason when the memory row is in the current language
    // (reasons carry none of their own and are written beside it).
    private static IEnumerable<TopicMemory> Memories(LedgerSession session, TopicPlan plan, long tick)
    {
        var reasons = plan.Records.Memory is not null;
        foreach (var memory in session.Query.TopMemories(plan.Pawn, TopicPool.MemoryLimit, tick, DecayPolicy.Default))
        {
            var stored = memory.Event;
            if (stored.Kind == EventKind.Conversation || SituationReader.What(stored) is not { } what) continue;
            var reason = reasons && memory.Salience.Reason is { Length: > 0 } r ? GameNames.Render(r) : null;
            var age = Math.Max(0, tick - stored.Tick);
            yield return new TopicMemory(stored.Seq, what, reason, memory.Salience.Score, memory.Salience.Decay, memory.Weight,
                age / (double)DecayPolicy.TicksPerDay, Ago(age), stored.Pawns.Any(p => p.Pawn == plan.Listener), memory.Salience.Openness);
        }
    }

    private static TopicProfile Profile(LedgerSession session, TopicPlan plan)
    {
        var records = plan.Records;
        var entries = records.Saga?.Entries ?? [];
        var seqs = entries.Where(e => e.EventSeq is not null).Select(e => e.EventSeq!.Value).ToList();
        var shared = seqs.Count == 0
            ? []
            : session.Query.EventsBySeq(seqs).Where(e => e.Pawns.Any(p => p.Pawn == plan.Listener)).Select(e => e.Seq).ToHashSet();
        // an entry is as open as the pawn judged its event
        List<TopicSagaEntry> saga = [];
        foreach (var e in entries)
        {
            var openness = e.EventSeq is { } scored ? session.Query.LatestSalience(plan.Pawn, scored)?.Openness : null;
            saga.Add(new TopicSagaEntry(e.Tick, e.Text, e.EventSeq is { } seq && shared.Contains(seq), openness));
        }
        return TopicProfile.For(saga, records.Persona, plan.Closeness);
    }

    private static IEnumerable<TopicSituation> Situation(LedgerSession session, TopicPlan plan, long tick)
    {
        foreach (var item in plan.Situation) yield return item;
        if (plan.SawSeq is not { } seq) yield break;
        if (session.Query.EventsBySeq([seq]) is [var stored, ..] && SituationReader.What(stored) is { } what)
            yield return new TopicSituation(TopicKind.Saw, TopicPool.Key(seq), what, Ago(tick - stored.Tick));
    }

    // The drawn item as the payload keeps it: a shared recollection is not news.
    public static TopicRef Ref(int speaker, TopicItem item) => new(speaker, TopicWords.Of(item.Kind), item.Key, !item.Shared);

    public static string Describe(IEnumerable<(int Speaker, TopicItem Item)> drawn) =>
        string.Join(", ", drawn.Select(d => string.Create(CultureInfo.InvariantCulture, $"{d.Speaker}:{d.Item.Id}")));
}
