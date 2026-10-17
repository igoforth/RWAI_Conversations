using System.Globalization;
using UnityEngine;
using Verse;

namespace AIConversations;

// When each line of a conversation shows (CONVERSATION.md 8.1): in order, each for clamp(2.0 + 0.055 per character,
// 2.5, 8) seconds with a 0.3 s gap between lines and a 0.2 s fade in and out, measured on a clock the overlay stops
// while the game is paused. Pure, so the timing is tested without the game.
internal static class BubbleTimeline
{
    public const double Gap = 0.3;
    public const double Fade = 0.2;

    public static double Duration(int characters) => Math.Clamp(2.0 + (0.055 * characters), 2.5, 8.0);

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

// One conversation playing over the map: the speakers in line order's index space and the lines' rendered text.
internal sealed class Playback(string key, IReadOnlyList<Pawn> speakers, IReadOnlyList<(int Speaker, string Text)> lines, int priority)
{
    public string Key { get; } = key;
    public IReadOnlyList<Pawn> Speakers { get; } = speakers;
    public IReadOnlyList<(int Speaker, string Text)> Lines { get; } = lines;
    public int Priority { get; } = priority;
    public double Clock { get; set; }
    public IReadOnlyList<int> Lengths { get; } = [.. lines.Select(l => l.Text.Length)];
    public bool Done => Clock >= BubbleTimeline.Total(Lengths);
}

// The text bubbles drawn over the map (CONVERSATION.md 8.1): a Harmony postfix on MapInterface's OnGUI draws them, so
// nothing is saved with the map and removing the mod leaves no trace. A bubble shows over a speaker on the current
// map, unfogged, in view and at the middle zoom or closer; at most four at once, the selected pawn's first.
internal sealed class BubbleOverlay
{
    public const int MaxBubbles = 4;
    public const float MaxWidth = 260f;
    public const int MaxLines = 3;
    public const float Padding = 6f;
    public const float HeadOffset = 0.75f;
    public const double WaitingSeconds = 15;

    private static readonly Color Fill = new(0.96f, 0.95f, 0.9f, 0.92f);
    private static readonly Color Edge = new(0.25f, 0.25f, 0.25f, 0.9f);

    private readonly List<Playback> playing = [];
    private readonly Dictionary<string, (string Text, float Width, float Height)> fitted = new(StringComparer.Ordinal);
    private double lastAdvance = double.NaN;
    // what the last draw passes did, for the Budget readout
    private long passes;
    private long bubbles;
    private string lastSkip = "none yet";

    public int Count => playing.Count;

    public void Play(Playback playback)
    {
        ArgumentNullException.ThrowIfNull(playback);
        _ = playing.RemoveAll(p => string.Equals(p.Key, playback.Key, StringComparison.Ordinal));
        playing.Add(playback);
    }

    public void Clear()
    {
        playing.Clear();
        fitted.Clear();
    }

    // Moves every playing clock on by the real time since the last call, unless the game is paused.
    public void Advance(double now, bool paused)
    {
        var delta = double.IsNaN(lastAdvance) ? 0 : Math.Max(0, now - lastAdvance);
        lastAdvance = now;
        if (paused) return;
        foreach (var playback in playing) playback.Clock += delta;
        _ = playing.RemoveAll(p => p.Done);
        if (fitted.Count > 256) fitted.Clear();
    }

    public void Draw(IEnumerable<(Pawn Pawn, double Seconds)> waiting)
    {
        passes++;
        if (Event.current.type != EventType.Repaint) return;
        if (Find.CurrentMap is not { } map) { lastSkip = "no map"; return; }
        if (Find.CameraDriver.CurrentZoom > CameraZoomRange.Middle) { lastSkip = "zoomed out"; return; }
        var drawn = 0;
        foreach (var playback in playing.OrderByDescending(p => p.Speakers.Any(SituationReader.Selected)).ThenByDescending(p => p.Priority))
        {
            if (drawn == MaxBubbles) return;
            if (BubbleTimeline.At(playback.Lengths, playback.Clock) is not { } at) { lastSkip = $"no line at {playback.Clock:0.0} s"; continue; }
            var (speaker, text) = playback.Lines[at.Line];
            if (speaker < 0 || speaker >= playback.Speakers.Count || !Visible(playback.Speakers[speaker], map)) { lastSkip = "speaker not visible"; continue; }
            DrawBubble(playback.Speakers[speaker], text, at.Alpha);
            drawn++;
            bubbles++;
        }
        foreach (var (pawn, seconds) in waiting)
        {
            if (drawn == MaxBubbles) return;
            if (seconds > WaitingSeconds || !Visible(pawn, map)) continue;
            DrawBubble(pawn, new string('.', BubbleTimeline.Dots(seconds)) + " ", 1f);
            drawn++;
        }
    }

    private static bool Visible(Pawn pawn, Map map) =>
        pawn is { Spawned: true } && pawn.Map == map && !pawn.Position.Fogged(map) && Find.CameraDriver.CurrentViewRect.ExpandedBy(1).Contains(pawn.Position);

    private void DrawBubble(Pawn pawn, string text, float alpha)
    {
        var font = Text.Font;
        var anchor = Text.Anchor;
        var color = GUI.color;
        try
        {
            Text.Font = GameFont.Small;
            Text.Anchor = TextAnchor.UpperLeft;
            var (shown, width, height) = Fit(text);
            var head = GenMapUI.LabelDrawPosFor(pawn, HeadOffset);
            var box = new Rect(head.x - (width / 2f), head.y - height - 6f, width, height);
            GUI.color = new Color(1f, 1f, 1f, alpha);
            Widgets.DrawBoxSolidWithOutline(box, Fill with { a = Fill.a * alpha }, Edge with { a = Edge.a * alpha });
            // the tail, a small square under the box's middle toward the speaker
            Widgets.DrawBoxSolid(new Rect(head.x - 3f, box.yMax - 1f, 6f, 5f), Fill with { a = Fill.a * alpha });
            GUI.color = new Color(0f, 0f, 0f, alpha);
            Widgets.Label(box.ContractedBy(Padding, Padding / 2f), shown);
        }
        finally
        {
            Text.Font = font;
            Text.Anchor = anchor;
            GUI.color = color;
        }
    }

    // The text wrapped to at most MaxLines inside MaxWidth, cut at a word with an ellipsis when longer, and the box
    // around it; measured once per text.
    private (string Text, float Width, float Height) Fit(string text)
    {
        if (fitted.TryGetValue(text, out var known)) return known;
        var inner = MaxWidth - (2 * Padding);
        var lineHeight = Text.LineHeightOf(GameFont.Small);
        var shown = text;
        while (Text.CalcHeight(shown, inner) > (lineHeight * MaxLines) + 1f && shown.Contains(' ', StringComparison.Ordinal))
            shown = shown[..shown.LastIndexOf(' ')].TrimEnd(',', ';', ':') + "…";
        var single = Text.CalcSize(shown).x;
        var width = Math.Min(MaxWidth, single + (2 * Padding));
        var height = Math.Min(Text.CalcHeight(shown, width - (2 * Padding)), lineHeight * MaxLines) + Padding;
        var result = (shown, width, height);
        fitted[text] = result;
        return result;
    }

    public string Describe() =>
        string.Create(CultureInfo.InvariantCulture, $"{playing.Count} playing; {passes} draw passes, {bubbles} bubbles drawn, last skip: {lastSkip}");
}
