using System.Collections;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Audio.Effects.Equalizer;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.EqualizerProperties.ViewModels;
using Beutl.Editor.Components.EqualizerProperties.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Services;
using Beutl.ProjectSystem;

namespace Beutl.LandingAssets;

// What happens on a screen while the page shows it: the app is used as a person would, and every step is kept as shapes.
// The first frame is the screen at rest, which is also the still.
internal sealed class Motion : IDisposable
{
    private const double FrameRate = 24;

    private readonly CaptureWindow _window;
    private readonly string _folder;
    // Which frame shows at which second. Between two of them the page goes through the frames evenly, also backwards.
    private readonly List<double[]> _beats = [[0, 0]];
    private int _last = -1;

    public Motion(CaptureWindow window, string output)
    {
        _window = window;
        _folder = output + "-motion";
        Directory.CreateDirectory(_folder);
        SvgExport.Reset();
        Add(0);
    }

    public void Dispose()
    {
        SvgExport.SaveRuns(Path.Combine(_folder, "runs.json"));
        File.WriteAllText(Path.Combine(_folder, "motion.json"), JsonSerializer.Serialize(new { frameRate = FrameRate, beats = _beats }));
    }

    private void Add(double seconds)
    {
        CaptureWindow.Settle();
        SvgExport.Save((Control)_window.Window.Content!, Path.Combine(_folder, $"{++_last:0000}.svg"), pictures: false);
        if (_last > 0) _beats.Add([_beats[^1][0] + seconds, _last]);
    }

    private void Hold(double seconds) => _beats.Add([_beats[^1][0] + seconds, _beats[^1][1]]);

    // All of it backwards, as undoing it does.
    private void Rewind(double seconds) => _beats.Add([_beats[^1][0] + seconds, 0]);

    // Presses, moves and releases the pointer. The way starts and ends slowly.
    private void Drag(Control control, Point from, Func<double, Point> way, double seconds)
    {
        Point origin = _window.BoundsOf(control).TopLeft + from;
        _window.Window.MouseMove(origin);
        _window.Window.MouseDown(origin, MouseButton.Left);
        int steps = (int)Math.Round(seconds * FrameRate);
        for (int step = 1; step <= steps; step++)
        {
            Point at = origin + way(Smooth(step / (double)steps));
            _window.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
            Add(1 / FrameRate);
            if (step == steps) _window.Window.MouseUp(at, MouseButton.Left);
        }
    }

    private static double Smooth(double value) => value * value * (3 - 2 * value);

    public async Task RecordAsync(string name, IEditorClock clock, Element element, Job job)
    {
        switch (name)
        {
            case "scroll":
                Scroll();
                break;
            case "grading":
                Grade();
                break;
            case "equalizer":
                Equalize();
                break;
            case "library":
                await PointAtEntriesAsync(job);
                break;
            case "easings":
                await ApplyEasingsAsync(clock, element, job);
                break;
            default:
                throw new ArgumentException($"Unknown motion: {name}");
        }
    }

    // Reads through the code of a shader.
    private void Scroll()
    {
        ScrollViewer viewer = _window.All<ScrollViewer>()
            .Where(viewer => viewer.FindAncestorOfType<ScriptEditor>() != null).MaxBy(viewer => viewer.Extent.Height)!;
        double line = _window.All<TextBox>().First(box => box.FindAncestorOfType<ScriptEditor>() != null).FontSize * 1.2;
        double from = 0;
        foreach (int lines in (int[])[9, 21, 36, 52])
        {
            Hold(1.1);
            double to = Math.Min(lines * line, viewer.Extent.Height - viewer.Viewport.Height);
            for (int step = 1; step <= 30; step++)
            {
                viewer.Offset = new Vector(0, from + (to - from) * Smooth(step / 30.0));
                Add(1 / FrameRate);
            }
            from = to;
        }
        Hold(1.1);
        Rewind(1.6);
    }

    private void Grade()
    {
        var temperature = Slider("TemperatureEditor");
        Drag(temperature.Slider, temperature.Thumb, way => new Point(26 * way, 0), 1);
        Hold(.35);
        // Across the disk, and then along its edge.
        Turn("ShadowsPicker", angle: 200, turn: -50, distance: .5);
        Turn("HighlightsPicker", angle: 60, turn: -46, distance: .42);
        var contrast = Slider("ContrastEditor");
        Drag(contrast.Slider, contrast.Thumb, way => new Point(-20 * way, 0), .8);
        Hold(.35);
        Turn("MidtonesPicker", angle: 300, turn: 60, distance: .36);
        Hold(.9);
        Rewind(1.8);

        (Control Slider, Point Thumb) Slider(string editor)
        {
            ValueSlider slider = _window.All<ValueSlider>().First(item => item.GetVisualAncestors().OfType<Control>().Any(parent => parent.Name == editor));
            double x = (double)Internals.Method(typeof(ValueSlider), "XOf").Invoke(slider, [slider.Value])!;
            return (slider, new Point(x, slider.Bounds.Height / 2));
        }

        void Turn(string picker, double angle, double turn, double distance)
        {
            ColorBalancePad pad = _window.All<ColorBalancePad>().First(item => item.GetVisualAncestors().OfType<Control>().Any(parent => parent.Name == picker));
            var center = new Point(pad.Bounds.Width / 2, pad.Bounds.Height / 2);
            double radius = Math.Min(center.X, center.Y) * distance;
            Drag(pad, center, way =>
            {
                double at = (angle + turn * way) * Math.PI / 180, far = radius * Math.Min(1, way * 1.6);
                return new Point(Math.Cos(at) * far, -Math.Sin(at) * far);
            }, 1.3);
            Hold(.3);
        }
    }

    private void Equalize()
    {
        EqualizerCurveEditor curve = _window.All<EqualizerCurveEditor>().Single();
        Move(band: 1, new Point(6, -46));
        Move(band: 4, new Point(-4, 44));
        Move(band: 7, new Point(8, -38));
        Hold(.8);
        Rewind(1.6);

        void Move(int band, Point distance)
        {
            var handle = (Point)Internals.Method(typeof(EqualizerCurveEditor), "GetHandleCenter", typeof(EqualizerBandItemViewModel)).Invoke(curve, [curve.BandViewModels![band]])!;
            Drag(curve, handle, way => distance * way, 1.1);
            Hold(.35);
        }
    }

    // The pointer over the first entry of the library, and the pictures that the entries play under it.
    private async Task PointAtEntriesAsync(Job job)
    {
        Control[] entries = [.. _window.All<Control>().Where(control => control.GetType().Name == "LibraryEntryControl")];
        // Entries of one size look the same under the pointer.
        Control[] examples = [.. entries.DistinctBy(entry => entry.Bounds.Size)];
        foreach (Control example in examples)
        {
            _window.Window.MouseMove(_window.BoundsOf(example).TopLeft + new Point(20, 20));
            await _window.WaitUntilDrawnAsync();
            Add(1);
        }
        File.WriteAllText(Path.Combine(_folder, "examples.json"), JsonSerializer.Serialize(examples.Select(example => Array.IndexOf(entries, example))));
        if (!job.Pictures) return;

        var layouts = new Dictionary<int, object>();
        for (int index = 0; index < entries.Length; index++)
        {
            if (entries[index].GetVisualDescendants().OfType<AnimatedThumbnail>().FirstOrDefault() is not { Source: { } source }) continue;
            // The timer of the headless window would take as long as the picture itself.
            using IDisposable request = source.RequestFrames();
            for (var time = System.Diagnostics.Stopwatch.StartNew(); source.Frames is null; await Task.Delay(30))
            {
                HeadlessTestHelpersSettle();
                if (time.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException($"Entry {index} of the library has no frames.");
            }
            AnimatedThumbnailFrames frames = source.Frames;
            ((Bitmap)frames.Sheet).Save(Path.Combine(_folder, $"entry-{index:000}.png"));
            layouts[index] = new { columns = frames.Columns, count = frames.Count, first = frames.FirstIndex, seconds = frames.FrameDuration.TotalSeconds };
        }
        File.WriteAllText(Path.Combine(_folder, "entries.json"), JsonSerializer.Serialize(layouts));

        static void HeadlessTestHelpersSettle() => Beutl.Testing.Headless.HeadlessTestHelpers.Settle(1);
    }

    // Every easing of the library on one segment, with the playhead at both of its ends.
    private async Task ApplyEasingsAsync(IEditorClock clock, Element element, Job job)
    {
        int skip = job.Skip;
        var animation = OpenedProject.Find<KeyFrameAnimation<float>>(element, animation => animation.KeyFrames.Count >= job.KeyFrames && skip-- <= 0);
        IKeyFrame from = animation.KeyFrames[^2], to = animation.KeyFrames[^1];
        foreach (Type type in EasingsOfLibrary())
        {
            ((KeyFrame)to).Easing.Value = (Easing)Activator.CreateInstance(type)!;
            foreach (IKeyFrame end in (IKeyFrame[])[from, to])
            {
                clock.Seek(animation.UseGlobalClock.Value ? end.KeyTime.Value : element.Start.Value + end.KeyTime.Value);
                await _window.WaitUntilDrawnAsync();
                Add(1);
            }
        }

        static IEnumerable<Type> EasingsOfLibrary()
        {
            Type names = typeof(ScriptEditor).Assembly.GetType("Beutl.Editor.Components.LibraryTab.ViewModels.LibraryEasingNames")
                ?? throw new InvalidOperationException("Beutl no longer has LibraryEasingNames.");
            foreach (Type basic in (Type[])names.GetField("Basic")!.GetValue(null)!) yield return basic;
            foreach ((Type start, Type end, Type both) in ((Type, Type, Type)[])names.GetField("Families")!.GetValue(null)!)
            {
                yield return start;
                yield return end;
                yield return both;
            }
        }
    }
}
