using AICore;
using AICore.Conversations;
using UnityEngine;
using Verse;

namespace AIConversations;

// The player's choices: whether colonists talk at all, and the rate multiplier.
public class ConversationSettings : ModSettings
{
    public bool ColonistsTalk = true;
    public ConversationRate Rate = ConversationRate.Normal;

    public override void ExposeData()
    {
        base.ExposeData();
        Scribe_Values.Look(ref ColonistsTalk, "colonistsTalk", true);
        Scribe_Values.Look(ref Rate, "rate", ConversationRate.Normal);
    }
}

// The card's page: the checkbox and the rate picker, each with the info icon in the row's last column.
internal sealed class ConversationSettingsPage(ConversationSettings settings, Action changed) : SettingsCardPage
{
    public override void Draw(Rect inRect)
    {
        var listing = new Listing_Standard();
        listing.Begin(inRect);
        var talk = settings.ColonistsTalk;
        InfoNotice.CheckboxWithInfo(listing, "RWAI_Conversations_ColonistsTalk".Translate(), ref talk, "RWAI_Conversations_ColonistsTalk".Translate(), "RWAI_Conversations_ColonistsTalkInfo".Translate());
        listing.Gap(6f);
        var row = listing.GetRect(Text.LineHeight + 6f);
        var columns = SettingsRowLayout.Compute(row, 0.4f, row.height);
        Widgets.Label(columns.Label, "RWAI_Conversations_Rate".Translate());
        if (Widgets.ButtonText(columns.Control, RateLabel(settings.Rate)))
        {
            var options = Enum.GetValues<ConversationRate>().Select(rate => new FloatMenuOption(RateLabel(rate), () => Pick(rate))).ToList();
            Find.WindowStack.Add(new FloatMenu(options));
        }
        _ = InfoNotice.Button(columns.Info, "RWAI_Conversations_Rate".Translate(), "RWAI_Conversations_RateInfo".Translate());
        listing.End();
        if (talk != settings.ColonistsTalk)
        {
            settings.ColonistsTalk = talk;
            changed();
        }
    }

    private void Pick(ConversationRate rate)
    {
        settings.Rate = rate;
        changed();
    }

    public override void Write() => settings.Write();

    public static string RateLabel(ConversationRate rate) => ("RWAI_Conversations_Rate" + rate).Translate();
}
