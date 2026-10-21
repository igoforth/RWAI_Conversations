using System.Reflection;
using AICore;
using AICore.Conversations;
using AICore.Perception;
using HarmonyLib;
using RimWorld;
using Verse;

namespace AIConversations;

// The hold (CONVERSATION.md 3.1). A prefix on TryInteractWith asks the scheduler; when it admits, a scope stays open
// until the finalizer, and inside it the def's thoughts (AddInteractionThought) are skipped, the fight roll
// (CheckSocialFightStart) is made and kept for the conversation without starting the fight, and AICore's log hook
// leaves the Interaction event alone. Everything else in
// TryInteractWith runs: the XP, the icon bubble, both pawns' interaction times and the PlayLogEntry_Interaction, which
// the conversation is keyed to. TryInteractRandomly marks the chat loop's own picks; a directed call of the same def
// (an insulting spree's JobDriver_Insult) is not held. Game thread only.
internal static class HoldScope
{
    private static int randomDepth;

    public static PendingConversation? Current { get; private set; }

    public static bool InRandomPick => randomDepth > 0;

    // The pair and def the dev action asked for next, held whether or not the chat loop picked it, and the ending it
    // asked for in place of the roll (a consequential def's).
    public static (Pawn Initiator, Pawn Recipient, InteractionDef Def)? Forced { get; set; }

    public static ConversationEnding? ForcedEnding { get; set; }

    // Why the dev action's pair was not held, when it was refused: the interaction did not run.
    public static string? ForcedRefusal { get; set; }

    // The refusal of the last forced call, cleared as it is read.
    public static string? TakeRefusal()
    {
        var refusal = ForcedRefusal;
        ForcedRefusal = null;
        return refusal;
    }

    // The def TryInteractWith goes through with: vanilla's debug setting "always social fight" makes every interaction
    // an insult before anything else runs.
    public static InteractionDef Effective(InteractionDef def) => DebugSettings.alwaysSocialFight ? InteractionDefOf.Insult : def;

    public static void EnterRandom() => randomDepth++;

    public static void ExitRandom() => randomDepth = Math.Max(0, randomDepth - 1);

    public static void Open(PendingConversation conversation)
    {
        Current = conversation;
        InteractionCapture.Held = true;
    }

    public static void Close()
    {
        Current = null;
        InteractionCapture.Held = false;
    }

    public static bool Holds(Pawn a, Pawn b) => Current is { } hold && ((hold.Initiator == a && hold.Recipient == b) || (hold.Initiator == b && hold.Recipient == a));
}

// While set, the thoughtToMake a conversation's thought would bring (KindWordsMood, InsultedMood) is not gained.
internal static class ThoughtFollowUp
{
    public static ThoughtDef? Suppressed { get; set; }
}

[HarmonyPatch(typeof(Pawn_InteractionsTracker), "TryInteractRandomly")]
public static class Pawn_InteractionsTracker_TryInteractRandomly_Patch
{
    public static void Prefix() => HoldScope.EnterRandom();

    public static void Finalizer() => HoldScope.ExitRandom();
}

// The dev action's forced pair is held or does not interact at all: a refused one (a speaker busy, the gate closed)
// skips TryInteractWith, which returns false, so a forced ending is never replaced by vanilla's own roll.
[HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.TryInteractWith))]
public static class Pawn_InteractionsTracker_TryInteractWith_Patch
{
    public static bool Prefix(Pawn_InteractionsTracker __instance, Pawn ___pawn, Pawn recipient, InteractionDef intDef, ref bool __result, out bool __state)
    {
        __state = false;
        if (AIConversationsMod.Conversations is not { } conversations || ___pawn is null || recipient is null || intDef is null) return true;
        if (HoldScope.Current is not null || !UnityData.IsInMainThread || Current.ProgramState != ProgramState.Playing) return true;
        var forced = HoldScope.Forced is { } asked && asked.Initiator == ___pawn && asked.Recipient == recipient && asked.Def == intDef;
        var def = HoldScope.Effective(intDef);
        // Biotech's ordered romance comes from the try-romance job, outside the chat loop's pick
        var ordered = def == InteractionDefOf.RomanceAttempt && JobDefOf.TryRomance is { } tryRomance && ___pawn.CurJobDef == tryRomance;
        if (!forced && !ordered && !HoldScope.InRandomPick) return true;
        try
        {
            // only what TryInteractWith would go through with: a refused interaction never takes a token
            if (___pawn == recipient || !__instance.CanInteractNowWith(recipient, def)) return true;
            if (conversations.Offer(___pawn, recipient, def, forced, out var refusal, ordered, forced ? HoldScope.ForcedEnding : null) is not { } conversation)
            {
                if (!forced) return true;
                HoldScope.ForcedRefusal = refusal;
                __result = false;
                return false;
            }
            HoldScope.Open(conversation);
            __state = true;
        }
        catch (Exception ex)
        {
            AIConversationsMod.Log.Error($"The conversation hold failed for {def.defName}: {ex}");
        }
        return true;
    }

    public static void Postfix(bool __result, Pawn ___pawn, Pawn recipient, bool __state)
    {
        if (!__state || HoldScope.Current is not { } conversation || AIConversationsMod.Conversations is not { } conversations) return;
        HoldScope.Close();
        try
        {
            if (!__result)
            {
                conversations.Withdraw(conversation);
                return;
            }
            conversation.Entry = Find.PlayLog.AllEntries.Count > 0 && Find.PlayLog.AllEntries[0] is PlayLogEntry_Interaction entry
                && entry.initiator == ___pawn && entry.recipient == recipient ? entry : null;
            conversations.Begin(conversation);
        }
        catch (Exception ex)
        {
            AIConversationsMod.Log.Error($"Starting conversation {conversation.Key} failed: {ex}");
            conversation.Done = true;
            Conversations.Fallback(conversation, "it could not start");
        }
    }

    // Closes the scope whatever happened; an exception inside TryInteractWith gives back what the hold kept.
    public static void Finalizer(Exception __exception, bool __state)
    {
        if (!__state || HoldScope.Current is not { } conversation) return;
        HoldScope.Close();
        if (__exception is null || AIConversationsMod.Conversations is not { } conversations) return;
        conversations.Withdraw(conversation);
        Conversations.Fallback(conversation, "the interaction threw");
    }
}

[HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.AddInteractionThought))]
public static class Pawn_InteractionsTracker_AddInteractionThought_Patch
{
    public static bool Prefix(Pawn pawn, Pawn otherPawn)
    {
        if (!HoldScope.Holds(pawn, otherPawn)) return true;
        HoldScope.Current!.ThoughtsHeld = true;
        return false;
    }
}

// Vanilla's roll at vanilla's point, drawn once: the same checks and the same Rand.Value against SocialFightChance.
// The fight itself waits for the conversation, which writes toward it and starts it (or the fallback does).
[HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.CheckSocialFightStart))]
public static class Pawn_InteractionsTracker_CheckSocialFightStart_Patch
{
    public static bool Prefix(Pawn_InteractionsTracker __instance, Pawn ___pawn, InteractionDef interaction, Pawn initiator, ref bool __result)
    {
        if (!HoldScope.Holds(___pawn, initiator)) return true;
        var conversation = HoldScope.Current!;
        __result = false;
        if (!DebugSettings.enableRandomMentalStates || ___pawn.needs?.mood is null || TutorSystem.TutorialMode)
        {
            conversation.FightRoll = false;
            return false;
        }
        if (DebugSettings.alwaysSocialFight)
        {
            // vanilla fights then without its chance or SocialFightPossible
            conversation.FightRoll = true;
            Conversations.Feed.Debug($"{conversation.Key}: fight rolled (debug setting: always social fight)");
            return false;
        }
        var chance = __instance.SocialFightChance(interaction, initiator);
        conversation.FightRoll = Rand.Value < chance;
        Conversations.Feed.Debug($"{conversation.Key}: fight {(conversation.FightRoll == true ? "rolled" : "passed")} at {chance:P1}");
        return false;
    }
}

// A romance's, proposal's or breakup's worker waits for the conversation, which applies the branch the game rolled
// (Outcomes); vanilla's Interacted runs only outside the hold.
[PatchFeature("RWAI_Conversations_FeatureRomances")]
[HarmonyPatch]
public static class InteractionWorker_Interacted_Hold_Patch
{
    public static IEnumerable<MethodBase> TargetMethods() =>
    [
        AccessTools.Method(typeof(InteractionWorker_RomanceAttempt), nameof(InteractionWorker.Interacted)),
        AccessTools.Method(typeof(InteractionWorker_MarriageProposal), nameof(InteractionWorker.Interacted)),
        AccessTools.Method(typeof(InteractionWorker_Breakup), nameof(InteractionWorker.Interacted)),
    ];

    public static bool Prefix(Pawn initiator, Pawn recipient, ref string? letterText, ref string? letterLabel, ref LetterDef? letterDef, ref LookTargets? lookTargets)
    {
        if (!HoldScope.Holds(initiator, recipient) || !HoldScope.Current!.Spec.Consequential) return true;
        HoldScope.Current.WorkerHeld = true;
        letterText = null;
        letterLabel = null;
        letterDef = null;
        lookTargets = null;
        return false;
    }
}

// The rolled branch, while the held worker runs (ForcedOutcome): 2 takes the yes, -1 the no.
[PatchFeature("RWAI_Conversations_FeatureRomances")]
[HarmonyPatch]
public static class ForcedOutcome_Chance_Patch
{
    public static IEnumerable<MethodBase> TargetMethods() =>
    [
        AccessTools.Method(typeof(InteractionWorker_RomanceAttempt), nameof(InteractionWorker_RomanceAttempt.SuccessChance)),
        AccessTools.Method(typeof(InteractionWorker_MarriageProposal), nameof(InteractionWorker_MarriageProposal.AcceptanceChance)),
    ];

    public static bool Prefix(ref float __result)
    {
        if (ForcedOutcome.Yes is not { } yes) return true;
        __result = yes ? 2f : -1f;
        return false;
    }
}

// A breakup the pair talked out keeps the chat loop from picking their next one for a while.
[PatchFeature("RWAI_Conversations_FeatureRomances")]
[HarmonyPatch(typeof(InteractionWorker_Breakup), nameof(InteractionWorker_Breakup.RandomSelectionWeight))]
public static class InteractionWorker_Breakup_RandomSelectionWeight_Patch
{
    public static void Postfix(Pawn initiator, Pawn recipient, ref float __result)
    {
        if (__result > 0f && AIConversationsMod.Conversations is { } conversations && conversations.BreakupHeld(initiator, recipient)) __result = 0f;
    }
}

// The cold shoulder: the chat loop's candidate check (no def) refuses a pair while either side holds one.
[HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.CanInteractNowWith))]
public static class Pawn_InteractionsTracker_CanInteractNowWith_Patch
{
    public static void Postfix(Pawn ___pawn, Pawn recipient, InteractionDef interactionDef, ref bool __result)
    {
        if (!__result || interactionDef is not null || recipient is null || AIConversationsMod.Conversations is not { } conversations) return;
        if (conversations.Cold(___pawn, recipient)) __result = false;
    }
}

[HarmonyPatch(typeof(MemoryThoughtHandler), nameof(MemoryThoughtHandler.TryGainMemory), [typeof(ThoughtDef), typeof(Pawn), typeof(Precept)])]
public static class MemoryThoughtHandler_TryGainMemoryDef_Patch
{
    public static bool Prefix(ThoughtDef def) => ThoughtFollowUp.Suppressed is null || def != ThoughtFollowUp.Suppressed;
}

// The log keeps vanilla's sentence and shows the lines under it.
[HarmonyPatch(typeof(PlayLogEntry_Interaction), "ToGameStringFromPOV_Worker")]
public static class PlayLogEntry_Interaction_ToGameStringFromPOV_Worker_Patch
{
    public static void Postfix(PlayLogEntry_Interaction __instance, ref string __result)
    {
        if (__instance is null || AIConversationsMod.Conversations?.LogText(__instance.LogID) is not { } lines) return;
        __result += lines;
    }
}

[HarmonyPatch(typeof(MapInterface), nameof(MapInterface.MapInterfaceOnGUI_BeforeMainTabs))]
public static class MapInterface_MapInterfaceOnGUI_BeforeMainTabs_Patch
{
    public static void Postfix()
    {
        if (AIConversationsMod.Conversations is not { } conversations || Current.ProgramState != ProgramState.Playing) return;
        try
        {
            conversations.Overlay.Draw(conversations.Waiting());
        }
        catch (Exception ex)
        {
            AIConversationsMod.LogOnce("overlay", $"Drawing conversation bubbles failed: {ex}");
        }
    }
}

[HarmonyPatch(typeof(UIRoot), nameof(UIRoot.UIRootUpdate))]
public static class UIRoot_UIRootUpdate_Conversations_Patch
{
    public static void Postfix()
    {
        if (AIConversationsMod.Conversations is not { } conversations) return;
        try
        {
            conversations.Tick();
        }
        catch (Exception ex)
        {
            AIConversationsMod.LogOnce("tick", $"The conversation tick failed: {ex}");
        }
    }
}
