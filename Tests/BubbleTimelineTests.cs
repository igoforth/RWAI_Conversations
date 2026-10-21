namespace AIConversations.Tests;

public class BubbleTimelineTests
{
    [Theory]
    [InlineData(0, 2.5)]
    [InlineData(10, 2.55)]
    [InlineData(60, 5.3)]
    [InlineData(140, 9.7)]
    [InlineData(400, 10.0)]
    public void A_line_shows_for_two_seconds_plus_a_little_per_character_within_bounds(int characters, double seconds) =>
        Assert.Equal(seconds, BubbleTimeline.Duration(characters), 3);

    [Fact]
    public void A_line_without_spaces_reads_longer_per_character()
    {
        Assert.Equal(10, BubbleTimeline.Length("Not again."));
        Assert.True(BubbleTimeline.Length("又来了，真是的。") > 2 * "又来了，真是的。".Length);
        var playback = new Playback("c", [], [(0, new string('話', 60), false)], 1);
        Assert.True(BubbleTimeline.Duration(playback.Lengths[0]) > BubbleTimeline.Duration(60));
    }

    [Fact]
    public void Lines_play_in_order_with_a_gap_between_them()
    {
        int[] lengths = [10, 60];
        var first = BubbleTimeline.Duration(10);

        Assert.Equal(0, BubbleTimeline.At(lengths, 1.0)?.Line);
        Assert.Null(BubbleTimeline.At(lengths, first + 0.1));
        Assert.Equal(1, BubbleTimeline.At(lengths, first + BubbleTimeline.Gap + 0.5)?.Line);
        Assert.Null(BubbleTimeline.At(lengths, BubbleTimeline.Total(lengths) + 0.01));
        Assert.Equal(first + BubbleTimeline.Gap + BubbleTimeline.Duration(60), BubbleTimeline.Total(lengths), 6);
    }

    [Fact]
    public void A_line_fades_in_and_out()
    {
        int[] lengths = [10];
        Assert.Equal(0.5f, BubbleTimeline.At(lengths, 0.1)!.Value.Alpha, 3);
        Assert.Equal(1f, BubbleTimeline.At(lengths, 1.0)!.Value.Alpha, 3);
        Assert.Equal(0.5f, BubbleTimeline.At(lengths, BubbleTimeline.Duration(10) - 0.1)!.Value.Alpha, 3);
    }

    [Fact]
    public void The_waiting_dots_cycle_from_one_to_three() =>
        Assert.Equal([1, 2, 3, 1], new[] { 0.0, 0.5, 1.0, 1.5 }.Select(BubbleTimeline.Dots));

    [Fact]
    public void What_follows_a_conversation_runs_once_after_its_last_line_and_never_after_a_clear()
    {
        var overlay = new BubbleOverlay();
        var finished = 0;
        var playback = new Playback("c1", [], [(0, "Say it again.", false), (1, "Gladly.", true)], 1) { Finished = () => finished++ };
        var total = BubbleTimeline.Total(playback.Lengths);
        overlay.Play(playback);
        overlay.Advance(0, paused: false);
        overlay.Advance(total - 0.1, paused: false);
        overlay.Advance(total + 5, paused: true);
        Assert.Equal(0, finished);
        overlay.Advance(total + 5.2, paused: false);
        Assert.Equal(1, finished);
        overlay.Advance(total + 6, paused: false);
        Assert.Equal(1, finished);
        Assert.Equal(0, overlay.Count);

        overlay.Play(new Playback("c2", [], [(0, "Hm.", true)], 1) { Finished = () => finished++ });
        overlay.Clear();
        overlay.Advance(total + 20, paused: false);
        Assert.Equal(1, finished);
    }
}

public class CoreVersionTests
{
    [Fact]
    public void An_older_core_is_refused_with_a_readable_message()
    {
        Assert.Null(AIConversationsMod.CheckCoreVersion(AIConversationsMod.MinimumCoreVersion));
        Assert.Null(AIConversationsMod.CheckCoreVersion("not a version"));
        var problem = AIConversationsMod.CheckCoreVersion("0.0.1.0");
        Assert.NotNull(problem);
        Assert.Contains(AIConversationsMod.MinimumCoreVersion, problem, StringComparison.Ordinal);
    }
}
