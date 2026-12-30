using System.Globalization;
using System.Reflection;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Skia;
using Avalonia.Skia.Helpers;
using SkiaSharp;

namespace Beutl.LandingAssets;

// Draws a control of the running editor as SVG: the same drawing calls as on screen, kept as shapes. Skia's SVG canvas
// names a font but not its variation. So each run of glyphs becomes a box whose color is 0x0B0000 + its number, and the file
// with the runs has the outlines of its glyphs, which scripts/landing_tools puts in the place of the box. A picture that the
// page has as a file of its own becomes a box as well, of the color 0x0A0000 + its number.
internal static class SvgExport
{
    private static readonly List<object> s_runs = [];
    private static readonly Dictionary<string, string> s_glyphs = [];
    private static readonly Dictionary<IntPtr, int> s_faces = [];
    private static readonly Dictionary<int, string> s_fonts = [];
    private static readonly List<object> s_places = [];
    // The arrow of the pointer, which the system draws, not the app.
    private static readonly SKPath s_pointer = SKPath.ParseSvgPathData("M0 0V20.6L4.8 16.1 7.9 23.5 11.2 22 8.1 14.8 14.8 14.5Z");

    /// <summary>The names of the files that the page has for pictures of the app.</summary>
    public static Dictionary<object, string> Files { get; } = new(ReferenceEqualityComparer.Instance);

    public static void Save(Control control, string output, bool pictures = true, Point? pointer = null)
    {
        var size = control.Bounds.Size;
        using var recorder = new SKPictureRecorder();
        SKCanvas canvas = recorder.BeginRecording(SKRect.Create((float)size.Width, (float)size.Height));
        var impl = (IDrawingContextImpl)Internals.Method(typeof(DrawingContextHelper), "WrapSkiaCanvas").Invoke(null, [canvas, new Vector(96, 96)])!;
        IDrawingContextImpl proxy = DispatchProxy.Create<IDrawingContextImpl, Recorder>();
        ((Recorder)(object)proxy).Init(impl, canvas, pictures);
        Assembly avalonia = typeof(DrawingContext).Assembly;
        var context = (DrawingContext)Activator.CreateInstance(avalonia.GetType("Avalonia.Media.PlatformDrawingContext")!,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, [proxy, false], null)!;
        avalonia.GetType("Avalonia.Rendering.ImmediateRenderer")!
            .GetMethod("Render", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic, [typeof(DrawingContext), typeof(Visual), typeof(Rect)])!
            .Invoke(null, [context, control, new Rect(size)]);
        context.Dispose();
        if (pointer is { } at)
        {
            using var paint = new SKPaint { Color = SKColors.Black };
            using var edge = new SKPaint { Color = SKColors.White, IsStroke = true, StrokeWidth = 1.5f, StrokeJoin = SKStrokeJoin.Round };
            canvas.Translate((float)at.X, (float)at.Y);
            canvas.DrawPath(s_pointer, edge);
            canvas.DrawPath(s_pointer, paint);
        }
        using SKPicture picture = recorder.EndRecording();
        using var file = File.Create(output);
        using (SKCanvas svg = SKSvgCanvas.Create(SKRect.Create((float)size.Width, (float)size.Height), file))
            svg.DrawPicture(picture);
    }

    public static void Reset()
    {
        s_runs.Clear();
        s_glyphs.Clear();
        s_faces.Clear();
        s_fonts.Clear();
        s_places.Clear();
    }

    public static void SaveRuns(string output)
        => File.WriteAllText(output, JsonSerializer.Serialize(new { runs = s_runs, glyphs = s_glyphs, fonts = s_fonts, pictures = s_places }));

    // The reference assembly hides the members of Avalonia's platform interfaces.
    private static T Get<T>(object target, string name) => (T)target.GetType().GetProperty(name)!.GetValue(target)!;

    public class Recorder : DispatchProxy
    {
        private IDrawingContextImpl _impl = null!;
        private SKCanvas _canvas = null!;
        private bool _pictures;

        internal void Init(IDrawingContextImpl impl, SKCanvas canvas, bool pictures) => (_impl, _canvas, _pictures) = (impl, canvas, pictures);

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (method!.Name == "DrawGlyphRun" && args is [ISolidColorBrush brush, IGlyphRunImpl run])
            {
                Mark(brush, run);
                return null;
            }

            if (method.Name == "DrawBitmap" && Files.TryGetValue(args![0]!, out string? file))
            {
                s_places.Add(new { file, alpha = (double)args[1]! * Opacity });
                _canvas.DrawRect(((Rect)args[3]!).ToSKRect(), new SKPaint { Color = new SKColor((byte)10, (byte)(s_places.Count >> 8), (byte)s_places.Count) });
                return null;
            }

            // While the editor plays, only what it draws around its pictures is needed.
            if (!_pictures && method.Name == "DrawBitmap")
                return null;

            try
            {
                return method.Invoke(_impl, args);
            }
            catch (TargetInvocationException exception)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(exception.InnerException!).Throw();
                throw;
            }
        }

        private double Opacity => Convert.ToDouble(Internals.Field<object>(_impl, "_currentOpacity"), CultureInfo.InvariantCulture);

        private void Mark(ISolidColorBrush brush, IGlyphRunImpl run)
        {
            var indices = Internals.Field<ushort[]>(run, "_glyphIndices");
            var positions = Internals.Field<SKPoint[]>(run, "_glyphPositions");
            if (indices.Length == 0)
                return;

            using var font = (SKFont)Internals.Method(run.GetType(), "CreateFont").Invoke(run, [default(TextOptions)])!;
            if (!s_faces.TryGetValue(font.Typeface.Handle, out int face))
                s_faces.Add(font.Typeface.Handle, face = s_faces.Count);
            font.Size = 1000;
            font.Hinting = SKFontHinting.None;
            font.Subpixel = true;
            foreach (ushort index in indices)
            {
                string key = $"{face}_{index}";
                if (s_glyphs.ContainsKey(key))
                    continue;
                using SKPath? path = font.GetGlyphPath(index);
                string data = path?.ToSvgPathData() ?? "";
                // Skia gives no outline of a color font such as the icons; the script reads it from the font itself.
                if (data.Length == 0 && Get<Rect>(run, "Bounds").Width > 0 && !s_fonts.ContainsKey(face))
                {
                    using SKStreamAsset stream = font.Typeface.OpenStream()!;
                    byte[] bytes = new byte[stream.Length];
                    stream.Read(bytes, bytes.Length);
                    s_fonts.Add(face, Convert.ToBase64String(bytes));
                }
                s_glyphs.Add(key, data);
            }

            Color color = brush.Color;
            s_runs.Add(new
            {
                face,
                size = Get<double>(run, "FontRenderingEmSize"),
                color = $"#{color.R:x2}{color.G:x2}{color.B:x2}",
                alpha = color.A / 255.0 * brush.Opacity * Opacity,
                x = Get<Point>(run, "BaselineOrigin").X,
                y = Get<Point>(run, "BaselineOrigin").Y,
                glyphs = indices,
                box = new[] { Get<Rect>(run, "Bounds").Width, Get<Rect>(run, "Bounds").Height },
                at = positions.SelectMany(p => new[] { p.X, p.Y }).ToArray(),
            });
            int number = s_runs.Count;
            Rect bounds = Get<Rect>(run, "Bounds");
            using var paint = new SKPaint { Color = new SKColor((byte)(11 + (number >> 16)), (byte)(number >> 8), (byte)number) };
            _canvas.DrawRect(SKRect.Create((float)bounds.X, (float)bounds.Y, (float)Math.Max(bounds.Width, .1), (float)Math.Max(bounds.Height, .1)), paint);
        }
    }
}
