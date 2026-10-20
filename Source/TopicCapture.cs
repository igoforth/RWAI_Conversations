using HarmonyLib;
using Verse;
using Verse.Grammar;

namespace AIConversations;

// Vanilla's chitchat subject as the play log shows it (CONVERSATION.md 19): the entry's sentence is resolved again,
// under the entry's own seed as the log resolves it, while a postfix on the grammar resolver keeps what its "subject"
// symbol came to ("pets", "the weather"), so a talk on vanilla's topic agrees with the log line above it. The patch is
// applied on its own, outside the hold's patches: without it a chitchat's topic is drawn from the game's own
// TalkTopicLight rules instead.
internal static class TopicCapture
{
    public const string SubjectKeyword = "subject";
    public const string LightKeyword = "TalkTopicLight";

    [ThreadStatic]
    private static string? keyword;

    [ThreadStatic]
    private static string? captured;

    public static bool Installed { get; private set; }

    public static void Install(Harmony harmony)
    {
        try
        {
            var target = AccessTools.Method(typeof(GrammarResolver), "TryResolveRecursive");
            if (target is null)
            {
                AIConversationsMod.Log.Warning("The chitchat topic reader found no grammar resolver to read; chitchat topics come from the game's word lists.");
                return;
            }
            _ = harmony.Patch(target, postfix: new HarmonyMethod(typeof(TopicCapture), nameof(Postfix)));
            Installed = true;
        }
        catch (Exception ex)
        {
            AIConversationsMod.Log.Warning($"The chitchat topic reader could not be applied ({ex.Message}); chitchat topics come from the game's word lists.");
        }
    }

    // Keeps the first resolution of the keyword asked for, while one is asked for.
    public static void Postfix(GrammarResolver.RuleEntry entry, ref string output, bool __result)
    {
        if (keyword is null || captured is not null || !__result || entry is null) return;
        if (string.Equals(entry.rule?.keyword, keyword, StringComparison.Ordinal)) captured = output;
    }

    // What the entry's subject symbol resolves to as the log shows it to the initiator, or null when the entry's rules
    // have none or the patch is not in.
    public static string? Subject(PlayLogEntry_Interaction entry, Pawn initiator)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (!Installed) return null;
        keyword = SubjectKeyword;
        captured = null;
        try
        {
            _ = entry.ToGameStringFromPOV_Worker(initiator, false);
            return captured;
        }
        finally
        {
            keyword = null;
            captured = null;
        }
    }

    // A light topic as the game's own rules resolve one, in the game's language, under the seed given.
    public static string? Light(int seed)
    {
        Rand.PushState(seed);
        try
        {
            var text = GrammarResolver.Resolve(LightKeyword, new GrammarRequest());
            return string.IsNullOrWhiteSpace(text) || text.Contains("CANNOT_RESOLVE", StringComparison.Ordinal) ? null : text.Trim();
        }
        finally
        {
            Rand.PopState();
        }
    }
}
