using AICore;
using HarmonyLib;
using Verse;

namespace AIConversations;

public class AIConversationsMod : Mod, ISettingsCardProvider
{
    public static readonly ModLog Log = new("RWAI Conversations");

    // AIConversations binds to AICore's public surface (the conversation job, rules and topics in RWAI.Core,
    // InteractionCapture, Witnesses, ProfileService.VoiceCard and PromptRecords, the card contract, the Profile tab's
    // sections, EventFeed.Listen and the event's place for remarks), so it needs at least
    // this AICore version; the mods are released together on the Workshop. An older AICore gets a readable error and no
    // patches.
    public const string MinimumCoreVersion = "0.0.22.0";

    // Interaction Bubbles draws the log's text in bubbles of its own; with it active, the log keeps vanilla's sentence
    // for an entry the overlay already played.
    public const string InteractionBubblesId = "Jaxe.Bubbles";

    private static readonly HashSet<string> loggedOnce = new(StringComparer.Ordinal);
    private SettingsCard? card;

    public static string? CoreVersionProblem { get; private set; }

    public static ConversationSettings? Settings { get; private set; }

    internal static Conversations? Conversations { get; private set; }

    public static bool InteractionBubblesActive { get; private set; }

    // What patching left out (ModPatches). The hold's patches only work together (a hold whose thought skip or fight
    // roll is missing would lose vanilla's effects), so one failure takes every patch of the mod off again and the
    // colonists talk as vanilla has them; the card says so.
    public static PatchReport? Patches { get; private set; }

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
        var patches = ModPatches.Apply(harmony, typeof(AIConversationsMod).Assembly, Log, "RWAI_Conversations_FeatureTalk");
        Patches = patches;
        if (patches.Failed)
        {
            harmony.UnpatchAll(harmony.Id);
            Conversations = null;
            Log.Error($"Conversations are off for this session: {patches.Failures.Count} of the hold's patches could not be applied, so none are kept and colonists talk as in the base game.");
            return;
        }
        TopicCapture.Install(harmony);
        // what the colony perceives, for the remarks of those who saw or heard it (no patch of its own: AICore's feed)
        _ = AICoreMod.Events?.Listen(Conversations.Remarks.Written);
        ProfileTabSections.Add(new ConversationProfileSection(Conversations));
        ProfileTabSections.Add(new KnowledgeProfileSection());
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
        NeedsAttention: () => Patches?.Failed == true,
        Tooltip: ModPatches.Tooltip(Content.ModMetaData.Description, Patches));

    private static string StatusLine()
    {
        if (CoreVersionProblem is not null) return CoreVersionProblem;
        if (Patches?.Failed == true) return "RWAI_Conversations_StatusPatchFailed".Translate().ToString();
        if (Settings is not { } settings) return "";
        return settings.ColonistsTalk
            ? "RWAI_Conversations_StatusOn".Translate(ConversationSettingsPage.RateLabel(settings.Rate)).ToString()
            : "RWAI_Conversations_StatusOff".Translate().ToString();
    }

    // Empty category keeps the mod out of the Options list; its card is reachable from AICore's settings.
    public override string SettingsCategory() => "";
}
