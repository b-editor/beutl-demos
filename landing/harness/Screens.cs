using System.Numerics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Animation;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.ColorGradingTab;
using Beutl.Editor.Components.ColorGradingTab.ViewModels;
using Beutl.Editor.Components.ColorScopesTab;
using Beutl.Editor.Components.ColorScopesTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.ViewModels;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.EqualizerProperties.Views;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.LibraryTab;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Beutl.Editor.Models;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Effects;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Dock.Model.Controls;
using Dock.Model.Core;

namespace Beutl.LandingAssets;

internal static class Screens
{
    public static async Task CaptureAsync(OpenedProject project, Job job)
    {
        EditViewModel editor = project.Editor;
        Element element = project.Selected ?? throw new InvalidOperationException("A screen needs a selected element.");
        Service<IEditorSelection>(editor).Select(element);
        var clock = Service<IEditorClock>(editor);
        clock.Seek(MediaTime.FromSeconds(job.At));
        CaptureWindow.Settle();
        await Task.Delay(1500);
        var timeline = Service<ITimelineOptionsProvider>(editor);
        timeline.Options.Value = timeline.Options.Value with { Scale = job.TimelineScale, Offset = Vector2.Zero };
        CaptureWindow.Settle();

        switch (job.Kind)
        {
            case "editor":
            {
                using CaptureWindow window = await OpenEditorAsync(editor, job);
                await window.SaveAsync(job.Output);
                break;
            }
            case "play":
            {
                using CaptureWindow window = await OpenEditorAsync(editor, job, density: 1);
                // The page has a video in this place.
                window.All<BitmapView>().Single().Opacity = 0;
                await PlayAsync(window, clock, job, project, next => Service<IEditorSelection>(editor).Select(next));
                break;
            }
            case "drag":
            {
                using CaptureWindow window = await OpenEditorAsync(editor, job);
                await DragAsync(window, element, job);
                break;
            }
            case "properties":
            {
                using var model = new ElementPropertyTabViewModel(editor);
                model.Element.Value = element;
                using var window = new CaptureWindow(new ElementPropertyTabView { DataContext = model }, job.Width, job.Height);
                await window.WaitUntilStableAsync();
                await ExpandAsync(window, job);
                if (job.Motion == "equalizer")
                {
                    // With a band selected, its values are under the curve.
                    window.All<EqualizerCurveEditor>().Single().SelectedBandIndex = 1;
                    await window.WaitUntilStableAsync();
                }
                await window.SaveAsync(job.Output);
                await RecordAsync(window, clock, element, job);
                if (job.To > 0 && job.FrameRate > 0)
                    await PlayAsync(window, clock, job with { Output = job.Output + "-play" }, project, next => model.Element.Value = next);
                break;
            }
            case "library":
                await CaptureTabAsync(editor, element, LibraryTabExtension.Instance, job, (_, window) => OpenLibraryTab(window, job));
                break;
            case "grading":
                await CaptureTabAsync(editor, element, ColorGradingTabExtension.Instance, job,
                    (tab, _) => ((ColorGradingTabViewModel)tab).Effect.Value = OpenedProject.Find<ColorGrading>(element));
                break;
            case "scope":
                await CaptureTabAsync(editor, element, ColorScopesTabExtension.Instance, job,
                    (tab, _) => ((ColorScopesTabViewModel)tab).SelectedScopeType.Value = Enum.Parse<ColorScopeType>(job.Scope!));
                break;
            case "graph":
                await CaptureGraphAsync(editor, element, job);
                break;
            case "nodes":
                await NodeGraphScreen.CaptureAsync(editor, element, clock, job);
                break;
            default:
                throw new ArgumentException($"Unknown kind: {job.Kind}");
        }
    }

    private static T Service<T>(EditViewModel editor) where T : class
        => (T)(editor.GetService(typeof(T)) ?? throw new InvalidOperationException($"The editor has no {typeof(T).Name}."));

    private static async Task<CaptureWindow> OpenEditorAsync(EditViewModel editor, Job job, double density = 2)
    {
        var window = new CaptureWindow(new EditView { DataContext = editor }, job.Width, job.Height, density);
        // The view first takes the layout that the project had the last time.
        if (job.Split is { } split)
            SplitRows(editor, split);
        OpenLibraryTab(window, job);
        await window.WaitUntilStableAsync();
        await ExpandAsync(window, job);
        return window;
    }

    private static void OpenLibraryTab(CaptureWindow window, Job job)
    {
        if (job.LibraryTab is not { } tab) return;
        LibraryTabView view = window.All<LibraryTabView>().First();
        view.FindControl<Carousel>("carousel")!.PageTransition = null;
        view.FindControl<TabStrip>("tabStrip")!.SelectedIndex = tab;
        CaptureWindow.Settle();
    }

    private static async Task CaptureTabAsync(EditViewModel editor, Element element, ToolTabExtension extension, Job job, Action<IToolContext, CaptureWindow> prepare)
    {
        // The scopes and the samples of the effects show the frame of the preview, which is there once the editor was.
        using (var editorWindow = new CaptureWindow(new EditView { DataContext = editor }, 1600, 900))
            await editorWindow.WaitUntilStableAsync();

        if (!extension.TryCreateContext(editor, out IToolContext? tab) || !extension.TryCreateContent(editor, out Control? view))
            throw new InvalidOperationException($"{extension.Name} did not open.");
        using (tab)
        {
            view.DataContext = tab;
            using var window = new CaptureWindow(view, job.Width, job.Height);
            tab.IsSelected.Value = true;
            CaptureWindow.Settle();
            prepare(tab, window);
            CaptureWindow.Settle();
            await window.WaitUntilStableAsync();
            await window.SaveAsync(job.Output);
            await RecordAsync(window, Service<IEditorClock>(editor), element, job);
            view.DataContext = null;
        }
    }

    private static async Task CaptureGraphAsync(EditViewModel editor, Element element, Job job)
    {
        int skip = job.Skip;
        using var model = new GraphEditorTabViewModel(editor);
        model.Element.Value = element;
        model.Select(OpenedProject.Find<KeyFrameAnimation<float>>(element, animation => animation.KeyFrames.Count >= job.KeyFrames && skip-- <= 0));
        var options = model.SelectedAnimation.Value!.Options;
        options.Value = options.Value with { Scale = 6, Offset = Vector2.Zero };
        using var window = new CaptureWindow(new GraphEditorTabView { DataContext = model }, job.Width, job.Height);
        // The first press fits the time, the second the values.
        for (int i = 0; i < 2; i++)
        {
            HeadlessTestHelpers.Click(window.All<Button>().Single(button => Equals(button.Tag, "FitAll")));
            await window.WaitUntilStableAsync();
        }
        // Without a pointer over the button, it has no highlight and no tooltip.
        window.Window.MouseMove(new Point(job.Width - 1, job.Height - 1));
        await window.WaitUntilStableAsync();
        await window.SaveAsync(job.Output);
        await RecordAsync(window, Service<IEditorClock>(editor), element, job);
    }

    private static async Task RecordAsync(CaptureWindow window, IEditorClock clock, Element element, Job job)
    {
        if (job.Motion is not { } name) return;
        using var motion = new Motion(window, job.Output);
        await motion.RecordAsync(name, clock, element, job);
    }

    // The editor while it plays: the shapes on each frame, without pictures.
    private static async Task PlayAsync(CaptureWindow window, IEditorClock clock, Job job, OpenedProject project, Action<Element> select)
    {
        Directory.CreateDirectory(job.Output);
        SvgExport.Reset();
        // The still of a panel is at another moment than the start.
        double start = job.From ?? job.At;
        Element? followed = null;
        for (int frame = 0; start + frame / job.FrameRate < job.To; frame++)
        {
            MediaTime time = MediaTime.FromSeconds(start + frame / job.FrameRate);
            clock.Seek(time);
            // As clicking the element that begins would do.
            if (project.ToFollow(time) is { } next && next != followed)
            {
                select(followed = next);
                await window.WaitUntilStableAsync();
                await ExpandAsync(window, job);
            }
            // The frame of a selection follows the picture, which can take a while.
            await window.WaitUntilDrawnAsync();
            SvgExport.Save((Control)window.Window.Content!, Path.Combine(job.Output, $"{frame:0000}.svg"), pictures: false);
        }
        SvgExport.SaveRuns(Path.Combine(job.Output, "runs.json"));
    }

    // A pointer that drags across the field of a number, one capture per step.
    private static async Task DragAsync(CaptureWindow window, Element element, Job job)
    {
        Directory.CreateDirectory(job.Output);
        SvgExport.Reset();
        var text = OpenedProject.Find<Graphics.Shapes.TextBlock>(element);
        ValueSliderField field = window.All<ValueSliderField>()
            .First(item => item.GetVisualAncestors().OfType<StringEditorBase>().First().Header == job.Field);
        Point at = window.BoundsOf(field).Center + new Point(30, 0);
        window.Window.MouseMove(at);
        await SaveAsync(0);
        window.Window.MouseDown(at, MouseButton.Left);
        for (int step = 1; text.Size.Value > job.Goal; step++)
        {
            if (step == 60) throw new InvalidOperationException($"The value stopped at {text.Size.Value}.");
            at -= new Point(job.Step, 0);
            window.Window.MouseMove(at, RawInputModifiers.LeftMouseButton);
            await SaveAsync(step);
        }
        window.Window.MouseUp(at, MouseButton.Left);
        SvgExport.SaveRuns(Path.Combine(job.Output, "runs.json"));

        async Task SaveAsync(int step)
        {
            CaptureWindow.Settle();
            await Task.Delay(200);
            await window.WaitUntilStableAsync();
            SvgExport.Save((Control)window.Window.Content!, Path.Combine(job.Output, $"{step:0000}.svg"));
        }
    }

    // Opens an effect in the properties.
    private static async Task ExpandAsync(CaptureWindow window, Job job)
    {
        if (job.Expand is not { } heading) return;
        TextBlock text = window.All<TextBlock>().First(block => block.Text == heading && (block.FindAncestorOfType<ObjectRow>() != null || Toggle(block) != null));
        if (IsOpen()) return;
        HeadlessTestHelpers.Click(window.Window, window.BoundsOf(text).Center);
        await window.WaitUntilStableAsync();
        if (!IsOpen()) throw new InvalidOperationException($"{heading} did not open.");

        // An effect is a row, which has more than its heading when it is open. An object such as a camera has a button to open it.
        bool IsOpen() => Toggle(text) is { } toggle ? toggle.IsChecked == true : text.FindAncestorOfType<ObjectRow>()!.Bounds.Height > 48;

        static ToggleButton? Toggle(TextBlock block) => block.GetVisualAncestors().OfType<ToggleButton>().FirstOrDefault(button => button.Name == "expandToggle");
    }

    // As dragging the splitter between the rows does.
    private static void SplitRows(EditViewModel editor, float top)
    {
        object layout = Internals.Property<object>(Internals.Property<object>(editor, "DockHost"), "Layout");
        var queue = new Queue<object>([Internals.Property<object>(layout, "Value")]);
        while (queue.TryDequeue(out object? item))
        {
            if (item is not IDock { VisibleDockables: { } children }) continue;
            if (item is IProportionalDock { Orientation: Dock.Model.Core.Orientation.Vertical }
                && children.Where(child => child is not IProportionalDockSplitter).ToArray() is [var upper, var lower])
            {
                upper.Proportion = top;
                lower.Proportion = 1 - top;
                return;
            }
            foreach (IDockable child in children) queue.Enqueue(child);
        }
        throw new InvalidOperationException("The editor has no upper and lower row.");
    }
}
