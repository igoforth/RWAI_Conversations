using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// A reply applied on the game thread (CONVERSATION.md 5.5). Every participant is read again first: a dead speaker's
// side takes nothing and its escalation is dropped, a speaker on another map drops the escalation, and a fight whose
// preconditions broke (apart, drafted, downed, in a mental state, not possible both ways) cools to a cold shoulder.
// The lines are stored whatever happened; they play over the pawns only when the reply came soon enough and the two
// are still near each other.
internal static class ConversationApply
{
    // Returns false when the reply held no usable line, so the caller runs vanilla instead.
    public static bool Apply(Conversations service, PendingConversation conversation, JobResult.Conversation result)
    {
        var lines = ConversationLines.Clean(result.Lines, 2, LineBounds.Dyad);
        if (lines.Count == 0) return false;
        var initiator = conversation.Initiator;
        var recipient = conversation.Recipient;
        IReadOnlyList<Pawn> speakers = [initiator, recipient];
        var sides = ConversationEffects.ClampAll(conversation.Sides, result.Sides);
        var bothAlive = Conversations.Alive(initiator) && Conversations.Alive(recipient);
        var sameMap = initiator.Spawned && recipient.Spawned && initiator.Map == recipient.Map;
        var near = sameMap && initiator.Position.InHorDistOf(recipient.Position, Conversations.BubbleRange);
        var fightPossible = near && Composed(initiator) && Composed(recipient)
            && recipient.interactions.SocialFightPossible(initiator) && initiator.interactions.SocialFightPossible(recipient);
        var escalation = ConversationEffects.AtApply(ConversationEffects.Escalation(conversation.Escalations, result.Escalation), bothAlive, fightPossible);
        if (!sameMap) escalation = ConversationEscalation.None;
        var tick = (long)Find.TickManager.TicksGame;

        foreach (var side in sides)
        {
            var from = speakers[side.From];
            var to = speakers[side.To];
            if (Conversations.Alive(from)) Gain(from, to, side);
        }

        switch (escalation)
        {
            case ConversationEscalation.SocialFight:
                recipient.interactions.StartSocialFight(initiator);
                if (conversation.Entry is { } entry)
                {
                    entry.extraSentencePacks ??= [];
                    entry.extraSentencePacks.Add(RulePackDefOf.Sentence_SocialFightStarted);
                }
                break;
            case ConversationEscalation.ColdShoulder:
                var (offended, other) = Offended(conversation);
                service.ColdShoulder(offended, other, tick);
                break;
            default:
                break;
        }

        if (conversation.FightOffered)
        {
            var key = DecisionOdds.Name(DecisionKind.SocialFight);
            var tally = DriftTally.FromJson(conversation.Session.LatestState(DriftTally.StateKind, key)?.PayloadJson)
                .Add(conversation.FightPrior, escalation == ConversationEscalation.SocialFight);
            _ = conversation.Session.SetState(DriftTally.StateKind, key, tally.ToJson());
        }

        var stored = ConversationLines.Tokenize(lines, conversation.Names);
        IReadOnlyList<PawnRef> refs = [Ref(initiator), Ref(recipient)];
        var payload = new EventPayload.Conversation(
            "interaction",
            conversation.Spec.Def,
            conversation.Entry?.LogID,
            conversation.TriggerTick,
            refs[0],
            refs,
            null,
            conversation.Place,
            stored,
            null,
            sides,
            ConversationWords.Of(escalation));
        List<EventPawn> pawns = [new(initiator.thingIDNumber, PawnRole.Doer), new(recipient.thingIDNumber, PawnRole.Subject)];
        pawns.AddRange(conversation.Listeners.Where(l => pawns.TrueForAll(p => p.Pawn != l.Pawn)));
        var severity = ConversationSeverity.Of(conversation.Spec.Severity, escalation, null, sides);
        var seq = AICoreMod.Events?.Record(new EventEnvelope(tick, severity, payload, pawns), conversation.Key) ?? 0;

        var played = bothAlive && near && service.Now - conversation.StartedReal <= Conversations.LateSeconds;
        if (conversation.Entry is { } log)
        {
            service.Logged(log.LogID, new LoggedConversation(refs, stored) { Played = played });
            log.ResetCache();
        }
        if (played)
        {
            service.Overlay.Play(new Playback(conversation.Key, speakers, [.. stored.Select(l => (l.Speaker, GameNames.Render(l.Text)))], conversation.Priority));
        }
        Conversations.Feed.Info($"{conversation.Key} event {seq}: {conversation.Spec.Def} {initiator.LabelShort} and {recipient.LabelShort}, {lines.Count} lines, {string.Join(", ", sides.Select(s => $"{s.From}->{s.To} {s.Thought} {s.Opinion}"))}, {ConversationWords.Of(escalation)}{(played ? "" : ", not played")}");
        return true;
    }

    private static bool Composed(Pawn pawn) => !pawn.Drafted && !pawn.Downed && !pawn.InMentalState;

    // Who turns the cold shoulder: the recipient of a slight or an insult; in chitchat, whichever thinks less of the other.
    private static (Pawn Offended, Pawn Other) Offended(PendingConversation conversation)
    {
        var (a, b) = (conversation.Initiator, conversation.Recipient);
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
