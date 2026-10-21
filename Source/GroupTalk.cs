using AICore;
using AICore.Conversations;
using AICore.Perception;
using HarmonyLib;
using RimWorld;
using Verse;
using Verse.AI;
using Verse.Grammar;

namespace AIConversations;

// A few gathered (CONVERSATION.md 24): every GroupRules.ScanSeconds a scan of the map in view finds three to five
// free colonists in company (a socially busy pastime, the game's SuperActive social mode, or a meal at one table)
// within vanilla's interaction range of one of them and in its sight, and offers them to the scheduler as a situation
// of their own (ConversationCatalog.GroupChat). Vanilla has no such talk; what it leaves is a chitchat's, and its log
// entry is the game's own interaction with many pawns (PlayLogEntry_InteractionWithMany), written when the lines land.
// A failure means no words and no entry. Game thread only.
internal static class GroupTalk
{
    // Whether the pawn may join a group now: a free colonist, spawned, awake, able to talk, not drafted, downed, burning
    // or in a mental state, and in no conversation already.
    public static bool Free(Conversations conversations, Pawn pawn) =>
        pawn is { Spawned: true, Dead: false, Downed: false, Drafted: false, InMentalState: false, IsFreeColonist: true }
        && pawn.RaceProps.Humanlike
        && Situations.State(pawn) == SpeakerState.Speaks
        && SocialInteractionUtility.CanInitiateInteraction(pawn)
        && !pawn.IsBurning()
        && !conversations.Busy(pawn);

    // How the pawn is gathered: at a pastime the game makes socially busy, or eating seated at a table (the table's id).
    public static (Gathering Gathering, int? Table) Gathered(Pawn pawn)
    {
        if (pawn.interactions?.CurrentSocialMode == RandomSocialMode.SuperActive) return (Gathering.Social, null);
        if (pawn.CurJobDef != JobDefOf.Ingest || pawn.pather?.Moving != false || pawn.Map is not { } map) return (Gathering.None, null);
        if (pawn.Position.GetEdifice(map)?.def.building?.isSittable != true) return (Gathering.None, null);
        for (var i = 0; i < 4; i++)
        {
            var cell = pawn.Position + GenAdj.CardinalDirections[i];
            if (cell.InBounds(map) && cell.GetEdifice(map) is { } edifice && edifice.def.surfaceType == SurfaceType.Eat) return (Gathering.Table, edifice.thingIDNumber);
        }
        return (Gathering.None, null);
    }

    // The scan: the map in view, when its pacer allows, the largest group in company there not held by its throttle.
    public static void Scan(Conversations conversations, GroupPacer pacer, double now, long tick)
    {
        if (!pacer.ScanDue(now) || !conversations.GroupsOn || Find.CurrentMap is not { } map || !pacer.MapReady(map.uniqueID, now, tick)) return;
        var pawns = new Dictionary<int, Pawn>();
        var members = new List<GroupMember>();
        foreach (var pawn in map.mapPawns.FreeColonistsSpawned)
        {
            if (!Free(conversations, pawn)) continue;
            var (gathering, table) = Gathered(pawn);
            if (gathering == Gathering.None) continue;
            pawns[pawn.thingIDNumber] = pawn;
            members.Add(new GroupMember(pawn.thingIDNumber, pawn.Position.x, pawn.Position.z, gathering, table));
        }
        if (members.Count < GroupRules.MinSpeakers) return;
        var group = GroupRules.Pick(members,
            (a, b) => SocialInteractionUtility.IsGoodPositionForInteraction(pawns[a.Pawn], pawns[b.Pawn]),
            (int)(tick / GenTicks.TickRareInterval),
            ids => !conversations.Scheduler.PairHeld(ConversationKeys.Group(ConversationCatalog.GroupChat.Def, ids), tick));
        if (group is null) return;
        var verdict = Offer(conversations, [.. group.Select(id => pawns[id])], forced: false);
        if (verdict is null || verdict.Admission == Admission.Decline) pacer.Declined(map.uniqueID, now);
        else pacer.Offered(map.uniqueID, tick);
    }

    // The group as a situation: the initiator gets a talk going with the others ("Ada gets a conversation going with Bo,
    // Cy and Dee."). The dev action forces it.
    public static SchedulerVerdict? Offer(Conversations conversations, IReadOnlyList<Pawn> speakers, bool forced)
    {
        var what = $"group talk {string.Join(", ", speakers.Select(p => p.LabelShort))}";
        if (speakers.Count is < GroupRules.MinSpeakers or > GroupRules.MaxSpeakers) return Situations.Skipped(what, $"a group is {GroupRules.MinSpeakers} to {GroupRules.MaxSpeakers} speakers");
        if (speakers.FirstOrDefault(p => Situations.State(p) != SpeakerState.Speaks) is { } quiet) return Situations.Skipped(what, $"{quiet.LabelShort} is {SituationRules.Word(Situations.State(quiet))}");
        var initiator = speakers[0];
        var others = speakers.Skip(1).Select(p => p.LabelShort).ToCommaList(useAnd: true);
        var seed = SituationReader.Frame("RWAI_ConvBeatGroupChat", "{0} gets a conversation going with {1}.", initiator.LabelShort, others);
        Func<bool>? holds = forced ? null : () => Together(speakers);
        return conversations.Situation(ConversationCatalog.GroupChat, speakers, seed, def: InteractionDefOf.Chitchat, forced: forced, holds: holds);
    }

    // The moment holds while the group is still together: every speaker spawned on the initiator's map within twice the
    // interaction range of it (a meal ended and a walk to work breaks it up; a dance's steps do not).
    public static bool Together(IReadOnlyList<Pawn> speakers)
    {
        var initiator = speakers[0];
        return initiator.Spawned && speakers.All(p => p.Spawned && p.Map == initiator.Map && p.Position.InHorDistOf(initiator.Position, GroupRules.Radius * 2));
    }

    // The play log's entry, as vanilla's interaction with many pawns writes one (SocialInteractionUtility.
    // ImitateSocialInteractionWithManyPawns): the initiator's social practice and one entry naming the others, which
    // the conversation's lines join. AICore's log hook leaves it alone; the conversation event stands for it.
    public static PlayLogEntry_InteractionWithMany Log(PendingConversation conversation)
    {
        var def = conversation.Def ?? InteractionDefOf.Chitchat;
        var initiator = conversation.Initiator;
        var entry = new PlayLogEntry_InteractionWithMany(def, initiator, [.. conversation.Speakers.Skip(1)], null);
        if (def.initiatorXpGainSkill is { } skill) initiator.skills?.Learn(skill, def.initiatorXpGainAmount);
        var held = InteractionCapture.Held;
        InteractionCapture.Held = true;
        try
        {
            Find.PlayLog.Add(entry);
        }
        finally
        {
            InteractionCapture.Held = held;
        }
        return entry;
    }

    // The entry's sentence from any of its pawns: vanilla's rules for the def with the others named together where the
    // def names its one recipient ("Ada chatted about pets with Bo, Cy and Dee."). Vanilla's own rendering resolves a
    // pair's rules only from a recipient's side.
    public static string Sentence(PlayLogEntry_InteractionWithMany entry, Pawn initiator, List<Pawn> recipients, Thing pov, bool forceLog)
    {
        Rand.PushState();
        Rand.Seed = entry.LogID;
        try
        {
            var request = entry.GenerateGrammarRequest();
            request.IncludesBare.Add(entry.intDef.logRulesInitiator);
            request.Rules.AddRange(GrammarUtility.RulesForPawn("INITIATOR", initiator, request.Constants));
            var named = pov is Pawn seen && recipients.Contains(seen) ? seen : recipients[0];
            request.Rules.AddRange(GrammarUtility.RulesForPawn("RECIPIENT", named, request.Constants).Where(r => !string.Equals(r.keyword, "RECIPIENT_nameDef", StringComparison.Ordinal)));
            var all = recipients
                .Select(p => Find.ActiveLanguageWorker.WithDefiniteArticle(p.Name?.ToStringShort ?? p.LabelShort, p.gender, plural: false, name: true).ApplyTag(TagType.Name).Resolve())
                .ToCommaList(useAnd: true);
            request.Rules.Add(new Rule_String("RECIPIENT_nameDef", all));
            return GrammarResolver.Resolve("r_logentry", request, "group interaction", forceLog);
        }
        finally
        {
            Rand.PopState();
        }
    }
}

// The group talk's entry reads from every pawn's log, with its lines under the sentence. Only the defs a group talk
// writes (Chitchat) are drawn this way; vanilla's speeches keep their own.
[PatchFeature("RWAI_Conversations_FeatureGroups")]
[HarmonyPatch(typeof(PlayLogEntry_InteractionWithMany), "ToGameStringFromPOV_Worker")]
public static class PlayLogEntry_InteractionWithMany_ToGameStringFromPOV_Worker_Patch
{
    public static bool Prefix(PlayLogEntry_InteractionWithMany __instance, Thing pov, bool forceLog, ref string __result)
    {
        if (__instance?.intDef != InteractionDefOf.Chitchat || __instance.initiator is not { } initiator || __instance.recipients is not { Count: > 0 } recipients || recipients.Contains(null!)) return true;
        try
        {
            __result = GroupTalk.Sentence(__instance, initiator, recipients, pov, forceLog) + (AIConversationsMod.Conversations?.LogText(__instance.LogID) ?? "");
            return false;
        }
        catch (Exception ex)
        {
            AIConversationsMod.LogOnce("group log", $"Writing a group talk's log entry failed: {ex}");
            return true;
        }
    }
}
