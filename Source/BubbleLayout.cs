using UnityEngine;

namespace AIConversations;

// How a speech bubble is sized and placed, the rect math alone: the game's measuring comes in through a BubbleMeasure,
// so it is tested without the game. A bubble fits its text the way a flex item does: as wide as the text on one line,
// up to MaxWidth, past which the text wraps onto as many lines as it needs and the bubble grows down to hold them;
// nothing is ever cut. A line that would still need more than WideAfterLines lines widens to WideWidth instead, so a
// long line (a CJK one above all, which breaks between any two characters) stays a readable block rather than a
// tower. A wrapped bubble is then narrowed to the least width that keeps its line count, so its lines come out even.
internal static class BubbleLayout
{
    public const float MaxWidth = 260f;
    public const float WideWidth = 380f;
    public const int WideAfterLines = 4;
    public const float MinWidth = 28f;
    public const float PadX = 6f;
    public const float PadY = 3f;
    // between the box and the screen's edge, between the box's bottom and the speaker's head, between stacked boxes
    public const float Margin = 8f;
    public const float Lift = 6f;
    public const float StackGap = 4f;
    public const float TailWidth = 6f;
    public const float TailHeight = 5f;
    public const float NearDot = 4f;
    public const float FarDot = 2f;

    // The box around text: its width and height in UI units, the text's area being the box less PadX and PadY.
    public static Vector2 Size(string text, BubbleMeasure measure, float screenWidth)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(measure);
        var room = Math.Max(MinWidth, screenWidth - (2 * Margin)) - (2 * PadX);
        var natural = (float)Math.Ceiling(measure.LineWidth(text)) + 1f;
        var cap = Math.Min(MaxWidth - (2 * PadX), room);
        if (measure.Height(text, Math.Min(natural, cap)) > (measure.LineHeight * WideAfterLines) + 0.5f)
            cap = Math.Min(WideWidth - (2 * PadX), room);
        var inner = Math.Min(natural, cap);
        var height = measure.Height(text, inner);
        if (natural > cap) inner = Balanced(text, measure, inner, height);
        var width = Math.Max(MinWidth, inner + (2 * PadX));
        return new Vector2(width, (float)Math.Ceiling(height) + 1f + (2 * PadY));
    }

    // The least width, down to half the cap, whose wrap is no taller than at the cap.
    private static float Balanced(string text, BubbleMeasure measure, float cap, float height)
    {
        var low = cap / 2f;
        var high = cap;
        for (var i = 0; i < 8 && high - low > 1f; i++)
        {
            var mid = (low + high) / 2f;
            if (measure.Height(text, mid) <= height + 0.5f) high = mid;
            else low = mid;
        }
        return (float)Math.Ceiling(high);
    }

    // Each box placed over its speaker's head in the order given (the most important first): centred over the head
    // and lifted clear of it, kept Margin inside the screen. A box that would overlap one already placed first slides
    // sideways, the shorter way, as far as its tail can still reach down to its own head, which keeps pawns sitting
    // close each under their own words; failing that it moves up past the boxes in its way, or down below them when
    // that would leave the screen, and loses its tail; when nothing fits it stays where it sat.
    public static IReadOnlyList<BubblePlacement> Place(IReadOnlyList<(Vector2 Head, Vector2 Size)> bubbles, float screenWidth, float screenHeight)
    {
        ArgumentNullException.ThrowIfNull(bubbles);
        var placed = new List<BubblePlacement>(bubbles.Count);
        foreach (var (head, size) in bubbles)
        {
            var natural = Clamp(head.y - Lift - TailHeight - size.y, Margin, screenHeight - Margin - size.y);
            var x = Clamp(head.x - (size.x / 2f), Margin, screenWidth - Margin - size.x);
            if (Slid(placed, head.x, x, natural, size, screenWidth) is { } slid) x = slid;
            var y = Stacked(placed, x, natural, size, -1, screenHeight) ?? Stacked(placed, x, natural, size, 1, screenHeight) ?? natural;
            var box = new Rect(x, y, size.x, size.y);
            var attached = Math.Abs(y - (head.y - Lift - TailHeight - size.y)) < 0.5f;
            var tail = attached ? new Rect(Clamp(head.x - (TailWidth / 2f), box.x + PadX, box.xMax - PadX - TailWidth), box.yMax - 1f, TailWidth, TailHeight + 1f) : (Rect?)null;
            placed.Add(new BubblePlacement(box, tail));
        }
        return placed;
    }

    // The x a box overlapping a placed one slides to, left or right, whichever moves it less, so it clears every placed
    // box at its own height while its tail still fits under it above the head and it stays on screen; null when no
    // such x exists (or nothing is in the way).
    private static float? Slid(List<BubblePlacement> placed, float headX, float x, float y, Vector2 size, float screenWidth)
    {
        if (!placed.Exists(p => Overlaps(p.Box, x, y, size))) return null;
        float? best = null;
        foreach (var direction in new[] { -1, 1 })
        {
            var at = x;
            for (var moves = 0; moves <= placed.Count; moves++)
            {
                var hit = placed.FirstOrDefault(p => Overlaps(p.Box, at, y, size));
                if (hit is null)
                {
                    if (best is null || Math.Abs(at - x) < Math.Abs(best.Value - x)) best = at;
                    break;
                }
                at = direction < 0 ? hit.Box.xMin - (2 * StackGap) - size.x - 0.01f : hit.Box.xMax + (2 * StackGap) + 0.01f;
                if (at < Margin || at + size.x > screenWidth - Margin || !TailFits(at, size.x, headX)) break;
            }
        }
        return best;
    }

    // Whether a box at x of the width still has its tail's whole width over the head, inside its padding.
    private static bool TailFits(float x, float width, float headX) =>
        headX - (TailWidth / 2f) >= x + PadX && headX + (TailWidth / 2f) <= x + width - PadX;

    // Moves a box from y in the direction (-1 up, 1 down) until it clears every placed box, or null if it leaves the screen.
    private static float? Stacked(List<BubblePlacement> placed, float x, float y, Vector2 size, int direction, float screenHeight)
    {
        for (var moves = 0; moves <= placed.Count; moves++)
        {
            var hit = placed.FirstOrDefault(p => Overlaps(p.Box, x, y, size));
            if (hit is null) return y;
            y = direction < 0 ? hit.Box.yMin - StackGap - size.y : hit.Box.yMax + StackGap;
            if (y < Margin || y + size.y > screenHeight - Margin) return null;
        }
        return null;
    }

    private static bool Overlaps(Rect box, float x, float y, Vector2 size) =>
        x < box.xMax + StackGap && x + size.x > box.xMin - StackGap && y < box.yMax + StackGap && y + size.y > box.yMin - StackGap;

    // A thought's tail: two dots stepping down from the box toward the thinker where the speech tail would be (the tail
    // rect overlaps the box by a unit), the near one just under the box and the smaller far one under it, both clear
    // of the head by the rest of Lift.
    public static (Rect Near, Rect Far) ThoughtDots(Rect tail)
    {
        var centre = tail.x + (tail.width / 2f);
        var near = new Rect(centre - (NearDot / 2f), tail.y + 2f, NearDot, NearDot);
        var far = new Rect(centre - (FarDot / 2f), near.yMax + 1f, FarDot, FarDot);
        return (near, far);
    }

    // The lower bound wins on a screen too small for the box: the box keeps its top-left corner on screen.
    private static float Clamp(float value, float min, float max) => Math.Max(min, Math.Min(value, max));
}

// The game's text measuring for one font: a text's width on one line, its height wrapped to a width, and one line's height.
internal sealed record BubbleMeasure(Func<string, float> LineWidth, Func<string, float, float> Height, float LineHeight);

// Where a bubble's box goes and its tail toward the speaker, null when the box had to move off the head.
internal sealed record BubblePlacement(Rect Box, Rect? Tail);
