using AICore;
using AICore.Conversations;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;

namespace AIConversations;

// The situations a conversation accompanies (CONVERSATION.md 9.3 and 9.4), each offered to the scheduler as a trigger
// that may wait for the budget: two fighters picking themselves up when their social fight ends (or the one standing
// over the one it knocked out), a colonist saying a line or two aloud when the game announces its mental break, and a
// warden's recruit attempt voiced after vanilla's worker settled it. Vanilla runs as it always does; a failure only means no words. Game thread only.
internal static class Situations
{
    // A fight's aftermath waits this long after the fight ends, so the game's "no longer fighting" message and the
    // fall come first; the reply's own time adds to it.
    public const int AftermathDelayTicks = 90;

    // Each fighter's state ends on its own; by the time the aftermath runs both have their thought.
    public static void FightEnded(Conversations conversations, Pawn pawn, Pawn other) =>
        conversations.Defer(() => _ = Aftermath(conversations, pawn, other, forced: false), AftermathDelayTicks);

    // Both fighters talk when both can speak (a downed one still conscious included); when one was knocked out or died,
    // the other speaks alone over them (SituationRules.Aftermath).
    public static SchedulerVerdict? Aftermath(Conversations conversations, Pawn a, Pawn b, bool forced)
    {
        var what = $"fight aftermath {a.LabelShort} and {b.LabelShort}";
        if (!forced && conversations.AftermathSeen(a, b, Find.TickManager.TicksGame)) return Skipped(what, "already offered for this fight");
        var plan = SituationRules.Aftermath(State(a), State(b), a.MapHeld is { } map && map == b.MapHeld);
        switch (plan.Shape)
        {
            case AftermathShape.Alone:
                var (standing, down) = plan.Speaker == 0 ? (a, b) : (b, a);
                return conversations.Situation(ConversationCatalog.FightAftermathAlone, [standing], SituationReader.AftermathAloneBeat(standing, down), forced: forced);
            case AftermathShape.Dyad:
                // the one the fight left angry speaks first
                var (first, second) = SituationReader.FightThought(b, a) == ThoughtDefOf.HadAngeringFight && SituationReader.FightThought(a, b) != ThoughtDefOf.HadAngeringFight
                    ? (b, a)
                    : (a, b);
                return conversations.Situation(ConversationCatalog.FightAftermath, [first, second], SituationReader.AftermathBeat(first, second), forced: forced);
            default:
                return Skipped(what, plan.Skip ?? "nothing to voice");
        }
    }

    public static void BreakStarted(Conversations conversations, Pawn pawn, MentalStateDef state) =>
        conversations.Defer(() => _ = Break(conversations, pawn, state, forced: false));

    // The line plays while the break goes on; the dev action's words-only line plays whatever the pawn's state.
    public static SchedulerVerdict? Break(Conversations conversations, Pawn pawn, MentalStateDef state, bool forced)
    {
        if (State(pawn) is var standing && standing != SpeakerState.Speaks) return Skipped($"break line {pawn.LabelShort}", $"the speaker is {SituationRules.Word(standing)}");
        Func<bool>? holds = forced ? null : () => pawn.MentalStateDef == state;
        return conversations.Situation(ConversationCatalog.MentalBreak, [pawn], SituationReader.BreakBeat(pawn, state.label), forced: forced, holds: holds);
    }

    // The attempt as vanilla's worker left it; a result that moved nothing is not voiced.
    public static SchedulerVerdict? Recruit(Conversations conversations, Pawn warden, Pawn prisoner, float before, PlayLogEntry_Interaction? entry, bool forced = false)
    {
        var what = $"recruit talk {warden.LabelShort} and {prisoner.LabelShort}";
        if (State(warden) is var standing && standing != SpeakerState.Speaks) return Skipped(what, $"the warden is {SituationRules.Word(standing)}");
        if (!Conversations.Alive(prisoner)) return Skipped(what, "the prisoner is dead");
        var joined = prisoner.Faction is { } faction && faction == warden.Faction;
        if (ConversationOdds.Recruit(joined, before, prisoner.guest?.resistance ?? before) is not { } ending) return Skipped(what, "the attempt moved nothing");
        var def = InteractionDefOf.RecruitAttempt;
        var seed = SituationReader.Beat(ConversationCatalog.RecruitAttempt.Def, def.label, warden, prisoner);
        return conversations.Situation(ConversationCatalog.RecruitAttempt, [warden, prisoner], seed, ending, def, entry, forced);
    }

    // Whether the pawn can say something aloud now: alive, on a map (or carried there, a downed fighter being rescued),
    // conscious (downed is fine), awake and able to talk; else what keeps it quiet.
    public static SpeakerState State(Pawn pawn)
    {
        if (pawn.Dead) return SpeakerState.Dead;
        if (pawn.Destroyed || !(pawn.Spawned || pawn.CarriedBy is { Spawned: true }) || pawn.health?.capacities is not { } capacities) return SpeakerState.Silent;
        if (!capacities.CanBeAwake) return SpeakerState.Unconscious;
        return pawn.Awake() && capacities.CapableOf(PawnCapacityDefOf.Talking) ? SpeakerState.Speaks : SpeakerState.Silent;
    }

    // A situation not offered, said in the dev feed so a dropped one is visible.
    public static SchedulerVerdict? Skipped(string what, string reason)
    {
        Conversations.Feed.Debug($"{what}: not offered, {reason}");
        return null;
    }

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
        if (pawn.Faction != Faction.OfPlayer && other.Faction != Faction.OfPlayer)
        {
            _ = Situations.Skipped($"fight aftermath {pawn.LabelShort} and {other.LabelShort}", "neither fighter is the colony's");
            return;
        }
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
        if (stateDef.beginLetterDef is null && stateDef.beginLetter.NullOrEmpty())
        {
            _ = Situations.Skipped($"break line {___pawn.LabelShort}", $"{stateDef.defName} starts without a letter");
            return;
        }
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
        __state = intDef is not null && HoldScope.Effective(intDef) == InteractionDefOf.RecruitAttempt && recipient is { guest: { } guest } && recipient.RaceProps.Humanlike ? guest.resistance : -1f;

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
