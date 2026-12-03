using System;
using System.Collections.Generic;

namespace RedoxExtensions.AgentCli;

/// <summary>
/// Paints over the text in the game's popup dialogs (dark navy boxes, e.g. the focus test) with the box's own
/// background color, so a screenshot shows the box but not what it says.  The border, the corner pieces and the red
/// buttons with their labels are kept.  Chat windows are see-through, so they don't match and aren't changed.
/// <list type="bullet">
/// <item>A dialog is an 8-connected area of background pixels at least 10% x 6% of the window height that covers 75%
/// of its bounding box.</item>
/// <item>Inside it, blobs of other pixels that don't touch the box's edge, are at most 3% of the window height tall
/// and are under 25% red are text.  They're painted along with the background pixels right next to them (the
/// anti-aliased edge of the letters).</item>
/// </list>
/// Same rules as rectl-tools/dialogblank.py.
/// </summary>
internal static class DialogBlanker
{
    private const double MinDialogWidth = 0.10;
    private const double MinDialogHeight = 0.06;
    private const double MinBackgroundFill = 0.75;
    private const double MaxTextHeight = 0.03;
    private const double MaxRedFraction = 0.25;

    internal readonly record struct Box(int Left, int Top, int Width, int Height, int BlankedPixels);

    private readonly record struct Bounds(int Left, int Top, int Right, int Bottom);

    internal static bool IsBackground(byte r, byte g, byte b) => r <= 22 && g <= 26 && b >= 14 && b <= 40 && b - r >= 6;

    /// <summary>
    /// Blanks the text in every dialog in <paramref name="bgra"/> (top-down BGRA rows), in place.  Sizes are fractions
    /// of <paramref name="referenceHeight"/>, the full window's height, so a cropped image is judged like the whole
    /// window.  Returns a box per dialog (interior bounds and how many pixels were painted), in reading order.
    /// </summary>
    public static List<Box> Blank(byte[] bgra, int width, int height, int referenceHeight)
    {
        var count = width * height;
        var background = new bool[count];
        for (var i = 0; i < count; i++)
            background[i] = IsBackground(bgra[i * 4 + 2], bgra[i * 4 + 1], bgra[i * 4]);

        var minWidth = MinDialogWidth * referenceHeight;
        var minHeight = MinDialogHeight * referenceHeight;
        var visited = new bool[count];
        var dialogs = new List<(Bounds Bounds, List<int> Pixels)>();
        var all = new Bounds(0, 0, width - 1, height - 1);
        for (var start = 0; start < count; start++)
        {
            if (!background[start] || visited[start])
                continue;
            var (pixels, bounds) = Flood(start, background, true, visited, width, all);
            var boxWidth = bounds.Right - bounds.Left + 1;
            var boxHeight = bounds.Bottom - bounds.Top + 1;
            if (boxWidth < minWidth || boxHeight < minHeight || pixels.Count < MinBackgroundFill * boxWidth * boxHeight)
                continue;
            dialogs.Add((bounds, pixels));
        }

        // Work out what to paint in every box before painting anything, so painting can't change what is found.
        var plans = new List<(Bounds Bounds, byte[] Fill, List<int> Text)>();
        foreach (var (bounds, pixels) in dialogs)
            plans.Add((bounds, FillColor(bgra, pixels), TextPixels(bgra, background, width, bounds, MaxTextHeight * referenceHeight)));

        var boxes = new List<Box>();
        foreach (var (bounds, fill, text) in plans)
        {
            var painted = Paint(bgra, background, width, text, fill, bounds);
            boxes.Add(new Box(bounds.Left, bounds.Top, bounds.Right - bounds.Left + 1, bounds.Bottom - bounds.Top + 1, painted));
        }
        return boxes;
    }

    private static byte[] FillColor(byte[] bgra, List<int> pixels)
    {
        long b = 0, g = 0, r = 0;
        foreach (var i in pixels)
        {
            b += bgra[i * 4];
            g += bgra[i * 4 + 1];
            r += bgra[i * 4 + 2];
        }
        return new[] { (byte)(b / pixels.Count), (byte)(g / pixels.Count), (byte)(r / pixels.Count) };
    }

    private static List<int> TextPixels(byte[] bgra, bool[] background, int width, Bounds box, double maxTextHeight)
    {
        var visited = new bool[background.Length];
        var text = new List<int>();
        for (var y = box.Top; y <= box.Bottom; y++)
        {
            for (var start = y * width + box.Left; start <= y * width + box.Right; start++)
            {
                if (background[start] || visited[start])
                    continue;
                var (blob, b) = Flood(start, background, false, visited, width, box);
                if (b.Left == box.Left || b.Top == box.Top || b.Right == box.Right || b.Bottom == box.Bottom)
                    continue;
                if (b.Bottom - b.Top + 1 > maxTextHeight)
                    continue;

                var red = 0;
                foreach (var i in blob)
                {
                    int r = bgra[i * 4 + 2], g = bgra[i * 4 + 1];
                    if (r > 60 && r > 2 * g)
                        red++;
                }
                if (red > MaxRedFraction * blob.Count)
                    continue;

                text.AddRange(blob);
            }
        }
        return text;
    }

    private static int Paint(byte[] bgra, bool[] background, int width, List<int> text, byte[] fill, Bounds box)
    {
        var painted = new HashSet<int>();
        foreach (var i in text)
        {
            int px = i % width, py = i / width;
            for (var dy = -1; dy <= 1; dy++)
            {
                var ny = py + dy;
                if (ny < box.Top || ny > box.Bottom)
                    continue;
                for (var dx = -1; dx <= 1; dx++)
                {
                    var nx = px + dx;
                    if (nx < box.Left || nx > box.Right)
                        continue;
                    var n = ny * width + nx;
                    if (painted.Contains(n) || (!background[n] && (dx != 0 || dy != 0)))
                        continue;
                    painted.Add(n);
                    bgra[n * 4] = fill[0];
                    bgra[n * 4 + 1] = fill[1];
                    bgra[n * 4 + 2] = fill[2];
                }
            }
        }
        return painted.Count;
    }

    /// <summary>8-connected flood fill over pixels where <c>background[i] == want</c>, within <paramref name="limit"/>.  Marks visited.</summary>
    private static (List<int> Pixels, Bounds Bounds) Flood(int start, bool[] background, bool want, bool[] visited, int width, Bounds limit)
    {
        var pixels = new List<int>();
        int minX = start % width, maxX = minX, minY = start / width, maxY = minY;
        visited[start] = true;
        var stack = new Stack<int>();
        stack.Push(start);
        while (stack.Count > 0)
        {
            var i = stack.Pop();
            pixels.Add(i);
            int x = i % width, y = i / width;
            minX = Math.Min(minX, x);
            maxX = Math.Max(maxX, x);
            minY = Math.Min(minY, y);
            maxY = Math.Max(maxY, y);
            for (var ny = y - 1; ny <= y + 1; ny++)
            {
                if (ny < limit.Top || ny > limit.Bottom)
                    continue;
                for (var nx = x - 1; nx <= x + 1; nx++)
                {
                    if (nx < limit.Left || nx > limit.Right)
                        continue;
                    var n = ny * width + nx;
                    if (!visited[n] && background[n] == want)
                    {
                        visited[n] = true;
                        stack.Push(n);
                    }
                }
            }
        }
        return (pixels, new Bounds(minX, minY, maxX, maxY));
    }
}
