using AICore.Conversations;
using RimWorld;
using Verse;

namespace AIConversations;

// While set (game thread, around one held worker's call), the romance's SuccessChance and the proposal's
// AcceptanceChance answer the branch the game already rolled: 2 for yes, -1 for no, so the worker's own
// Rand.Value < chance always takes it.
internal static class ForcedOutcome
{
    [ThreadStatic]
    private static bool? yes;

    public static bool? Yes
    {
        get => yes;
        set => yes = value;
    }
}

// A letter a held worker composed, sent once the lines are on its log entry, so it carries the dialogue: the entry's
// text as vanilla's TryInteractWith sends it, then the worker's own text.
internal sealed record HeldLetter(string? Label, string? Text, LetterDef Def, LookTargets? Look)
{
    public void Send(PendingConversation conversation)
    {
        var body = conversation.Entry?.ToGameStringFromPOV(conversation.Initiator) ?? "";
        if (!string.IsNullOrEmpty(Text)) body = body.Length == 0 ? Text : body + "\n\n" + Text;
        Find.LetterStack.ReceiveLetter(Label, body, Def, Look ?? (LookTargets)conversation.Initiator);
    }
}

// What a consequential conversation left: the payload's ending word, the letter its worker composed, and the sides a
// talked-out breakup gives both (the code's, not the model's).
internal sealed record Resolved(string? Ending, HeldLetter? Letter, IReadOnlyList<AICore.Ledger.ConversationSide> Sides);

// The romance, proposal and breakup (CONVERSATION.md 9.2 under roll-first, 17): the chance is vanilla's own, rolled
// once at admission (Conversations.Offer); the hold kept the worker; the reply's words are written toward the roll;
// and here the worker runs on exactly the rolled branch (ForcedOutcome), its rule packs join the held log entry and
// its letter waits for the lines. When the pair's state no longer allows it (a partner died, they became lovers some
// other way) the outcome is void and nothing applies. A breakup the roll talked out runs no worker: both get a deep
// talk at the low end and the pair's next breakup waits. Game thread only.
internal static class Outcomes
{
    // vanilla's Interacted sets the initiator's romanceEnableTick this far ahead on an ordered romance
    public const int OrderedRomanceCooldownTicks = 900_000;
    public const string Void = "void";
    public const string ProposalRejectedBrokeUp = "proposal_rejected_broke_up";

    public static double Chance(TriggerSpec spec, Pawn initiator, Pawn recipient) => spec.Def switch
    {
        "RomanceAttempt" => InteractionWorker_RomanceAttempt.SuccessChance(initiator, recipient),
        "MarriageProposal" => InteractionWorker_MarriageProposal.AcceptanceChance(initiator, recipient),
        "Breakup" => ConversationOdds.BreakupGoesAhead(initiator.relations?.OpinionOf(recipient) ?? 0),
        _ => 1,
    };

    // An ordered romance's cooldown, set as vanilla's worker sets it while the try-romance job runs: the worker itself
    // runs later, when that job has ended.
    public static void OrderedRomanceStarted(Pawn initiator)
    {
        if (initiator.relations is { } relations) relations.romanceEnableTick = Find.TickManager.TicksGame + OrderedRomanceCooldownTicks;
    }

    // Whether the rolled outcome can still apply: both alive, and the relation the def needs as it was.
    public static bool StillPossible(TriggerSpec spec, Pawn initiator, Pawn recipient)
    {
        if (!Conversations.Alive(initiator) || !Conversations.Alive(recipient)) return false;
        return spec.Def switch
        {
            "RomanceAttempt" => !LovePartnerRelationUtility.LovePartnerRelationExists(initiator, recipient),
            "MarriageProposal" => initiator.relations.DirectRelationExists(PawnRelationDefOf.Lover, recipient),
            "Breakup" => LovePartnerRelationUtility.LovePartnerRelationExists(initiator, recipient),
            _ => true,
        };
    }

    // On apply: the rolled ending, applied through the held worker (or, talked out, as the code's own deep talk).
    public static Resolved Apply(Conversations service, PendingConversation conversation)
    {
        var spec = conversation.Spec;
        if (conversation.Ending is not { } ending) return new Resolved(null, null, []);
        if (!spec.Consequential || conversation.Recipient is not { } recipient) return new Resolved(ConversationWords.Of(ending), null, []);
        // a fight the hold rolled took the worker's place, as in vanilla; the escalation says so
        if (ending == ConversationEnding.SocialFight || !conversation.WorkerHeld && conversation.Entry is not null) return new Resolved(null, null, []);
        var initiator = conversation.Initiator;
        if (!StillPossible(spec, initiator, recipient)) return new Resolved(Void, null, []);
        if (ending == ConversationEnding.TalkedOut)
        {
            service.HoldBreakup(initiator, recipient, Find.TickManager.TicksGame + ConversationOdds.TalkedOutTicks);
            var deep = ConversationWords.Of(ConversationThought.DeepTalk);
            return new Resolved(ConversationWords.Of(ending), null,
                [new(0, 1, deep, ConversationOdds.TalkedOutOpinion), new(1, 0, deep, ConversationOdds.TalkedOutOpinion)]);
        }
        var packs = new List<RulePackDef>();
        var letter = RunWorker(conversation, ConversationOdds.Yes(ending), packs);
        var word = ending == ConversationEnding.ProposalRejected && packs.Contains(RulePackDefOf.Sentence_MarriageProposalRejectedBrokeUp)
            ? ProposalRejectedBrokeUp
            : ConversationWords.Of(ending);
        if (conversation.Ordered && ending == ConversationEnding.RomanceRebuffed && initiator.CurJobDef != JobDefOf.TryRomance)
            Messages.Message("TryRomanceFailedMessage".Translate(initiator, recipient), initiator, MessageTypeDefOf.NegativeEvent, historical: false);
        return new Resolved(word, letter, []);
    }

    // Without a reply: the held worker runs as vanilla would have, a little later. A romance or proposal takes the
    // branch the game already rolled (one roll at vanilla's odds, not two); a breakup goes ahead, as vanilla's always
    // does once picked, since a talk that never happened talked nothing out.
    public static HeldLetter? Fallback(PendingConversation conversation)
    {
        if (conversation.Recipient is not { } recipient || !StillPossible(conversation.Spec, conversation.Initiator, recipient)) return null;
        bool? yes = string.Equals(conversation.Spec.Def, "Breakup", StringComparison.Ordinal) || conversation.Ending is not { } ending ? null : ConversationOdds.Yes(ending);
        var letter = RunWorker(conversation, yes, []);
        if (conversation.Ordered && yes == false && conversation.Initiator.CurJobDef != JobDefOf.TryRomance)
            Messages.Message("TryRomanceFailedMessage".Translate(conversation.Initiator, recipient), conversation.Initiator, MessageTypeDefOf.NegativeEvent, historical: false);
        return letter;
    }

    // The def's worker on the branch given (null: its own roll), its rule packs added to the held entry as vanilla's
    // TryInteractWith would have built it.
    private static HeldLetter? RunWorker(PendingConversation conversation, bool? yes, List<RulePackDef> packs)
    {
        var def = conversation.Def!;
        string letterText;
        string letterLabel;
        LetterDef letterDef;
        LookTargets lookTargets;
        ForcedOutcome.Yes = yes;
        try
        {
            def.Worker.Interacted(conversation.Initiator, conversation.Recipient!, packs, out letterText, out letterLabel, out letterDef, out lookTargets);
        }
        finally
        {
            ForcedOutcome.Yes = null;
        }
        conversation.WorkerHeld = false;
        if (conversation.Entry is { } entry && packs.Count > 0)
        {
            entry.extraSentencePacks ??= [];
            entry.extraSentencePacks.AddRange(packs);
            entry.ResetCache();
        }
        Conversations.Feed.Info($"{conversation.Key}: {def.defName} applied{(yes is { } y ? y ? " (yes)" : " (no)" : "")}, {string.Join(", ", packs.Select(p => p.defName))}");
        return letterDef is null ? null : new HeldLetter(letterLabel, letterText, letterDef, lookTargets);
    }
}
