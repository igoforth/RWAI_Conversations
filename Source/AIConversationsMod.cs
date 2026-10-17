using AICore;
using HarmonyLib;
using Verse;

namespace AIConversations;

public class AIConversationsMod : Mod, ISettingsCardProvider
{
    public static readonly ModLog Log = new("RWAI Conversations");

    // AIConversations binds to AICore's public surface (the conversation job and rules in RWAI.Core, InteractionCapture,
    // Witnesses, ProfileService.Card, the card contract), so it needs at least this AICore version; the mods are
    // released together on the Workshop. An older AICore gets a readable error and no patches.
    public const string MinimumCoreVersion = "0.0.2.0";

    // Interaction Bubbles draws the log's text in bubbles of its own; with it active, the log keeps vanilla's sentence
    // for an entry the overlay already played.
    public const string InteractionBubblesId = "Jaxe.Bubbles";

    private static readonly HashSet<string> loggedOnce = new(StringComparer.Ordinal);
    private SettingsCard? card;

    public static string? CoreVersionProblem { get; private set; }

    public static ConversationSettings? Settings { get; private set; }

    internal static Conversations? Conversations { get; private set; }

    public static bool InteractionBubblesActive { get; private set; }

    public AIConversationsMod(ModContentPack content)
        : base(content)
    {
        ArgumentNullException.ThrowIfNull(content);
        CoreVersionProblem = CheckCoreVersion(ModLister.GetActiveModWithIdentifier("trojan.aicore")?.ModVersion);
        if (CoreVersionProblem is not null)
        {
            Log.Error(CoreVersionProblem);
            return;
        }

        var settings = GetSettings<ConversationSettings>();
        Settings = settings;
        Conversations = new Conversations(settings);
        InteractionBubblesActive = ModsConfig.IsActive(InteractionBubblesId);

        Harmony harmony = new("net.trojan.rimworld.mod.AIConversations");
        harmony.PatchAll();
#if DEVLOG
        ConversationDevActions.Install(Conversations);
#endif
    }

    // The message for the log and the settings card when AICore is older than this mod needs, else null.
    public static string? CheckCoreVersion(string? coreVersion)
    {
        if (!Version.TryParse(coreVersion, out var found)) return null;
        var required = Version.Parse(MinimumCoreVersion);
        return found >= required
            ? null
            : $"RimWorldAI Conversations needs RimWorldAI Core {required} or newer, but {found} is installed. Update RimWorldAI Core and restart the game.";
    }

    // A failure in something that runs every frame is logged once per site.
    internal static void LogOnce(string site, string message)
    {
        if (loggedOnce.Add(site)) Log.Error(message);
    }

    // The card on AICore's settings shelf: its page holds the three settings, its status line the state in a few words.
    public SettingsCard SettingsCard => card ??= new SettingsCard(
        Content.Name,
        () => SettingsCardBanner.Load(Content),
        StatusLine,
        Settings is { } settings ? new ConversationSettingsPage(settings, settings.Write) : null,
        Tooltip: Content.ModMetaData.Description);

    private static string StatusLine()
    {
        if (CoreVersionProblem is not null) return CoreVersionProblem;
        if (Settings is not { } settings) return "";
        return settings.ColonistsTalk
            ? "RWAI_Conversations_StatusOn".Translate(ConversationSettingsPage.RateLabel(settings.Rate)).ToString()
            : "RWAI_Conversations_StatusOff".Translate().ToString();
    }

    // Empty category keeps the mod out of the Options list; its card is reachable from AICore's settings.
    public override string SettingsCategory() => "";
}
