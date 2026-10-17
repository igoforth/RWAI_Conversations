using System.Globalization;
using System.Text;
using AICore;
using AICore.Diagnostics;
using AICore.Ledger;
using RimWorld;
using Verse;

namespace AIConversations;

// The Actions tab's Conversations group (Debug builds): force a dyad between the two selected pawns with a def picked
// from a menu, dump the game's conversations to RWAI/logs/, and read out the scheduler's budget.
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
                var options = AICore.Conversations.ConversationCatalog.PhaseOne
                    .Select(spec => DefDatabase<InteractionDef>.GetNamedSilentFail(spec.Def))
                    .OfType<InteractionDef>()
                    .Select(def => new FloatMenuOption(def.LabelCap, () => Force(conversations, a, b, def)))
                    .ToList();
                Find.WindowStack.Add(new FloatMenu(options));
            },
            DevActions.Throttled(() => SelectedPair() is { } pair ? $"{pair.A.LabelShort} -> {pair.B.LabelShort}" : "select two pawns", StatusInterval),
            () => SelectedPair() is not null && AICoreMod.Ledger?.Session is not null));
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
        handles.Add(DevActions.Register("Conversations", "Budget",
            () => Conversations.Feed.Info($"{conversations.Readout()}"),
            DevActions.Throttled(conversations.Readout, StatusInterval)));
    }

    // A dyad now between the pair: through TryInteractWith when the game lets them talk (so the hold, the log entry and
    // the fallback all run), else straight to the job without a log entry.
    private static void Force(Conversations conversations, Pawn a, Pawn b, InteractionDef def)
    {
        HoldScope.Forced = (a, b, def);
        bool interacted;
        try
        {
            interacted = a.interactions.TryInteractWith(b, def);
        }
        finally
        {
            HoldScope.Forced = null;
        }
        if (interacted)
        {
            Conversations.Feed.Info($"{a.LabelShort} and {b.LabelShort}: {def.defName} through the interaction");
            return;
        }
        if (conversations.Offer(a, b, def, forced: true) is not { } conversation)
            throw new InvalidOperationException("the scheduler declined (see the feed for the reason)");
        conversations.Begin(conversation);
        Conversations.Feed.Info($"{a.LabelShort} and {b.LabelShort}: {def.defName} without an interaction (they could not talk now)");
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
