using SkiaSharp;

namespace Beutl.HeadlessUITests.Demos;

[TestFixture]
public sealed class DemoAgentOverlayTests
{
    [Test]
    public void The_replay_badge_stays_while_a_caption_comes_and_goes()
    {
        DemoPointerFrame plain = new(0.5, 0.5, false, Badge: "Replay");
        DemoPointerFrame[] frames = [.. Enumerable.Repeat(plain, 30), .. Enumerable.Repeat(plain with { Overlay = "caption|Text" }, 30),
            .. Enumerable.Repeat(plain, 30)];
        using var overlay = new DemoAgentOverlay(frames, 1920, 1080);
        SKRectI badge = new(1600, 0, 1920, 100), caption = new(600, 950, 1320, 1080);
        byte shown = Alpha(15, badge);
        Assert.That(shown, Is.GreaterThan(200));
        Assert.That(Alpha(15, caption), Is.Zero);
        foreach (int frame in new[] { 30, 33, 45, 59, 60 }) Assert.That(Alpha(frame, badge), Is.EqualTo(shown), $"Frame {frame}");
        Assert.That(Alpha(45, caption), Is.GreaterThan(200));
        Assert.That(Alpha(30, caption), Is.LessThan(Alpha(45, caption)), "A caption fades in.");
        Assert.That(Alpha(45, caption, badgeOnly: true), Is.Zero, "A poster has no caption.");
        Assert.That(Alpha(45, badge, badgeOnly: true), Is.EqualTo(shown));

        // The strongest paint that the overlay puts into a part of the frame.
        byte Alpha(int frame, SKRectI part, bool badgeOnly = false)
        {
            using var bitmap = new SKBitmap(new SKImageInfo(1920, 1080, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(SKColors.Transparent);
            overlay.Draw(canvas, frame, badgeOnly);
            byte strongest = 0;
            for (int y = part.Top; y < part.Bottom; y++)
            for (int x = part.Left; x < part.Right; x++)
                strongest = Math.Max(strongest, bitmap.GetPixel(x, y).Alpha);
            return strongest;
        }
    }
}
