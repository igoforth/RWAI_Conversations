namespace AIConversations.Tests;

public class BreakMenuTests
{
    [Fact]
    public void Each_state_shows_once_labelless_ones_are_left_out_and_a_shared_label_names_its_def()
    {
        (string, string?)[] states =
        [
            ("Berserk", "berserk"),
            ("BerserkShort", "berserk"),
            ("Berserk", "berserk"),
            ("Wander_Sad", "sad wandering"),
            ("Wander_Sad", "sad wandering"),
            ("Unnamed", null),
            ("Blank", " "),
            ("Binging_Food", "food binge"),
        ];

        var entries = BreakMenu.Entries(states);

        Assert.Equal(["Berserk (Berserk)", "Berserk (BerserkShort)", "Food binge", "Sad wandering"], entries.Select(e => e.Text));
        Assert.Equal(["Berserk", "BerserkShort", "Binging_Food", "Wander_Sad"], entries.Select(e => e.DefName));
    }

    [Fact]
    public void A_state_without_a_label_reads_as_its_def_name() => Assert.Equal("Catatonic", BreakMenu.Label("Catatonic", null));
}
