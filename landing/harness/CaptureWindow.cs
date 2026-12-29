using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Beutl.Controls;
using Beutl.Controls.Curves;
using Beutl.Editor.Components.ColorScopesTab.Views.Scopes;
using Beutl.Editor.Components.Helpers;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using FluentAvalonia.UI.Controls;

namespace Beutl.LandingAssets;

internal sealed class CaptureWindow : IDisposable
{
    // Pictures in the window, such as the preview, have this many pixels per unit.
    private const double PixelDensity = 2;

    public CaptureWindow(Control content, int width, int height, double density = PixelDensity)
    {
        Window = new Window { Width = width, Height = height, WindowDecorations = WindowDecorations.None, Content = content };
        LandingApp.Instance.SetHostServices(Window);
        Window.SetRenderScaling(density);
        Window.Show();
        Settle();
        StopAnimations();
    }

    public Window Window { get; }

    public IEnumerable<T> All<T>() where T : Control => Window.GetVisualDescendants().OfType<T>().Where(control => control.IsEffectivelyVisible);

    public Rect BoundsOf(Control control) => new(
        control.TranslatePoint(default, Window) ?? throw new InvalidOperationException("The control is not in the window."),
        control.Bounds.Size);

    public static void Settle()
    {
        HeadlessTestHelpers.Settle(3);
        HeadlessTestHelpers.Render(3);
    }

    /// <summary>
    /// Previews, thumbnails, waveforms and scopes are drawn on other threads. Waits until all of them are there and
    /// the window stops changing.
    /// </summary>
    public async Task WaitUntilStableAsync()
    {
        byte[]? previous = null;
        int unchanged = 0;
        for (var time = Stopwatch.StartNew(); time.Elapsed < TimeSpan.FromMinutes(5); await Task.Delay(100))
        {
            StopAnimations();
            Settle();
            byte[] pixels = HeadlessTestHelpers.CaptureFramePixels(Window).Pixels;
            unchanged = previous != null && pixels.AsSpan().SequenceEqual(previous) && !IsDrawing() ? unchanged + 1 : 0;
            if (unchanged == 8) return;
            previous = pixels;
        }
        throw new TimeoutException("The window did not stop changing.");
    }

    /// <summary>Waits only until nothing is drawn on other threads.</summary>
    public async Task WaitUntilDrawnAsync()
    {
        var time = Stopwatch.StartNew();
        for (int idle = 0; idle < 3; idle = IsDrawing() ? 0 : idle + 1)
        {
            if (time.Elapsed > TimeSpan.FromSeconds(30))
                throw new TimeoutException("A frame was not drawn.");
            Settle();
            await Task.Delay(40);
        }
        Settle();
    }

    /// <summary>Writes the window as shapes (.svg and .runs.json), as a picture to compare them with (.png), and where every control is (.layout.json).</summary>
    public async Task SaveAsync(string output)
    {
        // Motion in the app follows the clock, for a quarter of a second at most.
        StopAnimations();
        Settle();
        await Task.Delay(TimeSpan.FromSeconds(1));
        StopAnimations();
        Settle();
        CheckThumbnails();
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        SvgExport.Reset();
        SvgExport.Save((Control)Window.Content!, output + ".svg");
        SvgExport.SaveRuns(output + ".runs.json");
        SaveLayout(output + ".layout.json");
        using WriteableBitmap frame = Window.CaptureRenderedFrame() ?? throw new InvalidOperationException("The window did not render.");
        frame.Save(output + ".png");
    }

    public void Dispose()
    {
        Window.Close();
        Window.Content = null;
        Dispatcher.UIThread.RunJobs();
    }

    private void SaveLayout(string file)
    {
        using var stream = File.Create(file);
        System.Text.Json.JsonSerializer.Serialize(stream, All<Control>()
            .Where(control => control.Bounds is { Width: > 0, Height: > 0 })
            .Select(control => new
            {
                type = control.GetType().Name,
                name = control.Name,
                box = Box(BoundsOf(control)),
                text = (control as TextBlock)?.Text,
                classes = control.Classes.Count > 0 ? control.Classes.ToArray() : null,
                parents = control.GetVisualAncestors().OfType<Control>().Take(12).Select(parent => parent.Name ?? parent.GetType().Name),
            }));

        static double[] Box(Rect box) => [Math.Round(box.X, 2), Math.Round(box.Y, 2), Math.Round(box.Width, 2), Math.Round(box.Height, 2)];
    }

    // A thumbnail stays empty when its frame could not be decoded, which happens on a busy machine.
    private void CheckThumbnails()
    {
        foreach (ThumbnailStripControl strip in All<ThumbnailStripControl>())
        {
            var (start, end) = ((int, int))Internals.Method(strip.GetType(), "ComputeVisibleRangeCore").Invoke(strip, null)!;
            for (int index = start; index <= end; index++)
            {
                object?[] arguments = [index, null];
                Internals.Method(strip.GetType(), "TryGetThumbnail").Invoke(strip, arguments);
                if (arguments[1] is null)
                    throw new InvalidOperationException("A thumbnail on the timeline is empty.");
            }
        }
    }

    private void StopAnimations()
    {
        // Some controls animate on their own, and others appear while the window is open.
        foreach (Control control in Window.GetVisualDescendants().OfType<Control>())
        {
            control.Transitions = null;
            if (control is OptionsDisplayItem item)
                item.ContentTransition = null;
        }
    }

    private bool IsDrawing() => All<Control>().Any(control => control switch
    {
        PlayerView { DataContext: PlayerViewModel player } => Internals.Field<bool>(player, "_previewRenderScheduled"),
        ScopeControlBase scope => Internals.Field<SemaphoreSlim>(scope, "_renderLock").CurrentCount == 0,
        CurveEditor { VisualizationRenderer: { } histogram } => Internals.Field<bool>(histogram, "_isCounting"),
        // Only the ones on screen load their picture.
        AnimatedThumbnail thumbnail => thumbnail.Source is { Still: null } && Internals.Property<bool>(thumbnail, "IsOnScreen"),
        // The pictures and the waveform of an element on the timeline come in parts.
        TimelineMediaControl media => Internals.Method(media.GetType(), "ComputeVisibleRangeCore").Invoke(media, null) is (int start, int end)
            && start <= end && ((List<int>)Internals.Method(media.GetType(), "GetMissingIndices").Invoke(media, [start, end])!).Count > 0,
        _ => false,
    });
}
