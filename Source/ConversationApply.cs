using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// A reply applied on the game thread (CONVERSATION.md 5.5), for a dyad or a monologue. Every participant is read again
// first: a dead speaker's side takes nothing and its escalation is dropped, a speaker on another map drops the escalation, and a fight whose
// preconditions broke (apart, drafted, downed, in a mental state, not possible both ways) cools to a cold shoulder.
// A fight vanilla's roll started is the outcome whatever the reply says. The lines are stored whatever happened; they
// play over the pawns while the speakers are still near each other and the moment holds (ConversationPlayback: an
// interaction's reply only inside its late cut, a situation's whenever it lands before the timeout), and a fight then
// starts once the last line has played. A romance, proposal or breakup applies the outcome the game rolled through its
// held worker (Outcomes), and the worker's letter arrives with the lines on its log entry.
internal static class ConversationApply
{
    // Returns false when the reply held no usable line, so the caller runs vanilla instead.
    public static bool Apply(Conversations service, PendingConversation conversation, JobResult.Conversation result)
    {
        var speakers = conversation.Speakers;
        var lines = ConversationLines.Clean(result.Lines, speakers.Count, conversation.Lines);
        if (lines.Count == 0) return false;
        var initiator = conversation.Initiator;
        var recipient = conversation.Recipient;
        var sides = ConversationEffects.ClampAll(conversation.Sides, result.Sides);
        var allAlive = speakers.All(Conversations.Alive);
        var sameMap = speakers.All(p => p.Spawned && p.Map == initiator.Map);
        var near = sameMap && speakers.All(p => p.Position.InHorDistOf(initiator.Position, Conversations.BubbleRange));
        var escalation = ConversationEscalation.None;
        if (recipient is not null)
        {
            var chosen = ConversationEffects.Escalation(conversation.Escalations, result.Escalation, conversation.FightRoll == true);
            escalation = ConversationEffects.AtApply(chosen, allAlive, FightPossible(initiator, recipient));
            if (!sameMap) escalation = ConversationEscalation.None;
        }
        var tick = (long)Find.TickManager.TicksGame;
        var played = ConversationPlayback.Plays(conversation.Accompanies, service.Now - conversation.StartedReal, allAlive && near, conversation.Holds?.Invoke() ?? true);

        foreach (var side in sides)
        {
            var from = speakers[side.From];
            if (Conversations.Alive(from)) Gain(from, speakers[side.To], side);
        }
        // the outcome the game rolled, through the held worker; a talked-out breakup's deep talk is the code's own
        var resolved = Outcomes.Apply(service, conversation);
        foreach (var side in resolved.Sides)
        {
            var from = speakers[side.From];
            if (Conversations.Alive(from)) Gain(from, speakers[side.To], side);
        }
        IReadOnlyList<ConversationSide> storedSides = [.. sides, .. resolved.Sides];

        switch (escalation)
        {
            case ConversationEscalation.SocialFight when !played:
                StartFight(conversation);
                break;
            case ConversationEscalation.ColdShoulder:
                ColdShoulder(service, conversation, tick);
                break;
            default:
                break;
        }

        var stored = ConversationLines.Tokenize(lines, conversation.Names);
        IReadOnlyList<PawnRef> refs = [.. speakers.Select(Ref)];
        var gist = result.Gist is { Length: > 0 } said ? conversation.Names.Tokenize(said) : null;
        // the items the lines touched, as the told index keeps them; an index the request did not offer is passed over
        var drawn = conversation.Drawn;
        IReadOnlyList<TopicRef> topics = [.. (result.Used ?? []).Where(i => i >= 0 && i < drawn.Count).Select(i => TopicReader.Ref(drawn[i].Speaker, drawn[i].Item))];
        var payload = new EventPayload.Conversation(
            conversation.Spec.Trigger,
            conversation.Def?.defName,
            conversation.Entry?.LogID,
            conversation.TriggerTick,
            refs[0],
            refs,
            null,
            conversation.Place,
            stored,
            storedSides,
            ConversationWords.Of(escalation),
            gist,
            topics.Count > 0 ? topics : null,
            resolved.Ending);
        List<EventPawn> pawns = [new(initiator.thingIDNumber, PawnRole.Doer), .. speakers.Skip(1).Select(p => new EventPawn(p.thingIDNumber, PawnRole.Subject))];
        pawns.AddRange(conversation.Listeners.Where(l => pawns.TrueForAll(p => p.Pawn != l.Pawn)));
        var outcome = resolved.Ending is Outcomes.Void ? null : conversation.Ending;
        var severity = ConversationSeverity.Of(ConversationSeverity.Base(conversation.Spec, outcome), escalation, storedSides);
        var seq = AICoreMod.Events?.Record(new EventEnvelope(tick, severity, payload, pawns), conversation.Key) ?? 0;
        service.Topics.Add(payload);

        if (conversation.Entry is { } log)
        {
            service.Logged(log.LogID, new LoggedConversation(refs, stored) { Played = played });
            log.ResetCache();
        }
        // the letter the held worker composed, now that its entry shows the lines
        resolved.Letter?.Send(conversation);
        if (played)
        {
            service.Overlay.Play(new Playback(conversation.Key, speakers, [.. stored.Select(l => (l.Speaker, GameNames.Render(l.Text)))], conversation.Priority)
            {
                Finished = escalation == ConversationEscalation.SocialFight ? () => FightAfterLines(service, conversation) : null,
            });
        }
        Conversations.Feed.Info($"{conversation.Key} event {seq}: {conversation.Spec.Def} {string.Join(" and ", speakers.Select(p => p.LabelShort))}, {lines.Count} lines, {string.Join(", ", storedSides.Select(s => $"{s.From}->{s.To} {s.Thought} {s.Opinion}"))}, {ConversationWords.Of(escalation)}{(resolved.Ending is { } ending ? $", {ending}" : "")}{(played ? "" : ", not played")}, gist {result.Gist ?? "none"}, used {string.Join(", ", topics.Select(t => $"{t.Speaker}:{t.Kind}:{t.Key}"))}");
        return true;
    }

    private static bool Composed(Pawn pawn) => !pawn.Drafted && !pawn.Downed && !pawn.InMentalState;

    // Whether the two can come to blows now: near each other on one map, composed, and a fight possible both ways.
    public static bool FightPossible(Pawn initiator, Pawn recipient) =>
        initiator.Spawned && recipient.Spawned && initiator.Map == recipient.Map
        && initiator.Position.InHorDistOf(recipient.Position, Conversations.BubbleRange)
        && Composed(initiator) && Composed(recipient)
        && recipient.interactions.SocialFightPossible(initiator) && initiator.interactions.SocialFightPossible(recipient);

    // The fight as vanilla starts it, the recipient against the initiator, with its sentence on the log entry.
    public static void StartFight(PendingConversation conversation)
    {
        if (conversation.Recipient is not { } recipient) return;
        recipient.interactions.StartSocialFight(conversation.Initiator);
        if (conversation.Entry is not { } entry) return;
        entry.extraSentencePacks ??= [];
        entry.extraSentencePacks.Add(RulePackDefOf.Sentence_SocialFightStarted);
        entry.ResetCache();
    }

    // The last line has played: the fight starts, checked once more, unless the game moved on meanwhile.
    private static void FightAfterLines(Conversations service, PendingConversation conversation)
    {
        if (!ReferenceEquals(AICoreMod.Ledger?.Session, conversation.Session) || Current.ProgramState != ProgramState.Playing) return;
        if (conversation.Recipient is not { } recipient) return;
        var initiator = conversation.Initiator;
        var now = ConversationEffects.AtApply(ConversationEscalation.SocialFight, Conversations.Alive(initiator) && Conversations.Alive(recipient), FightPossible(initiator, recipient));
        Conversations.Feed.Info($"{conversation.Key}: after the lines, {ConversationWords.Of(now)}");
        if (now == ConversationEscalation.SocialFight) StartFight(conversation);
        else if (now == ConversationEscalation.ColdShoulder) ColdShoulder(service, conversation, Find.TickManager.TicksGame);
    }

    private static void ColdShoulder(Conversations service, PendingConversation conversation, long tick)
    {
        var (offended, other) = Offended(conversation);
        service.ColdShoulder(offended, other, tick);
    }

    // Who turns the cold shoulder: the recipient of a slight or an insult; in chitchat, whichever thinks less of the other.
    private static (Pawn Offended, Pawn Other) Offended(PendingConversation conversation)
    {
        var (a, b) = (conversation.Initiator, conversation.Recipient ?? conversation.Initiator);
        if (!conversation.Spec.IsChitchat) return (b, a);
        return (a.relations?.OpinionOf(b) ?? 0) < (b.relations?.OpinionOf(a) ?? 0) ? (a, b) : (b, a);
    }

    // The side's thought as AddInteractionThought gains one, with the model's opinion in place of the stage's: the
    // offset and the mood power scaled by the other pawn's SocialImpact. Chitchat stays vanilla's cumulative +0.66.
    // KindWords and Insulted bring their 2-day mood memory only at an opinion of 10 or more in magnitude.
    private static void Gain(Pawn pawn, Pawn other, ConversationSide side)
    {
        var tag = ConversationWords.Thought(side.Thought);
        if (tag == ConversationThought.None || pawn.needs?.mood is null) return;
        if (ConversationWords.DefName(tag) is not { } defName || DefDatabase<ThoughtDef>.GetNamedSilentFail(defName) is not { } def) return;
        if (tag == ConversationThought.Chitchat)
        {
            Pawn_InteractionsTracker.AddInteractionThought(pawn, other, def);
            return;
        }
        var impact = other.GetStatValue(StatDefOf.SocialImpact);
        var thought = (Thought_Memory)ThoughtMaker.MakeThought(def);
        thought.moodPowerFactor = impact;
        if (thought is Thought_MemorySocial social) social.opinionOffset = side.Opinion * impact;
        ThoughtFollowUp.Suppressed = ConversationWords.KeepsMoodSideEffect(tag, side.Opinion) ? null : def.thoughtToMake;
        try
        {
            pawn.needs.mood.thoughts.memories.TryGainMemory(thought, other);
        }
        finally
        {
            ThoughtFollowUp.Suppressed = null;
        }
    }

    private static PawnRef Ref(Pawn pawn) => new(pawn.thingIDNumber, pawn.LabelShort, pawn.gender == Gender.None ? null : pawn.gender.GetLabel());
}
