using SkiaSharp;

namespace Beutl.HeadlessUITests.Demos;

// Fixed text over the finished frame. It stays put while the camera moves underneath it.
internal sealed class DemoAgentOverlay : IDisposable
{
    // The frame that a web player shows before it starts.
    public const string Poster = "s6-options";
    private const int FadeFrames = 7;
    private readonly IReadOnlyList<DemoPointerFrame> _frames;
    private readonly int _width;
    private readonly int _height;
    private readonly SKTypeface _display;
    private readonly SKTypeface _mono = SKTypeface.FromFamilyName("Menlo") ?? SKTypeface.Default;
    private readonly SKTypeface _symbols = SKFontManager.Default.MatchCharacter('⌘') ?? SKTypeface.Default;

    public DemoAgentOverlay(IReadOnlyList<DemoPointerFrame> frames, int width, int height)
    {
        _frames = frames;
        _width = width;
        _height = height;
        string? assets = Environment.GetEnvironmentVariable("BEUTL_DEMO_ASSETS");
        _display = (assets == null ? null : SKTypeface.FromFile(Path.Combine(assets, "fonts/Inter_28pt-Black.ttf"))) ?? SKTypeface.Default;
    }

    public void Draw(SKCanvas canvas, int frame, bool badgeOnly = false)
    {
        if (_frames[frame].Badge is { } badge) DrawBadge(canvas, badge, Alpha(frame, f => f.Badge == badge));
        if (badgeOnly || _frames[frame].Overlay is not { } overlay) return;
        byte alpha = Alpha(frame, f => f.Overlay == overlay);
        string[] parts = overlay.Split('|', 2);
        switch (parts[0])
        {
            case "caption": DrawCaption(canvas, parts[1], alpha); break;
            case "keys": DrawKeys(canvas, parts[1], alpha); break;
            default: throw new InvalidDataException($"Unknown overlay: {overlay}");
        }
    }

    // Fades in and out over the frames that show the same thing.
    private byte Alpha(int frame, Func<DemoPointerFrame, bool> shows)
    {
        int first = frame, last = frame;
        while (first > 0 && frame - first < FadeFrames && shows(_frames[first - 1])) first--;
        while (last < _frames.Count - 1 && last - frame < FadeFrames && shows(_frames[last + 1])) last++;
        float opacity = Math.Clamp(Math.Min(frame - first + 1, last - frame + 1) / (float)FadeFrames, 0, 1);
        return (byte)(opacity * opacity * (3 - 2 * opacity) * 255);
    }

    private void DrawBadge(SKCanvas canvas, string text, byte alpha)
    {
        using var font = new SKFont(_mono, 20);
        float width = font.MeasureText(text);
        var box = SKRect.Create(_width - width - 60, 24, width + 36, 42);
        using var fill = new SKPaint { Color = new SKColor(16, 18, 22, (byte)(alpha * 0.82)), IsAntialias = true };
        canvas.DrawRoundRect(box, 21, 21, fill);
        using var ink = new SKPaint { Color = new SKColor(243, 239, 230, alpha), IsAntialias = true };
        canvas.DrawText(text, box.Left + 18, box.MidY + 7, SKTextAlign.Left, font, ink);
    }

    private void DrawCaption(SKCanvas canvas, string text, byte alpha)
    {
        // Small enough for the strip that the camera leaves under the window at its lowest.
        using var font = new SKFont(_display, 38);
        float width = font.MeasureText(text);
        var box = SKRect.Create((_width - width) / 2 - 24, _height - 60, width + 48, 54);
        using var fill = new SKPaint { Color = new SKColor(16, 18, 22, (byte)(alpha * 0.9)), IsAntialias = true };
        canvas.DrawRoundRect(box, 14, 14, fill);
        using var ink = new SKPaint { Color = new SKColor(243, 239, 230, alpha), IsAntialias = true };
        canvas.DrawText(text, _width / 2f, box.MidY + 13, SKTextAlign.Center, font, ink);
    }

    private void DrawKeys(SKCanvas canvas, string keys, byte alpha)
    {
        string[] caps = keys.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        using var font = new SKFont(_symbols, 58);
        using var fill = new SKPaint { Color = new SKColor(243, 239, 230, alpha), IsAntialias = true };
        using var shade = new SKPaint { Color = new SKColor(0, 0, 0, (byte)(alpha * 0.45)), IsAntialias = true };
        using var ink = new SKPaint { Color = new SKColor(24, 26, 29, alpha), IsAntialias = true };
        const float size = 104, gap = 16;
        float x = _width - 100 - caps.Length * size - (caps.Length - 1) * gap;
        float y = _height - 112 - size;
        foreach (string cap in caps)
        {
            var box = SKRect.Create(x, y, size, size);
            var below = box;
            below.Offset(0, 7);
            canvas.DrawRoundRect(below, 20, 20, shade);
            canvas.DrawRoundRect(box, 20, 20, fill);
            canvas.DrawText(cap, box.MidX, box.MidY + 21, SKTextAlign.Center, font, ink);
            x += size + gap;
        }
    }

    public void Dispose()
    {
        _display.Dispose();
        _mono.Dispose();
        _symbols.Dispose();
    }
}
