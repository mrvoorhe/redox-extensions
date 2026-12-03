using System.Diagnostics;
using System.Linq;

using NUnit.Framework;

using RedoxExtensions.AgentCli;

namespace RedoxExtensions.Tests.AgentBridge;

[TestFixture]
public class DialogBlankerTests
{
    private const int W = 400;
    private const int H = 300;

    private static readonly (byte R, byte G, byte B) Navy = (8, 13, 24);
    private static readonly (byte R, byte G, byte B) Cream = (235, 220, 170);
    private static readonly (byte R, byte G, byte B) Red = (150, 0, 0);
    private static readonly (byte R, byte G, byte B) Gray = (60, 60, 60);

    [Test]
    public void BlanksTextButKeepsTheButtonAndTheSceneAround()
    {
        var bgra = Fill(W, H, Gray);
        Rect(bgra, W, 100, 80, 200, 120, Navy);
        Rect(bgra, W, 120, 100, 3, 8, Cream);
        Rect(bgra, W, 130, 100, 6, 2, Cream);
        Rect(bgra, W, 180, 170, 40, 8, Red);
        Rect(bgra, W, 195, 172, 4, 4, Cream);
        Rect(bgra, W, 10, 10, 3, 8, Cream);

        var boxes = DialogBlanker.Blank(bgra, W, H, H);

        Assert.That(boxes.Select(b => (b.Left, b.Top, b.Width, b.Height)), Is.EqualTo(new[] { (100, 80, 200, 120) }));
        Assert.That(Pixel(bgra, W, 121, 104), Is.EqualTo(Navy), "the letter");
        Assert.That(Pixel(bgra, W, 132, 100), Is.EqualTo(Navy), "the other letter");
        Assert.That(Pixel(bgra, W, 182, 171), Is.EqualTo(Red), "the button");
        Assert.That(Pixel(bgra, W, 196, 173), Is.EqualTo(Cream), "the button's label");
        Assert.That(Pixel(bgra, W, 11, 12), Is.EqualTo(Cream), "text outside the dialog");
    }

    [Test]
    public void IgnoresSmallDarkAreas()
    {
        var bgra = Fill(W, H, Gray);
        Rect(bgra, W, 100, 80, 20, 10, Navy);
        Rect(bgra, W, 105, 83, 2, 4, Cream);

        Assert.That(DialogBlanker.Blank(bgra, W, H, H), Is.Empty);
        Assert.That(Pixel(bgra, W, 105, 84), Is.EqualTo(Cream));
    }

    [Test]
    public void FindsADialogWithAnOddPositionAndSize()
    {
        var bgra = Fill(W, H, Gray);
        Rect(bgra, W, 101, 83, 47, 23, Navy);
        Rect(bgra, W, 110, 90, 2, 5, Cream);

        var boxes = DialogBlanker.Blank(bgra, W, H, H);

        Assert.That(boxes.Select(b => (b.Left, b.Top, b.Width, b.Height)), Is.EqualTo(new[] { (101, 83, 47, 23) }));
        Assert.That(Pixel(bgra, W, 110, 92), Is.EqualTo(Navy));
    }

    [Test]
    public void SizesAreJudgedAgainstTheWholeWindowInACrop()
    {
        // A 60 px tall letter is text in a 2160 px window (under 3%) but not in a 300 px image on its own.
        var bgra = Fill(W, H, Gray);
        Rect(bgra, W, 20, 20, 360, 260, Navy);
        Rect(bgra, W, 100, 100, 10, 60, Cream);

        Assert.That(DialogBlanker.Blank((byte[])bgra.Clone(), W, H, H).Single().BlankedPixels, Is.Zero);
        Assert.That(DialogBlanker.Blank(bgra, W, H, 2160).Single().BlankedPixels, Is.GreaterThan(0));
        Assert.That(Pixel(bgra, W, 105, 130), Is.EqualTo(Navy));
    }

    [Test]
    public void FourKWindowIsFast()
    {
        int w = 3840, h = 2160;
        var bgra = Fill(w, h, Gray);
        Rect(bgra, w, 1500, 900, 800, 400, Navy);
        for (var x = 1550; x < 2200; x += 12)
            Rect(bgra, w, x, 950, 6, 20, Cream);

        var watch = Stopwatch.StartNew();
        var boxes = DialogBlanker.Blank(bgra, w, h, h);
        watch.Stop();

        Assert.That(boxes.Select(b => (b.Left, b.Top, b.Width, b.Height)), Is.EqualTo(new[] { (1500, 900, 800, 400) }));
        Assert.That(Pixel(bgra, w, 1552, 960), Is.EqualTo(Navy));
        Assert.That(watch.ElapsedMilliseconds, Is.LessThan(1000));
    }

    private static byte[] Fill(int width, int height, (byte R, byte G, byte B) color)
    {
        var bgra = new byte[width * height * 4];
        Rect(bgra, width, 0, 0, width, height, color);
        return bgra;
    }

    private static void Rect(byte[] bgra, int width, int left, int top, int w, int h, (byte R, byte G, byte B) color)
    {
        for (var y = top; y < top + h; y++)
        {
            for (var x = left; x < left + w; x++)
            {
                var o = (y * width + x) * 4;
                bgra[o] = color.B;
                bgra[o + 1] = color.G;
                bgra[o + 2] = color.R;
            }
        }
    }

    private static (byte R, byte G, byte B) Pixel(byte[] bgra, int width, int x, int y)
    {
        var o = (y * width + x) * 4;
        return (bgra[o + 2], bgra[o + 1], bgra[o]);
    }
}
