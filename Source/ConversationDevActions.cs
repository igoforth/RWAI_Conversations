using System.Globalization;
using System.Text;
using AICore;
using AICore.Conversations;
using AICore.Diagnostics;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// The Actions tab's Conversations group (Debug builds): force a dyad between the two selected pawns with a def picked
// from a menu (a romance, proposal or breakup rolled or with the ending picked), a fight's aftermath for the pair, a
// break line for one pawn, a recruit talk between a warden and a prisoner, a group talk among the selected pawns and
// a readout of who the group scan finds gathered; show what a pair knows of each other; dump the game's conversations
// to RWAI/logs/; read out the session's remark counts and remark on the last witnessed event on demand; and read out the
// scheduler's budget.
internal static class ConversationDevActions
{
    private static readonly TimeSpan StatusInterval = TimeSpan.FromSeconds(1);
    private static readonly List<DevActionHandle> handles = [];

    public static void Install(Conversations conversations)
    {
        if (handles.Count > 0) return;
        handles.Add(DevActions.Register("Conversations", "Converse: selected pair",
            () =>
            {
                var (a, b) = SelectedPair() ?? throw new InvalidOperationException("select exactly two pawns first; the first selected starts");
                var options = new List<FloatMenuOption>();
                foreach (var spec in ConversationCatalog.Held)
                {
                    if (DefDatabase<InteractionDef>.GetNamedSilentFail(spec.Def) is not { } def) continue;
                    options.Add(new FloatMenuOption(spec.Consequential ? $"{def.LabelCap} (rolled)" : def.LabelCap.ToString(), () => Force(conversations, a, b, def, null)));
                    foreach (var ending in Endings(spec))
                        options.Add(new FloatMenuOption($"{def.LabelCap}: {ConversationWords.Of(ending)}", () => Force(conversations, a, b, def, ending)));
                }
                Find.WindowStack.Add(new FloatMenu(options));
            },
            DevActions.Throttled(() => SelectedPair() is { } pair ? $"{pair.A.LabelShort} -> {pair.B.LabelShort}" : "select two pawns", StatusInterval),
            () => SelectedPair() is not null && AICoreMod.Ledger?.Session is not null));
        handles.Add(DevActions.Register("Conversations", "Fight aftermath: selected pair",
            () =>
            {
                var (a, b) = SelectedPair() ?? throw new InvalidOperationException("select exactly two pawns first");
                Report("fight aftermath", Situations.Aftermath(conversations, a, b, forced: true));
            },
            DevActions.Throttled(() => SelectedPair() is { } pair ? $"{pair.A.LabelShort} and {pair.B.LabelShort}" : "select two pawns", StatusInterval),
            () => SelectedPair() is not null && AICoreMod.Ledger?.Session is not null));
        handles.Add(DevActions.Register("Conversations", "Break line: selected pawn",
            () =>
            {
                var pawn = SelectedPawn() ?? throw new InvalidOperationException("select exactly one pawn first");
                // the states a colonist breaks into: those of the game's mental breaks
                var breakable = DefDatabase<MentalBreakDef>.AllDefsListForReading
                    .Select(b => b.mentalState)
                    .OfType<MentalStateDef>()
                    .Where(d => d != MentalStateDefOf.SocialFighting)
                    .Distinct()
                    .ToDictionary(d => d.defName, StringComparer.Ordinal);
                var states = BreakMenu.Entries(breakable.Values.Select(d => (d.defName, (string?)d.label)))
                    .Select(e => new FloatMenuOption(e.Text, () => Report("break line", Situations.Break(conversations, pawn, breakable[e.DefName], forced: true))))
                    .ToList();
                if (pawn.MentalStateDef is { } now) states.Insert(0, new FloatMenuOption($"{BreakMenu.Label(now.defName, now.label)} (current)", () => Report("break line", Situations.Break(conversations, pawn, now, forced: true))));
                Find.WindowStack.Add(new FloatMenu(states));
            },
            DevActions.Throttled(() => SelectedPawn()?.LabelShort ?? "select one pawn", StatusInterval),
            () => SelectedPawn() is not null && AICoreMod.Ledger?.Session is not null));
        handles.Add(DevActions.Register("Conversations", "Recruit talk: selected warden and prisoner",
            () =>
            {
                var (warden, prisoner) = SelectedPair() ?? throw new InvalidOperationException("select the warden, then the prisoner");
                if (prisoner.guest is null || !prisoner.IsPrisonerOfColony) throw new InvalidOperationException($"{prisoner.LabelShort} is not a prisoner of the colony");
                List<FloatMenuOption> options =
                [
                    new("Through the interaction (vanilla's worker runs)", () => RecruitThroughInteraction(conversations, warden, prisoner)),
                    .. new[] { ConversationEnding.ResistanceWorn, ConversationEnding.ResistanceBroken, ConversationEnding.Recruited }
                        .Select(ending => new FloatMenuOption($"Words only: {ConversationWords.Of(ending)}", () => Report("recruit talk",
                            conversations.Situation(ConversationCatalog.RecruitAttempt, [warden, prisoner],
                                SituationReader.Beat(ConversationCatalog.RecruitAttempt.Def, InteractionDefOf.RecruitAttempt.label, warden, prisoner), ending,
                                InteractionDefOf.RecruitAttempt, null, forced: true)))),
                ];
                Find.WindowStack.Add(new FloatMenu(options));
            },
            DevActions.Throttled(() => SelectedPair() is { } pair ? $"{pair.A.LabelShort} -> {pair.B.LabelShort}" : "select warden then prisoner", StatusInterval),
            () => SelectedPair() is not null && AICoreMod.Ledger?.Session is not null));
        handles.Add(DevActions.Register("Conversations", "Group talk: selected pawns",
            () =>
            {
                var group = SelectedGroup() ?? throw new InvalidOperationException($"select {GroupRules.MinSpeakers} to {GroupRules.MaxSpeakers} pawns first; the first selected starts");
                Report("group talk", GroupTalk.Offer(conversations, group, forced: true));
            },
            DevActions.Throttled(() => SelectedGroup() is { } group ? string.Join(", ", group.Select(p => p.LabelShort)) : $"select {GroupRules.MinSpeakers} to {GroupRules.MaxSpeakers} pawns", StatusInterval),
            () => SelectedGroup() is not null && AICoreMod.Ledger?.Session is not null));
        handles.Add(DevActions.Register("Conversations", "Group talk: who is gathered",
            () => Conversations.Feed.Info($"{Gathered(conversations)}"),
            enabled: () => Current.ProgramState == ProgramState.Playing && Find.CurrentMap is not null));
        handles.Add(DevActions.Register("Conversations", "Dump conversations",
            () =>
            {
                var session = AICoreMod.Ledger?.Session ?? throw new InvalidOperationException("no ledger session");
                var text = new StringBuilder();
                foreach (var stored in session.Query.EventsByKind(EventKind.Conversation, 200))
                {
                    if (stored.DecodePayload() is not EventPayload.Conversation c) continue;
                    text.Append("seq ").Append(stored.Seq.ToString(CultureInfo.InvariantCulture)).Append(", tick ").Append(stored.Tick.ToString(CultureInfo.InvariantCulture))
                        .Append(", severity ").Append(stored.Severity.ToString(CultureInfo.InvariantCulture)).Append(", log ").Append(c.LogId?.ToString(CultureInfo.InvariantCulture) ?? "-")
                        .Append(", pawns ").AppendJoin(' ', stored.Pawns.Select(p => $"{p.Pawn}:{p.Role}")).Append('\n')
                        .Append(Conversations.Render(c)).Append('\n');
                }
                var path = WriteLog("conversations", text.Length == 0 ? "no conversations yet\n" : text.ToString());
                Conversations.Feed.Info($"Conversations written to {path}");
            },
            enabled: () => AICoreMod.Ledger?.Session is not null));
        handles.Add(DevActions.Register("Conversations", "Show knowledge: selected pair",
            () =>
            {
                var (a, b) = SelectedPair() ?? throw new InvalidOperationException("select exactly two pawns first");
                var session = AICoreMod.Ledger?.Session ?? throw new InvalidOperationException("no ledger session");
                foreach (var (holder, other) in new[] { (a, b), (b, a) })
                {
                    var row = PairKnowledge.Row(session, holder.thingIDNumber, other.thingIDNumber);
                    var text = row is null || row.IsEmpty
                        ? "nothing yet"
                        : $"tick {row.Tick}, impression ({row.ImpressionLanguage?.ToString() ?? "-"}): {(row.Impression is null ? "-" : GameNames.Render(row.Impression))}; facts: "
                            + string.Join(" | ", row.Facts.Select(f => $"[{f.EventSeq} {f.Language?.ToString() ?? "-"}] {GameNames.Render(f.Text)}"));
                    Conversations.Feed.Info($"{holder.LabelShort} of {other.LabelShort}: {text}");
                }
            },
            DevActions.Throttled(() => SelectedPair() is { } pair ? $"{pair.A.LabelShort} and {pair.B.LabelShort}{(PairKnowledge.Enabled ? "" : " (setting off)")}" : "select two pawns", StatusInterval),
            () => SelectedPair() is not null && AICoreMod.Ledger?.Session is not null));
        InstallRemarks(conversations);
        handles.Add(DevActions.Register("Conversations", "Budget",
            () => Conversations.Feed.Info($"{conversations.Readout()}"),
            DevActions.Throttled(conversations.Readout, StatusInterval)));
    }

    // The remark counts of the session and a remark on the newest event someone saw or heard, forced past the pacing.
    private static void InstallRemarks(Conversations conversations)
    {
        handles.Add(DevActions.Register("Conversations", "Remarks: session counts",
            () => Conversations.Feed.Info($"Remarks: {conversations.Remarks.Readout()}"),
            DevActions.Throttled(conversations.Remarks.Readout, StatusInterval)));
        handles.Add(DevActions.Register("Conversations", "Remark: last witnessed event",
            () =>
            {
                var last = conversations.Remarks.Last ?? throw new InvalidOperationException("no event with witnesses yet this session");
                Report(last.Label, conversations.Remarks.Consider(last, afterThreat: false, forced: true));
            },
            DevActions.Throttled(() => conversations.Remarks.Last is { } last ? $"{last.Label}, severity {last.Envelope.Severity}, {last.Envelope.Pawns.Count(p => p.Role is PawnRole.Witness or PawnRole.Heard)} perceived" : "none yet", StatusInterval),
            () => conversations.Remarks.Last is not null && AICoreMod.Ledger?.Session is not null));
    }

    // The endings the dev action can ask for in place of the roll.
    private static IEnumerable<ConversationEnding> Endings(TriggerSpec spec) => spec.Def switch
    {
        "RomanceAttempt" => [ConversationEnding.RomanceAccepted, ConversationEnding.RomanceRebuffed],
        "MarriageProposal" => [ConversationEnding.ProposalAccepted, ConversationEnding.ProposalRejected],
        "Breakup" => [ConversationEnding.BrokeUp, ConversationEnding.TalkedOut],
        _ => [],
    };

    private static void Report(string what, SchedulerVerdict? verdict)
    {
        if (verdict is null) Conversations.Feed.Info($"{what}: not offered (the Debug line before this says why)");
        else Conversations.Feed.Info($"{what}: {verdict.Admission} ({verdict.Reason})");
    }

    // A recruit attempt now, as the warden's session closes one: vanilla's worker runs and the words follow it.
    private static void RecruitThroughInteraction(Conversations conversations, Pawn warden, Pawn prisoner)
    {
        if (!warden.interactions.TryInteractWith(prisoner, InteractionDefOf.RecruitAttempt))
            throw new InvalidOperationException($"{warden.LabelShort} cannot talk with {prisoner.LabelShort} now");
        Conversations.Feed.Info($"{warden.LabelShort} and {prisoner.LabelShort}: recruit attempt through the interaction ({conversations.PendingCount} pending)");
    }

    // A dyad now between the pair: through TryInteractWith when the game lets them talk (so the hold, the log entry and
    // the fallback all run), else straight to the job without a log entry. A consequential def takes the asked ending
    // in place of its roll. The interaction runs held or not at all: when the hold refuses the pair (a speaker busy,
    // the runtime offline) nothing happens, and the feed and a message say why.
    private static void Force(Conversations conversations, Pawn a, Pawn b, InteractionDef def, ConversationEnding? ending)
    {
        // the debug setting turns the interaction into an insult, which an asked ending cannot survive
        if (ending is { } asked && HoldScope.Effective(def) != def)
        {
            Refused(a, b, def, $"the debug setting \"always social fight\" turns it into an insult; turn it off to ask for {ConversationWords.Of(asked)}");
            return;
        }
        HoldScope.Forced = (a, b, def);
        HoldScope.ForcedEnding = ending;
        bool interacted;
        string? refused;
        try
        {
            interacted = a.interactions.TryInteractWith(b, def);
        }
        finally
        {
            refused = HoldScope.TakeRefusal();
            HoldScope.Forced = null;
            HoldScope.ForcedEnding = null;
        }
        if (refused is not null)
        {
            Refused(a, b, def, refused);
            return;
        }
        if (interacted)
        {
            Conversations.Feed.Info($"{a.LabelShort} and {b.LabelShort}: {HoldScope.Effective(def).defName} through the interaction");
            return;
        }
        if (conversations.Offer(a, b, def, forced: true, out var refusal, askedEnding: ending) is not { } conversation)
        {
            Refused(a, b, def, refusal ?? "it was not admitted");
            return;
        }
        conversations.Begin(conversation);
        Conversations.Feed.Info($"{a.LabelShort} and {b.LabelShort}: {def.defName} without an interaction (they could not talk now)");
    }

    // The menu option runs outside the action, so its refusal goes to the feed and the screen rather than the status.
    private static void Refused(Pawn a, Pawn b, InteractionDef def, string reason)
    {
        var text = $"{a.LabelShort} and {b.LabelShort}: {def.defName} not run, {reason}";
        Conversations.Feed.Warning($"{text}");
        Messages.Message(text, new LookTargets(a), MessageTypeDefOf.RejectInput, historical: false);
    }

    private static Pawn? SelectedPawn()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.Selector is not { } selector) return null;
        var pawns = selector.SelectedObjects.OfType<Pawn>().Where(p => p.RaceProps.Humanlike).ToList();
        return pawns.Count == 1 ? pawns[0] : null;
    }

    // The selected humanlike pawns in the order they were selected, when there are as many as a group takes.
    private static List<Pawn>? SelectedGroup()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.Selector is not { } selector) return null;
        var pawns = selector.SelectedObjects.OfType<Pawn>().Where(p => p.RaceProps.Humanlike).ToList();
        return pawns.Count is >= GroupRules.MinSpeakers and <= GroupRules.MaxSpeakers ? pawns : null;
    }

    // Each colonist of the map in view as the group scan reads it, and the group it would pick now (its pacing aside).
    private static string Gathered(Conversations conversations)
    {
        var map = Find.CurrentMap;
        var text = new StringBuilder("group scan:");
        var members = new List<GroupMember>();
        var pawns = new Dictionary<int, Pawn>();
        foreach (var pawn in map.mapPawns.FreeColonistsSpawned)
        {
            var free = GroupTalk.Free(conversations, pawn);
            var (gathering, table) = GroupTalk.Gathered(pawn);
            text.Append("\n  ").Append(pawn.LabelShort).Append(": ").Append(free ? gathering.ToString() : "not free").Append(table is { } id ? $" at table {id}" : "")
                .Append(", ").Append(pawn.interactions?.CurrentSocialMode.ToString() ?? "no social mode").Append(", ").Append(pawn.CurJobDef?.defName ?? "no job");
            if (!free || gathering == Gathering.None) continue;
            pawns[pawn.thingIDNumber] = pawn;
            members.Add(new GroupMember(pawn.thingIDNumber, pawn.Position.x, pawn.Position.z, gathering, table));
        }
        var tick = (long)Find.TickManager.TicksGame;
        var group = GroupRules.Pick(members, (a, b) => SocialInteractionUtility.IsGoodPositionForInteraction(pawns[a.Pawn], pawns[b.Pawn]), (int)(tick / GenTicks.TickRareInterval));
        text.Append("\n  pick: ").Append(group is null ? "none" : string.Join(", ", group.Select(id => pawns[id].LabelShort)));
        if (group is not null && conversations.Scheduler.PairHeld(ConversationKeys.Group(ConversationCatalog.GroupChat.Def, group), tick)) text.Append(" (held by its throttle)");
        return text.ToString();
    }

    private static (Pawn A, Pawn B)? SelectedPair()
    {
        if (Current.ProgramState != ProgramState.Playing || Find.Selector is not { } selector) return null;
        var pawns = selector.SelectedObjects.OfType<Pawn>().Where(p => p.RaceProps.Humanlike).ToList();
        return pawns.Count == 2 ? (pawns[0], pawns[1]) : null;
    }

    private static string WriteLog(string name, string text)
    {
        var root = AICoreMod.Layout?.Root ?? throw new InvalidOperationException("no RWAI folder");
        var dir = Path.Combine(root, "logs");
        _ = Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, $"{name}-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}.txt");
        File.WriteAllText(path, text);
        return path;
    }
}

// The break-line action's menu: one entry per mental state, labelled as the game labels it, the defName after a label
// two states share ("berserk (BerserkShort)"), states without a label left out, in label order.
internal static class BreakMenu
{
    public static IReadOnlyList<(string DefName, string Text)> Entries(IEnumerable<(string DefName, string? Label)> states)
    {
        var named = states
            .Where(s => !string.IsNullOrWhiteSpace(s.Label))
            .DistinctBy(s => s.DefName, StringComparer.Ordinal)
            .ToList();
        var shared = named.GroupBy(s => s.Label!.Trim(), StringComparer.CurrentCultureIgnoreCase).Where(g => g.Skip(1).Any()).Select(g => g.Key).ToHashSet(StringComparer.CurrentCultureIgnoreCase);
        return
        [
            .. named
                .Select(s => (s.DefName, Text: shared.Contains(s.Label!.Trim()) ? $"{Label(s.DefName, s.Label)} ({s.DefName})" : Label(s.DefName, s.Label)))
                .OrderBy(e => e.Text, StringComparer.CurrentCulture),
        ];
    }

    // The label capitalized as the game's LabelCap would show it, or the defName for a state without one.
    public static string Label(string defName, string? label) =>
        string.IsNullOrWhiteSpace(label) ? defName : char.ToUpper(label.Trim()[0], CultureInfo.CurrentCulture) + label.Trim()[1..];
}
