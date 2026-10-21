using AICore;
using AICore.Conversations;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AIConversations;

// The situations a conversation accompanies (CONVERSATION.md 9.3 and 9.4), each offered to the scheduler as a trigger
// that may wait for the budget: two fighters picking themselves up when their social fight ends, a colonist saying a
// line or two aloud when the game announces its mental break, and a warden's recruit attempt voiced after vanilla's
// worker settled it. Vanilla runs as it always does; a failure only means no words. Game thread only.
internal static class Situations
{
    // Each fighter's state ends on its own; the aftermath waits for the next frame, when both have their thought.
    public static void FightEnded(Conversations conversations, Pawn pawn, Pawn other) =>
        conversations.Defer(() => _ = Aftermath(conversations, pawn, other, forced: false));

    public static SchedulerVerdict? Aftermath(Conversations conversations, Pawn a, Pawn b, bool forced)
    {
        if (!CanSpeak(a) || !CanSpeak(b) || a.Map != b.Map) return null;
        if (!forced && conversations.AftermathSeen(a, b, Find.TickManager.TicksGame)) return null;
        // the one the fight left angry speaks first
        var (first, second) = SituationReader.FightThought(b, a) == ThoughtDefOf.HadAngeringFight && SituationReader.FightThought(a, b) != ThoughtDefOf.HadAngeringFight
            ? (b, a)
            : (a, b);
        return conversations.Situation(ConversationCatalog.FightAftermath, [first, second], SituationReader.AftermathBeat(first, second), forced: forced);
    }

    public static void BreakStarted(Conversations conversations, Pawn pawn, MentalStateDef state) =>
        conversations.Defer(() => _ = Break(conversations, pawn, state.label, forced: false));

    public static SchedulerVerdict? Break(Conversations conversations, Pawn pawn, string state, bool forced) =>
        CanSpeak(pawn) ? conversations.Situation(ConversationCatalog.MentalBreak, [pawn], SituationReader.BreakBeat(pawn, state), forced: forced) : null;

    // The attempt as vanilla's worker left it; a result that moved nothing is not voiced.
    public static SchedulerVerdict? Recruit(Conversations conversations, Pawn warden, Pawn prisoner, float before, PlayLogEntry_Interaction? entry, bool forced = false)
    {
        if (!CanSpeak(warden) || !Conversations.Alive(prisoner)) return null;
        var joined = prisoner.Faction is { } faction && faction == warden.Faction;
        if (ConversationOdds.Recruit(joined, before, prisoner.guest?.resistance ?? before) is not { } ending) return null;
        var def = InteractionDefOf.RecruitAttempt;
        var seed = SituationReader.Beat(ConversationCatalog.RecruitAttempt.Def, def.label, warden, prisoner);
        return conversations.Situation(ConversationCatalog.RecruitAttempt, [warden, prisoner], seed, ending, def, entry, forced);
    }

    // Awake, on a map and not down: a pawn that can say something aloud.
    private static bool CanSpeak(Pawn pawn) => Conversations.Alive(pawn) && pawn.Spawned && !pawn.Downed && pawn.Awake();

    // Whether the game's own interaction loop and recording run now, as the hold requires.
    public static bool Live => UnityData.IsInMainThread && Current.ProgramState == ProgramState.Playing;
}

[PatchFeature("RWAI_Conversations_FeatureSituations")]
[HarmonyPatch(typeof(MentalState_SocialFighting), nameof(MentalState_SocialFighting.PostEnd))]
public static class MentalState_SocialFighting_PostEnd_Patch
{
    public static void Postfix(MentalState_SocialFighting __instance)
    {
        if (AIConversationsMod.Conversations is not { } conversations || !Situations.Live || __instance?.pawn is not { } pawn || __instance.otherPawn is not { } other) return;
        if (pawn.Faction != Faction.OfPlayer && other.Faction != Faction.OfPlayer) return;
        Situations.FightEnded(conversations, pawn, other);
    }
}

// A break the game announces with a letter, for a colonist: not a social fight (its aftermath has its own words), not
// a silent transition.
[PatchFeature("RWAI_Conversations_FeatureSituations")]
[HarmonyPatch(typeof(MentalStateHandler), nameof(MentalStateHandler.TryStartMentalState))]
public static class MentalStateHandler_TryStartMentalState_Conversations_Patch
{
    public static void Postfix(bool __result, Pawn ___pawn, MentalStateDef stateDef, bool transitionSilently)
    {
        if (!__result || transitionSilently || stateDef is null || ___pawn is null || AIConversationsMod.Conversations is not { } conversations || !Situations.Live) return;
        if (stateDef == MentalStateDefOf.SocialFighting || !___pawn.IsColonist || !___pawn.RaceProps.Humanlike) return;
        if (stateDef.beginLetterDef is null && stateDef.beginLetter.NullOrEmpty()) return;
        Situations.BreakStarted(conversations, ___pawn, stateDef);
    }
}

// The recruit attempt that closes a warden's session: its resistance before, and once vanilla's worker settled it, the
// words for what came of it on the interaction's own log entry.
[PatchFeature("RWAI_Conversations_FeatureSituations")]
[HarmonyPatch(typeof(Pawn_InteractionsTracker), nameof(Pawn_InteractionsTracker.TryInteractWith))]
public static class Pawn_InteractionsTracker_TryInteractWith_Recruit_Patch
{
    public static void Prefix(Pawn recipient, InteractionDef intDef, out float __state) =>
        __state = intDef == InteractionDefOf.RecruitAttempt && recipient is { guest: { } guest } && recipient.RaceProps.Humanlike ? guest.resistance : -1f;

    public static void Postfix(bool __result, Pawn ___pawn, Pawn recipient, float __state)
    {
        if (!__result || __state < 0f || AIConversationsMod.Conversations is not { } conversations || !Situations.Live || ___pawn is null || recipient is null) return;
        try
        {
            var entry = Find.PlayLog.AllEntries.Count > 0 && Find.PlayLog.AllEntries[0] is PlayLogEntry_Interaction logged
                && logged.initiator == ___pawn && logged.recipient == recipient ? logged : null;
            _ = Situations.Recruit(conversations, ___pawn, recipient, __state, entry);
        }
        catch (Exception ex)
        {
            AIConversationsMod.LogOnce("recruit", $"Voicing a recruit attempt failed: {ex}");
        }
    }
}
