using System.Globalization;
using AICore.Conversations;
using UnityEngine;
using Verse;

namespace AIConversations;

// When each line of a conversation shows (CONVERSATION.md 8.1): in order, each for clamp(2.0 + 0.055 per character,
// 2.5, 10) seconds with a 0.3 s gap between lines and a 0.2 s fade in and out, measured on a clock the overlay stops
// while the game is paused. A line's length is its reading length (Length): a character of a script written without
// spaces (Han, kana, Hangul) carries more than a Latin one and counts SituationText.UnspacedWeight. The ceiling holds
// a 140-character line, four or five wrapped lines in a bubble, up for 9.7 s. Pure, so the timing is tested without
// the game.
internal static class BubbleTimeline
{
    public const double Gap = 0.3;
    public const double Fade = 0.2;
    public const double Shortest = 2.5;
    public const double Longest = 10.0;

    public static int Length(string text) => SituationText.Measure(text);

    public static double Duration(int characters) => Math.Clamp(2.0 + (0.055 * characters), Shortest, Longest);

    public static double Total(IReadOnlyList<int> lengths)
    {
        ArgumentNullException.ThrowIfNull(lengths);
        return lengths.Sum(Duration) + (Gap * Math.Max(0, lengths.Count - 1));
    }

    // The line showing at elapsed seconds and its opacity, or null in a gap and after the last line.
    public static (int Line, float Alpha)? At(IReadOnlyList<int> lengths, double elapsed)
    {
        ArgumentNullException.ThrowIfNull(lengths);
        if (elapsed < 0) return null;
        var start = 0.0;
        for (var i = 0; i < lengths.Count; i++)
        {
            var duration = Duration(lengths[i]);
            if (elapsed < start + duration)
            {
                var into = elapsed - start;
                var alpha = Math.Min(1.0, Math.Min(into / Fade, (duration - into) / Fade));
                return (i, (float)Math.Clamp(alpha, 0.0, 1.0));
            }
            start += duration + Gap;
            if (elapsed < start) return null;
        }
        return null;
    }

    // The waiting bubble's dots, one to three, cycling twice a second.
    public static int Dots(double seconds) => 1 + ((int)(Math.Max(0, seconds) * 2) % 3);
}

// One conversation playing over the map: the speakers in line order's index space, the lines' rendered text with
// whether each is an unspoken thought, what follows once the last line has played (a fight that waited for the words),
// and whether a remark may stop it (PendingConversation.Yields).
internal sealed class Playback(string key, IReadOnlyList<Pawn> speakers, IReadOnlyList<(int Speaker, string Text, bool Thought)> lines, int priority)
{
    public string Key { get; } = key;
    public IReadOnlyList<Pawn> Speakers { get; } = speakers;
    public IReadOnlyList<(int Speaker, string Text, bool Thought)> Lines { get; } = lines;
    public int Priority { get; } = priority;
    public double Clock { get; set; }
    public Action? Finished { get; init; }
    public bool Yields { get; init; }
    public IReadOnlyList<int> Lengths { get; } = [.. lines.Select(l => BubbleTimeline.Length(l.Text))];
    public bool Done => Clock >= BubbleTimeline.Total(Lengths);
}

// The text bubbles drawn over the map (CONVERSATION.md 8.1): a Harmony postfix on MapInterface's OnGUI draws them, so
// nothing is saved with the map and removing the mod leaves no trace. A bubble shows over a speaker on the current
// map, unfogged, in view and at the middle zoom or closer; at most four at once, the selected pawn's first. Each is
// sized to its whole text and placed clear of the others by BubbleLayout; the text is never cut. A pawn carried off (a
// downed fighter being rescued) speaks from over its carrier. A bubble pushed off its speaker's head (pawns sitting
// close, several talks at once) names the speaker before its text. A thought shows in italics in a paler, cooler, more
// see-through bubble with a soft edge, trailing two dots toward the thinker in place of the speech tail.
internal sealed class BubbleOverlay
{
    public const int MaxBubbles = 4;
    public const float HeadOffset = 0.75f;
    public const double WaitingSeconds = 15;

    private static readonly Color Fill = new(0.96f, 0.95f, 0.9f, 0.92f);
    private static readonly Color Edge = new(0.25f, 0.25f, 0.25f, 0.9f);
    private static readonly Color Ink = new(0f, 0f, 0f, 1f);
    private static readonly Color ThoughtFill = new(0.88f, 0.89f, 0.92f, 0.78f);
    private static readonly Color ThoughtEdge = new(0.5f, 0.52f, 0.58f, 0.55f);
    private static readonly Color ThoughtInk = new(0.22f, 0.23f, 0.27f, 1f);

    private readonly List<Playback> playing = [];
    private readonly Dictionary<string, Vector2> sized = new(StringComparer.Ordinal);
    private readonly List<(Thing Anchor, string Text, bool Thought, float Alpha, string? Name)> shown = [];
    private float sizedForWidth = float.NaN;
    private double lastAdvance = double.NaN;
    // what the last draw passes did, for the Budget readout
    private long passes;
    private long bubbles;
    private string lastSkip = "none yet";

    public int Count => playing.Count;

    // A conversation played again under its key replaces the one playing, which is cut short and finishes now.
    public void Play(Playback playback)
    {
        ArgumentNullException.ThrowIfNull(playback);
        var replaced = playing.Where(p => string.Equals(p.Key, playback.Key, StringComparison.Ordinal)).ToList();
        _ = playing.RemoveAll(replaced.Contains);
        playing.Add(playback);
        foreach (var cut in replaced) Finish(cut);
    }

    // Stops every playing conversation that yields and has one of these speakers (a remark takes the moment); what
    // follows each runs now. Returns their keys.
    public IReadOnlyList<string> Cut(IReadOnlyList<Pawn> speakers)
    {
        ArgumentNullException.ThrowIfNull(speakers);
        var cut = playing.Where(p => p.Yields && p.Speakers.Any(speakers.Contains)).ToList();
        if (cut.Count == 0) return [];
        _ = playing.RemoveAll(cut.Contains);
        foreach (var playback in cut) Finish(playback);
        return [.. cut.Select(p => p.Key)];
    }

    public void Clear()
    {
        playing.Clear();
        sized.Clear();
    }

    // Moves every playing clock on by the real time since the last call, unless the game is paused, and runs what
    // follows each conversation that has played out. Clear drops a playback without running it: the game it belonged
    // to is gone.
    public void Advance(double now, bool paused)
    {
        var delta = double.IsNaN(lastAdvance) ? 0 : Math.Max(0, now - lastAdvance);
        lastAdvance = now;
        if (paused) return;
        foreach (var playback in playing) playback.Clock += delta;
        var done = playing.Where(p => p.Done).ToList();
        _ = playing.RemoveAll(p => p.Done);
        foreach (var playback in done) Finish(playback);
        if (sized.Count > 256) sized.Clear();
    }

    private static void Finish(Playback playback)
    {
        try
        {
            playback.Finished?.Invoke();
        }
        catch (Exception ex)
        {
            AIConversationsMod.Log.Error($"What follows conversation {playback.Key} failed: {ex}");
        }
    }

    public void Draw(IEnumerable<(Pawn Pawn, double Seconds)> waiting)
    {
        passes++;
        if (Event.current.type != EventType.Repaint) return;
        if (Find.CurrentMap is not { } map) { lastSkip = "no map"; return; }
        if (Find.CameraDriver.CurrentZoom > CameraZoomRange.Middle) { lastSkip = "zoomed out"; return; }
        shown.Clear();
        foreach (var playback in playing.OrderByDescending(p => p.Speakers.Any(SituationReader.Selected)).ThenByDescending(p => p.Priority))
        {
            if (shown.Count == MaxBubbles) break;
            if (BubbleTimeline.At(playback.Lengths, playback.Clock) is not { } at) { lastSkip = $"no line at {playback.Clock:0.0} s"; continue; }
            var (speaker, text, thought) = playback.Lines[at.Line];
            if (speaker < 0 || speaker >= playback.Speakers.Count || Anchor(playback.Speakers[speaker], map) is not { } anchor) { lastSkip = "speaker not visible"; continue; }
            shown.Add((anchor, thought ? $"<i>{text}</i>" : text, thought, at.Alpha, playback.Speakers[speaker].LabelShort));
        }
        foreach (var (pawn, seconds) in waiting)
        {
            if (shown.Count == MaxBubbles) break;
            if (seconds > WaitingSeconds || Anchor(pawn, map) is not { } anchor) continue;
            shown.Add((anchor, new string('.', BubbleTimeline.Dots(seconds)) + " ", false, 1f, null));
        }
        if (shown.Count == 0) return;
        DrawShown();
    }

    // What the pawn's bubble rises over when it shows: the pawn, or whoever carries it, on the current map, unfogged and
    // in view; else null.
    private static Thing? Anchor(Pawn pawn, Map map) =>
        pawn.SpawnedParentOrMe is { } anchor && anchor.Map == map && !anchor.Position.Fogged(map) && Find.CameraDriver.CurrentViewRect.ExpandedBy(1).Contains(anchor.Position)
            ? anchor
            : null;

    private void DrawShown()
    {
        var font = Text.Font;
        var anchor = Text.Anchor;
        var wrap = Text.WordWrap;
        var color = GUI.color;
        try
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            Text.WordWrap = true;
            var screenWidth = (float)UI.screenWidth;
            if (screenWidth != sizedForWidth) { sized.Clear(); sizedForWidth = screenWidth; }
            var heads = shown.Select(s => GenMapUI.LabelDrawPosFor(s.Anchor, HeadOffset)).ToList();
            var placed = BubbleLayout.Place([.. shown.Select((s, i) => (heads[i], SizeOf(s.Text, screenWidth)))], screenWidth, UI.screenHeight);
            // a line pushed off its speaker's head, with no tail to point down, says who speaks it
            if (placed.Any(p => p.Tail is null))
            {
                for (var i = 0; i < shown.Count; i++)
                {
                    if (placed[i].Tail is null && shown[i].Name is { } name) shown[i] = shown[i] with { Text = $"<b>{name}:</b> {shown[i].Text}", Name = null };
                }
                placed = BubbleLayout.Place([.. shown.Select((s, i) => (heads[i], SizeOf(s.Text, screenWidth)))], screenWidth, UI.screenHeight);
            }
            for (var i = 0; i < shown.Count; i++)
            {
                DrawBubble(placed[i], shown[i].Text, shown[i].Thought, shown[i].Alpha);
                bubbles++;
            }
        }
        finally
        {
            Text.Font = font;
            Text.Anchor = anchor;
            Text.WordWrap = wrap;
            GUI.color = color;
        }
    }

    // measured once per text while the screen keeps its width; a thought is measured with its italic tags, as drawn
    private Vector2 SizeOf(string text, float screenWidth)
    {
        if (sized.TryGetValue(text, out var known)) return known;
        var measure = new BubbleMeasure(t => Text.CalcSize(t).x, Text.CalcHeight, Text.LineHeightOf(GameFont.Small));
        var size = BubbleLayout.Size(text, measure, screenWidth);
        sized[text] = size;
        return size;
    }

    private static void DrawBubble(BubblePlacement placement, string text, bool thought, float alpha)
    {
        var box = placement.Box;
        var fill = (thought ? ThoughtFill : Fill) with { a = (thought ? ThoughtFill : Fill).a * alpha };
        var edge = (thought ? ThoughtEdge : Edge) with { a = (thought ? ThoughtEdge : Edge).a * alpha };
        GUI.color = new Color(1f, 1f, 1f, alpha);
        Widgets.DrawBoxSolidWithOutline(box, fill, edge);
        if (placement.Tail is { } tail)
        {
            if (thought)
            {
                var (near, far) = BubbleLayout.ThoughtDots(tail);
                Widgets.DrawBoxSolidWithOutline(near, fill, edge);
                Widgets.DrawBoxSolidWithOutline(far, fill, edge);
            }
            else
            {
                Widgets.DrawBoxSolid(tail, fill);
            }
        }
        GUI.color = (thought ? ThoughtInk : Ink) with { a = alpha };
        Widgets.Label(box.ContractedBy(BubbleLayout.PadX, BubbleLayout.PadY), text);
    }

    public string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"{playing.Count} playing; {passes} draw passes, {bubbles} bubbles drawn, last skip: {lastSkip}");
}
