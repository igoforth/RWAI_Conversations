using AICore;
using AICore.Conversations;
using AICore.Ledger;
using AICore.Profiles;
using RimWorld;
using Verse;

namespace AIConversations;

// The Profile tab's list of a pawn's recent conversations (CONVERSATION.md 9.5): when, with whom, and what they spoke
// of (the gist, else the kind of talk), newest first, from the session's conversations in memory (TopicLedger); a pawn
// with none shows no section. The lines themselves stay in the log and the ledger.
internal sealed class ConversationProfileSection(Conversations conversations) : IProfileTabSection
{
    public const int Shown = 8;

    public float Draw(Pawn pawn, float width, float y)
    {
        var talks = conversations.Topics.Recent(pawn.thingIDNumber, Shown);
        if (talks.Count == 0) return y;
        (_, y) = ITab_Profile.Header("RWAI_Conversations_Recent".Translate(), null, width, y);
        var now = (long)Find.TickManager.TicksGame;
        foreach (var talk in talks)
        {
            var when = TopicReader.Ago(now - talk.Tick).CapitalizeFirst();
            var what = talk.Gist is { Length: > 0 } gist ? GameNames.Render(gist) : Kind(talk);
            var others = talk.Speakers.Where(s => s.Id != pawn.thingIDNumber).Select(Name).ToList();
            var line = others.Count == 0
                ? "RWAI_Conversations_RecentAlone".Translate(when, what).Resolve()
                : "RWAI_Conversations_RecentWith".Translate(when, others.ToCommaList(useAnd: true), what).Resolve();
            y = ITab_Profile.Paragraph(line, width, y) + 2f;
        }
        return y + ProfileTabLayout.Gap * 2f;
    }

    public static string Name(PawnRef pawn) => GameNames.Directory.Resolve(NameKeys.Pawn(pawn.Id)) ?? pawn.Name;

    // The kind of talk in the game's words: the interaction's label, or the situation's own.
    private static string Kind(Talk talk) => talk.Trigger switch
    {
        "fight_aftermath" => "RWAI_Conversations_KindFightAftermath".Translate().Resolve(),
        "mental_break" => "RWAI_Conversations_KindMentalBreak".Translate().Resolve(),
        _ => (talk.Def is null ? null : DefDatabase<InteractionDef>.GetNamedSilentFail(talk.Def)?.label) ?? talk.Def ?? talk.Trigger,
    };
}

// The Profile tab's "What they know of others" (pair knowledge, CONVERSATION.md 25): one line per person the pawn has
// learned of in conversation, how it sees them, then the facts under it, newest person first; read only, from the
// shelf in memory. Texts in another language than the game's are left out and the pawn goes to the translator. Shown
// while the setting is on.
internal sealed class KnowledgeProfileSection : IProfileTabSection
{
    public const int Shown = 6;

    public float Draw(Pawn pawn, float width, float y)
    {
        if (!PairKnowledge.Enabled) return y;
        var rows = PairKnowledge.Shelf.Of(pawn.thingIDNumber);
        if (rows.Count == 0) return y;
        var language = UpdateLanguage.ActiveLanguage;
        if (rows.Any(r => r.Row.Mismatched(language))) AICoreMod.Profiles?.Translations.Stale(pawn.thingIDNumber);
        var shown = rows.Select(r => (r.Other, Row: r.Row.InLanguage(language).Map(GameNames.Render))).Where(r => !r.Row.IsEmpty).Take(Shown).ToList();
        if (shown.Count == 0) return y;
        (_, y) = ITab_Profile.Header("RWAI_Conversations_KnowsOf".Translate(), null, width, y);
        foreach (var (other, row) in shown)
        {
            var name = GameNames.Directory.Resolve(NameKeys.Pawn(other)) ?? PawnLookup.Find(other)?.LabelShort ?? "?";
            y = ITab_Profile.Paragraph("RWAI_Conversations_KnowsOfImpression".Translate(name, row.Impression ?? "").Resolve().TrimEnd(' ', ':'), width, y) + 2f;
            foreach (var fact in row.Facts) y = ITab_Profile.Paragraph("RWAI_Conversations_KnowsOfFact".Translate(fact.Text).Resolve(), width, y) + 2f;
        }
        return y + ProfileTabLayout.Gap * 2f;
    }
}
