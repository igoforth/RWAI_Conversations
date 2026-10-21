using UnityEngine;

namespace AIConversations.Tests;

public class BubbleLayoutTests
{
    private const float LineHeight = 20f;
    private const float ScreenWidth = 1920f;
    private const float ScreenHeight = 1080f;

    private static readonly string LongLine =
        "I told you the wall would not hold through another raid, and now look at it: half of it is rubble and the rest leans.";

    private static readonly string LongCjk = new('話', 140);

    // The game's wrap as the Waylith text layout does it: words broken at spaces, a word wider than the line broken
    // between characters; Latin characters 7 wide, Han 14.
    private static float CharWidth(char c) => c >= '⺀' ? 14f : 7f;

    private static float LineWidth(string text) => text.Sum(CharWidth);

    private static int Lines(string text, float width)
    {
        var lines = 1;
        var x = 0f;
        foreach (var word in text.Split(' '))
        {
            var w = LineWidth(word);
            var space = x > 0 ? CharWidth(' ') : 0f;
            if (x > 0 && x + space + w > width + 0.01f) { lines++; x = 0; space = 0; }
            if (w <= width + 0.01f) { x += space + w; continue; }
            foreach (var c in word)
            {
                if (x > 0 && x + CharWidth(c) > width + 0.01f) { lines++; x = 0; }
                x += CharWidth(c);
            }
        }
        return lines;
    }

    private static BubbleMeasure Measure() => new(LineWidth, (text, width) => Lines(text, width) * LineHeight, LineHeight);

    private static float TextWidth(Vector2 size) => size.x - (2 * BubbleLayout.PadX);

    private static int ShownLines(string text, Vector2 size) => Lines(text, TextWidth(size));

    [Fact]
    public void A_short_line_shrinks_to_its_text_on_one_line()
    {
        var size = BubbleLayout.Size("Hm, fine.", Measure(), ScreenWidth);

        Assert.True(size.x < BubbleLayout.MaxWidth);
        Assert.True(TextWidth(size) >= LineWidth("Hm, fine."));
        Assert.Equal(LineHeight + 1f + (2 * BubbleLayout.PadY), size.y);
    }

    [Fact]
    public void The_waiting_dots_keep_a_minimum_width() =>
        Assert.Equal(BubbleLayout.MinWidth, BubbleLayout.Size(". ", Measure(), ScreenWidth).x);

    [Theory]
    [InlineData(60)]
    [InlineData(100)]
    [InlineData(140)]
    [InlineData(280)]
    public void A_long_line_wraps_and_the_bubble_grows_to_hold_every_line(int characters)
    {
        var text = string.Concat(Enumerable.Repeat(LongLine + " ", 3))[..characters].TrimEnd();
        var size = BubbleLayout.Size(text, Measure(), ScreenWidth);

        Assert.True(size.x <= BubbleLayout.WideWidth);
        var lines = ShownLines(text, size);
        Assert.True(size.y - (2 * BubbleLayout.PadY) >= lines * LineHeight, $"{lines} lines in {size.y}");
    }

    [Fact]
    public void A_line_that_fits_four_lines_keeps_the_ordinary_width()
    {
        var size = BubbleLayout.Size(LongLine, Measure(), ScreenWidth);

        Assert.True(size.x <= BubbleLayout.MaxWidth);
        Assert.InRange(ShownLines(LongLine, size), 2, BubbleLayout.WideAfterLines);
    }

    [Fact]
    public void Text_without_spaces_wraps_between_characters_and_widens_past_four_lines()
    {
        var size = BubbleLayout.Size(LongCjk, Measure(), ScreenWidth);

        Assert.True(size.x > BubbleLayout.MaxWidth);
        Assert.True(size.x <= BubbleLayout.WideWidth);
        var lines = ShownLines(LongCjk, size);
        Assert.Equal(lines * LineHeight + 1f + (2 * BubbleLayout.PadY), size.y);
    }

    [Fact]
    public void A_wrapped_bubble_is_narrowed_without_adding_a_line()
    {
        var measure = Measure();
        var size = BubbleLayout.Size(LongLine, measure, ScreenWidth);
        var atCap = Lines(LongLine, BubbleLayout.MaxWidth - (2 * BubbleLayout.PadX));

        Assert.Equal(atCap, ShownLines(LongLine, size));
        Assert.True(Lines(LongLine, TextWidth(size) - 2f) > atCap || TextWidth(size) - 2f < (BubbleLayout.MaxWidth - (2 * BubbleLayout.PadX)) / 2f);
    }

    [Fact]
    public void A_narrow_screen_caps_the_width_and_the_text_still_fits()
    {
        var size = BubbleLayout.Size(LongLine, Measure(), 200f);

        Assert.True(size.x <= 200f - (2 * BubbleLayout.Margin));
        Assert.True(size.y - (2 * BubbleLayout.PadY) >= ShownLines(LongLine, size) * LineHeight);
    }

    [Fact]
    public void A_bubble_sits_centred_over_its_speaker_with_the_tail_under_it()
    {
        var head = new Vector2(500f, 400f);
        var placed = BubbleLayout.Place([(head, new Vector2(120f, 40f))], ScreenWidth, ScreenHeight)[0];

        Assert.Equal(head.x, placed.Box.center.x, 3);
        Assert.Equal(head.y - BubbleLayout.Lift - BubbleLayout.TailHeight, placed.Box.yMax, 3);
        Assert.NotNull(placed.Tail);
        Assert.Equal(head.x, placed.Tail!.Value.center.x, 3);
    }

    [Fact]
    public void Bubbles_stay_on_screen_at_the_edges()
    {
        var size = new Vector2(240f, 80f);
        var placed = BubbleLayout.Place([(new Vector2(10f, 30f), size), (new Vector2(ScreenWidth - 5f, 700f), size)], ScreenWidth, ScreenHeight);

        foreach (var p in placed)
        {
            Assert.True(p.Box.xMin >= BubbleLayout.Margin && p.Box.xMax <= ScreenWidth - BubbleLayout.Margin);
            Assert.True(p.Box.yMin >= BubbleLayout.Margin && p.Box.yMax <= ScreenHeight - BubbleLayout.Margin);
        }
        // pushed down from the top edge, the first box no longer points at its head
        Assert.Null(placed[0].Tail);
        // pushed in from the right edge, the second keeps its tail, inside the box
        Assert.NotNull(placed[1].Tail);
        Assert.True(placed[1].Tail!.Value.xMax <= placed[1].Box.xMax - BubbleLayout.PadX);
    }

    [Fact]
    public void A_bubble_that_would_overlap_one_placed_before_it_stacks_above_it()
    {
        var tall = new Vector2(240f, 140f);
        var placed = BubbleLayout.Place([(new Vector2(600f, 600f), tall), (new Vector2(640f, 620f), new Vector2(200f, 50f))], ScreenWidth, ScreenHeight);

        Assert.NotNull(placed[0].Tail);
        Assert.True(placed[1].Box.yMax <= placed[0].Box.yMin - BubbleLayout.StackGap + 0.01f);
        Assert.Null(placed[1].Tail);
    }

    [Fact]
    public void Pawns_sitting_close_keep_their_bubbles_over_their_own_heads_by_sliding_sideways()
    {
        // two pawns at a table a cell or two apart, short lines: the second box slides clear and still points at its head
        var first = new Vector2(600f, 600f);
        var second = new Vector2(670f, 600f);
        var placed = BubbleLayout.Place([(first, new Vector2(80f, 26f)), (second, new Vector2(70f, 26f))], ScreenWidth, ScreenHeight);

        Assert.False(placed[0].Box.Overlaps(placed[1].Box));
        Assert.Equal(placed[0].Box.y, placed[1].Box.y, 3);
        Assert.NotNull(placed[1].Tail);
        Assert.Equal(second.x, placed[1].Tail!.Value.center.x, 3);
    }

    [Fact]
    public void A_bubble_too_wide_to_slide_off_its_neighbour_stacks_and_loses_its_tail()
    {
        var placed = BubbleLayout.Place([(new Vector2(600f, 600f), new Vector2(240f, 40f)), (new Vector2(650f, 600f), new Vector2(240f, 40f))], ScreenWidth, ScreenHeight);

        Assert.False(placed[0].Box.Overlaps(placed[1].Box));
        Assert.Null(placed[1].Tail);
        Assert.True(placed[1].Box.yMax <= placed[0].Box.yMin);
    }

    [Fact]
    public void A_bubble_with_no_room_above_stacks_below_instead()
    {
        var placed = BubbleLayout.Place([(new Vector2(600f, 120f), new Vector2(240f, 60f)), (new Vector2(620f, 130f), new Vector2(200f, 60f))], ScreenWidth, ScreenHeight);

        Assert.True(placed[1].Box.yMin >= placed[0].Box.yMax + BubbleLayout.StackGap - 0.01f);
    }

    [Fact]
    public void Bubbles_far_apart_both_keep_their_place()
    {
        var size = new Vector2(200f, 60f);
        var placed = BubbleLayout.Place([(new Vector2(300f, 600f), size), (new Vector2(900f, 600f), size)], ScreenWidth, ScreenHeight);

        Assert.All(placed, p => Assert.NotNull(p.Tail));
    }

    [Fact]
    public void A_thought_trails_two_shrinking_dots_from_the_box_and_clear_of_the_head()
    {
        var head = new Vector2(600f, 600f);
        var placed = BubbleLayout.Place([(head, new Vector2(200f, 40f))], ScreenWidth, ScreenHeight)[0];
        var (near, far) = BubbleLayout.ThoughtDots(placed.Tail!.Value);

        Assert.True(near.yMin >= placed.Box.yMax);
        Assert.True(far.yMin > near.yMax);
        Assert.True(far.width < near.width);
        Assert.Equal(near.center.x, far.center.x, 3);
        Assert.True(far.yMax <= head.y);
    }
}
