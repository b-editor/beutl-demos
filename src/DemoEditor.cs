using System.Reactive.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Automation;
using Avalonia.Input.Raw;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Editor.Components;
using Beutl.Editor.Components.LibraryThumbnails;
using Beutl.Editor.Components.LibraryTab.Views;
using Beutl.Editor.Components.LibraryTab.Views.LibraryViews;
using Avalonia.VisualTree;
using Beutl.Editor.Components.GraphEditorTab;
using Beutl.Editor.Components.GraphEditorTab.ViewModels;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Editor.Services;
using Beutl.Editor.PropertyEditors;
using Beutl.Editor.Components.ElementPropertyTab.Views;
using Beutl.Editor.Components.Helpers;
using Beutl.Extensibility;
using Beutl.Controls.PropertyEditors;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Effects;
using Beutl.Services;
using Avalonia.Styling;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dock;
using Dock.Avalonia.Controls;
using Beutl.Editor.Components.PropertyEditors.ViewModels;
using Beutl.Views;
using Beutl.Editor.Components.PropertyEditors.Views;
using Path = Avalonia.Controls.Shapes.Path;

namespace Beutl.HeadlessUITests.Demos;

// The scenario addresses scene objects and editor services. Only this adapter knows UI controls.
// Pointer targets are resolved from the current visual tree, never stored screen coordinates.
internal readonly record struct DemoAdjustment(float Value, double Seconds);

internal sealed class DemoEditor
{
    private readonly EditViewModel _editor;
    private readonly DemoCursorState _cursor;
    private Point _pointer = new(700, 380);
    private bool _focusCamera;
    private DemoCameraTarget? _cameraTarget;
    private DemoCameraTarget? _graphCameraTarget;
    private string? _instruction;
    private bool _cursorHidden;
    private double? _zoomOverride;

    // Shows the editor alone, or the whole app as its main window has it: the title bar, the project list and the editor.
    public DemoEditor(EditViewModel editor, int width, int height, double renderScale, bool showsWholeApp = false)
    {
        _editor = editor;
        Window = new Window { Width = width, Height = height };
        if (!showsWholeApp) Window.Content = new EditView { DataContext = editor };
        // The app's configuration, fonts and notifications reach controls through their window, as in ControlHost.
        ControlHost.ConfigureWindow?.Invoke(Window);
        _cursor = new DemoCursorState(Window);
        // Flyout hosts must render into the captured headless window.
        Window.Styles.Add(new Style(s => s.OfType<Popup>())
        {
            Setters = { new Setter(Popup.ShouldUseOverlayLayerProperty, true) }
        });
        MovePointer(_pointer);
        Window.Show();
        if (showsWholeApp)
        {
            Window.Bind(TemplatedControl.BackgroundProperty, Window.GetResourceObservable("MainWindowBackground"));
            // Attached once the window is open, the app keeps its startup notices and dialogs to itself.
            var shell = new MainView { DataContext = TestShell.MainViewModel };
            DemoMacTitleBar.AddTrafficLights(shell);
            Window.Content = shell;
        }
        Window.SetRenderScaling(renderScale);
        HeadlessTestHelpers.Render(3);
        Assert.That(Window.ClientSize, Is.EqualTo(new Size(width, height)), "DPI must not change the logical UI layout.");
        Assert.That(Window.RenderScaling, Is.EqualTo(renderScale));
        // The whole app keeps the dock layout its project was made with, where the graph editor opens once it is needed.
        if (showsWholeApp) return;
        Timeline.Options.Value = Timeline.Options.Value with { Scale = 0.85f };
        // Keep one reusable graph in the bottom dock, like a workspace arranged before recording.
        _editor.DockHost.OpenToolTab(new GraphEditorTabViewModel(editor), _editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom));
        _editor.OpenToolTab(Timeline);
        HeadlessTestHelpers.Render(2);
    }

    public Window Window { get; }

    // How much longer than usual the pointer travels, and how long it rests on a target before it presses there.
    public double TravelScale { get; init; } = 1;
    public double PressDelay { get; init; }

    // Text the camera pass draws over the finished frame while these are set, the badge in its corner.
    public string? Badge { get; set; }
    public string? Overlay { get; set; }
    public TimelineTabViewModel Timeline => _editor.FindToolTab<TimelineTabViewModel>()
        ?? throw new InvalidOperationException("The editor's Timeline tab is missing.");

    private GraphEditorTabViewModel? Graph => _editor.FindToolTab<GraphEditorTabViewModel>();

    private bool ShowsGraph => Graph is { IsSelected.Value: true };

    public bool GraphToolbarWraps
    {
        get
        {
            WrapPanel toolbar = Window.GetVisualDescendants().OfType<WrapPanel>()
                .Single(panel => panel is { Name: "GraphToolbar", IsEffectivelyVisible: true });
            return toolbar.Children.Max(item => item.Bounds.Top) >= toolbar.Children.Min(item => item.Bounds.Bottom);
        }
    }

    public Element Element(string name) => _editor.Scene.Children.Single(e => e.Name.Value == name);

    public ValueTask<bool> SaveAsync() => _editor.SaveAsync();

    public void Describe(string instruction)
    {
        _instruction = instruction;
        HeadlessTestHelpers.Render();
    }

    public async Task OverviewAsync(HeadlessVideoRecorder recorder, double seconds = 0.7)
    {
        _focusCamera = false;
        _graphCameraTarget = null;
        await recorder.HoldAsync(seconds);
    }

    public DemoPointerFrame CapturePointer() => new(
        Math.Clamp(_pointer.X / Window.ClientSize.Width, 0, 1),
        Math.Clamp(_pointer.Y / Window.ClientSize.Height, 0, 1), _focusCamera && (!ShowsGraph || _zoomOverride != null),
        Caption: _instruction, CameraTarget: _cameraTarget, Cursor: _cursor.At(_pointer),
        GraphTarget: ShowsGraph ? _graphCameraTarget : null, CursorHidden: _cursorHidden,
        ZoomOverride: _focusCamera ? _zoomOverride : null, Badge: Badge, Overlay: Overlay);

    // An agent works without a mouse; the arrow appears when a person takes over.
    public void HideCursor() => _cursorHidden = true;

    public void RevealCursor(double x, double y)
    {
        _cursorHidden = false;
        MovePointer(new Point(x * Window.ClientSize.Width, y * Window.ClientSize.Height));
        Window.MouseMove(_pointer);
    }

    public void FrameOn(Control control, double zoom) => FrameOn(CenterOf(control), zoom);

    public void FrameOn(DemoCameraTarget target, double zoom)
    {
        _cameraTarget = target;
        _graphCameraTarget = null;
        _focusCamera = true;
        _zoomOverride = zoom;
    }

    public void FrameOverview()
    {
        _cameraTarget = null;
        _graphCameraTarget = null;
        _focusCamera = false;
        _zoomOverride = null;
    }

    public async Task SweepAsync(HeadlessVideoRecorder recorder, double start, double end, double seconds)
    {
        int frames = Math.Max(1, (int)Math.Round(seconds * recorder.FrameRate));
        for (int frame = 0; frame < frames; frame++)
        {
            await SeekAsync(start + (end - start) * frame / frames);
            await recorder.FrameAsync();
        }
    }

    public async Task FramePropertyAsync(Guid owner, string name, HeadlessVideoRecorder recorder)
    {
        Control control = PropertyField(owner, name);
        await RevealInspectorControlAsync(control, recorder);
        await FrameControlAsync(control, recorder);
    }

    private async Task FrameControlAsync(Control control, HeadlessVideoRecorder recorder)
    {
        _cameraTarget = CenterOf(control);
        _graphCameraTarget = null;
        _focusCamera = true;
        await recorder.HoldAsync(0.6);
    }

    private DemoCameraTarget CenterOf(Control control)
    {
        Point center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), Window)!.Value;
        return new DemoCameraTarget(Math.Clamp(center.X / Window.ClientSize.Width, 0, 1),
            Math.Clamp(center.Y / Window.ClientSize.Height, 0, 1));
    }

    public async Task SeekAsync(double seconds)
    {
        HeadlessTestHelpers.Settle();
        await RenderThread.Dispatcher.InvokeAsync(() => { });
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var subscription = _editor.Player.AfterRendered.Subscribe(_ => rendered.TrySetResult());
        _editor.Player.CurrentFrame.Value = MediaTime.FromSeconds(seconds);
        _editor.Player.QueuePreviewRender();
        await rendered.Task.WaitAsync(TimeSpan.FromSeconds(15));
        if (_editor.Player.PreviewRenderError.Value is { } error) throw new InvalidOperationException(error);
        HeadlessTestHelpers.Render();
    }

    public async Task PlayAsync(HeadlessVideoRecorder recorder, double start, double end, double? parkAt = null)
    {
        _focusCamera = false;
        _graphCameraTarget = null;
        // The pause before playback can take the pointer off a field, so no field cursor sits over the playback.
        if (parkAt is { } time) await ParkPointerAsync(time, 0.6, recorder);
        else await recorder.HoldAsync(0.6);
        int count = (int)Math.Round((end - start) * recorder.FrameRate);
        for (int frame = 0; frame < count; frame++)
        {
            // Advance the real player clock and await its renderer; recording never races real-time playback.
            await SeekAsync(start + (double)frame / recorder.FrameRate);
            await recorder.FrameAsync();
        }
    }

    // Moves the pointer, in exactly the given pause, to empty timeline at the given time: the middle of the longest run
    // of rows no clip covers then, or the row below the last clip if there is none. Mid-timeline keeps the arrow clear
    // of clips and of the frame's bottom edge while the camera pulls out of a close-up.
    // Pass a time no playback reaches, so the playhead never passes under the pointer.
    private async Task ParkPointerAsync(double seconds, double pause, HeadlessVideoRecorder recorder)
    {
        TimelineTabView view = Window.GetVisualDescendants().OfType<TimelineTabView>().Single(v => v.IsEffectivelyVisible);
        Panel panel = view.FindControl<Panel>("TimelinePanel")!;
        ScrollViewer scroll = view.FindControl<ScrollViewer>("ContentScroll")!;
        MediaTime time = MediaTime.FromSeconds(seconds);
        HashSet<int> covered = _editor.Scene.Children.Where(e => e.Range.Contains(time)).Select(e => e.ZIndex.Value).ToHashSet();
        int last = _editor.Scene.Children.Max(e => e.ZIndex.Value);
        int first = last + 1, length = 0;
        for (int index = 0, run = 0; index <= last; index++)
        {
            run = covered.Contains(index) ? 0 : run + 1;
            if (run > length) (first, length) = (index - run + 1, run);
        }
        int row = first + Math.Max(length - 1, 0) / 2;
        var local = new Point(time.TimeToPixel(Timeline.Options.Value.Scale),
            (Timeline.CalculateLayerTop(row) + Timeline.CalculateLayerTop(row + 1)) / 2);
        Point destination = panel.TranslatePoint(local, Window)
            ?? throw new InvalidOperationException("The timeline is not attached.");
        if (!new Rect(scroll.TranslatePoint(default, Window)!.Value, scroll.Viewport).Contains(destination))
            throw new InvalidOperationException("The empty timeline row is out of view.");
        HeadlessTestHelpers.Render(2);
        Visual? hit = Window.InputHitTest(destination) as Visual;
        Assert.That(hit != null && (ReferenceEquals(hit, panel) || hit.GetVisualAncestors().Contains(panel))
            && !hit.GetSelfAndVisualAncestors().OfType<ElementView>().Any(), Is.True,
            $"The pointer must rest on empty timeline, not on {hit?.GetType().Name}.");
        Point from = _pointer;
        int frames = (int)Math.Round(pause * recorder.FrameRate);
        for (int frame = 1; frame <= frames; frame++)
        {
            double t = (double)frame / frames;
            t = t * t * (3 - 2 * t);
            MovePointer(from + (destination - from) * t);
            Window.MouseMove(_pointer);
            await recorder.FrameAsync();
        }
        Assert.That(_cursor.At(_pointer), Is.EqualTo("Arrow"));
    }

    public async Task SelectAsync(string name, HeadlessVideoRecorder recorder)
    {
        await ShowTimelineAsync(recorder);
        if (Graph is { } graph && graph.Element.Value != Element(name))
        {
            graph.Element.Value = null;
            graph.Select(null);
        }
        HeadlessTestHelpers.Render();
        Element element = Element(name);
        ElementView row = Window.GetVisualDescendants().OfType<ElementView>()
            .Single(v => v.DataContext is ElementViewModel model && model.Model == element);
        // ElementView stretches across the entire row; its named border is the actual clip hit target.
        Border target = row.FindControl<Border>("border")
            ?? throw new InvalidOperationException($"Timeline element '{name}' has no clip border.");
        ScrollViewer timeline = Window.GetVisualDescendants().OfType<TimelineTabView>().Single(v => v.IsEffectivelyVisible)
            .FindControl<ScrollViewer>("ContentScroll")!;
        Avalonia.Vector offset = timeline.Offset;
        target.BringIntoView();
        HeadlessTestHelpers.Render(2);
        // A programmatic scroll would jump; every scroll in the recording glides.
        if (timeline.Offset != offset)
            throw new InvalidOperationException($"Selecting timeline element '{name}' jumped the timeline; scroll it into view smoothly.");
        Point destination = target.TranslatePoint(new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)
            ?? throw new InvalidOperationException($"Timeline element '{name}' is not attached.");
        if (!new Rect(Window.ClientSize).Contains(destination))
            throw new InvalidOperationException($"Timeline element '{name}' did not scroll into view.");
        await ClickAsync(target, recorder);
        var selection = (IEditorSelection)_editor.GetService(typeof(IEditorSelection))!;
        if (selection.SelectedObject.Value != element)
            throw new InvalidOperationException($"Clicking timeline element '{name}' did not select it.");
    }

    public async Task PointAtAsync(Control target, HeadlessVideoRecorder recorder, Point? position = null)
    {
        // Encoding can take longer than the pointer's recorded travel time. Keep wall-clock
        // tooltip timers from opening another popup over a target before its recorded click.
        ToolTip.SetShowDelay(target, int.MaxValue);
        ToolTip.SetBetweenShowDelay(target, -1);
        ToolTip.SetIsOpen(target, false);
        await RevealInspectorControlAsync(target, recorder);
        HeadlessTestHelpers.Render(2);
        Point destination = target.TranslatePoint(position ?? new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)
            ?? throw new InvalidOperationException("The pointer target is not attached.");
        if (!new Rect(Window.ClientSize).Contains(destination))
            throw new InvalidOperationException("The pointer target did not scroll into view.");
        await MoveToAsync(destination, recorder);
    }

    private async Task RevealInspectorControlAsync(Control target, HeadlessVideoRecorder recorder)
    {
        // The panel of the element's settings and the list of all its properties scroll on their own.
        ScrollViewer? scroll = target.GetVisualAncestors().OfType<ScrollViewer>()
            .FirstOrDefault(v => v.Name is "fieldsScrollViewer" or "scrollViewer");
        if (scroll == null) return;
        Point origin = scroll.TranslatePoint(default, Window)!.Value;
        bool moved = false;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            HeadlessTestHelpers.Render(2);
            double y = target.TranslatePoint(new Point(0, target.Bounds.Height / 2), Window)!.Value.Y;
            double top = origin.Y + 24, bottom = origin.Y + scroll.Bounds.Height - 24;
            if (y >= top && y <= bottom) return;
            // The first and the last field cannot come further in than where the scroll ends.
            double rest = y < top ? scroll.Offset.Y : scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y;
            if (rest < 0.5 && y > origin.Y && y < origin.Y + scroll.Bounds.Height) return;
            if (!moved)
            {
                await MoveToAsync(origin + new Avalonia.Vector(scroll.Bounds.Width * 0.72, scroll.Bounds.Height * 0.55), recorder);
                moved = true;
            }
            // One gesture brings the field a little inside the edge it comes from.
            double distance = y < top ? y - (top + 40) : y - (bottom - 40);
            await WheelSmoothlyAsync(new Avalonia.Vector(0, -distance / WheelPixels), ScrollSeconds(distance), recorder);
        }
        throw new InvalidOperationException("The inspector field could not be reached by scrolling.");
    }

    // A wheel unit scrolls a scroll viewer 50 px.
    private const double WheelPixels = 50;

    private static double ScrollSeconds(double pixels) => Math.Clamp(0.3 + Math.Abs(pixels) / 1500, 0.35, 0.7);

    // Scrolls as a trackpad does: the wheel's travel arrives in small steps over several frames, easing in and out,
    // instead of whole notches that jump. A zooming wheel composes the same way.
    private async Task WheelSmoothlyAsync(Avalonia.Vector travel, double seconds, HeadlessVideoRecorder recorder,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        int frames = Math.Max(2, (int)Math.Round(seconds * recorder.FrameRate));
        double sent = 0;
        for (int frame = 1; frame <= frames; frame++)
        {
            double t = (double)frame / frames;
            t = t * t * (3 - 2 * t);
            Window.MouseWheel(_pointer, travel * (t - sent), modifiers);
            sent = t;
            await recorder.FrameAsync();
        }
    }

    private async Task MoveToAsync(Point destination, HeadlessVideoRecorder recorder)
    {
        Point from = _pointer;
        double distance = Math.Sqrt(Math.Pow(destination.X - from.X, 2) + Math.Pow(destination.Y - from.Y, 2));
        if (distance < 0.5) return;
        double travelSeconds = Math.Clamp(0.35 + distance / 2100, 0.45, 0.95) * TravelScale;
        int frames = Math.Max(1, (int)Math.Round(recorder.FrameRate * travelSeconds));
        for (int frame = 1; frame <= frames; frame++)
        {
            double t = (double)frame / frames;
            t = t * t * (3 - 2 * t);
            MovePointer(from + (destination - from) * t);
            Window.MouseMove(_pointer);
            await recorder.FrameAsync();
        }
    }

    // Drags from one point of the control to another, drawing the preview as it follows.
    public async Task DragAsync(Control control, Point from, Point to, double seconds, HeadlessVideoRecorder recorder)
    {
        await PointAtAsync(control, recorder, from);
        Point start = _pointer;
        await recorder.HoldAsync(PressDelay);
        Window.MouseDown(start, MouseButton.Left);
        try
        {
            int frames = (int)Math.Round(seconds * recorder.FrameRate);
            for (int frame = 1; frame <= frames; frame++)
            {
                double t = (double)frame / frames;
                t = t * t * (3 - 2 * t);
                MovePointer(start + (to - from) * t);
                Window.MouseMove(_pointer, RawInputModifiers.LeftMouseButton);
                await SeekAsync(_editor.Player.CurrentFrame.Value.ToSeconds());
                await recorder.FrameAsync();
            }
            await recorder.HoldAsync(PressDelay);
        }
        finally { Window.MouseUp(_pointer, MouseButton.Left); }
        HeadlessTestHelpers.Settle();
    }

    public async Task ClickAsync(Control target, HeadlessVideoRecorder recorder, Point? position = null,
        MouseButton button = MouseButton.Left)
    {
        await PointAtAsync(target, recorder, position);
        await recorder.HoldAsync(PressDelay);
        // Resolve again after the pointer travel in case an expander changed the layout.
        Point hit = target.TranslatePoint(position ?? new Point(target.Bounds.Width / 2, target.Bounds.Height / 2), Window)
            ?? throw new InvalidOperationException("The click target detached while moving the pointer.");
        MovePointer(hit);
        Window.MouseMove(hit);
        Window.MouseDown(_pointer, button);
        // Long enough to see the control pressed.
        await recorder.HoldAsync(PressDelay / 3);
        Window.MouseUp(_pointer, button);
        HeadlessTestHelpers.Settle();
        await recorder.TransitionAsync(0.35);
    }

    public async Task AddClippingAsync(Guid owner, HeadlessVideoRecorder recorder)
    {
        ObjectListSection view = Window.GetVisualDescendants().OfType<ObjectListSection>()
            .Single(v => v.IsEffectivelyVisible && v.DataContext is FilterEffectEditorViewModel vm
                && vm.PropertyAdapter.GetEngineProperty() is { } property && property.GetOwnerObject()?.Id.Value == owner);
        var filter = (FilterEffectEditorViewModel)view.DataContext!;
        // An unset filter has no rows yet: + puts the first effect into a new group.
        await ClickAsync(view.FindControl<Button>("addButton")!, recorder);
        LibraryItemPickerFlyoutPresenter picker = Window.GetVisualDescendants().OfType<LibraryItemPickerFlyoutPresenter>().Single();
        // The picker opens below the panel's middle, so follow it down to its tiles and buttons.
        _cameraTarget = CenterOf(picker);
        // Effects open as thumbnail tiles by default since Beutl 2.0.0-preview.12; use whichever view the picker shows.
        var list = picker.GetVisualDescendants().OfType<ListBox>()
            .Single(v => v.Name is "PART_ListBox" or "PART_TileListBox" && v.IsEffectivelyVisible);
        var scroll = list.GetVisualDescendants().OfType<ScrollViewer>().First();
        await WaitForThumbnailsAsync(list);
        ListBoxItem? FindClipping() => list.GetVisualDescendants().OfType<ListBoxItem>().SingleOrDefault(i =>
            i.DataContext is PinnableLibraryItem { UserData: SingleTypeLibraryItem library } && library.ImplementationType == typeof(Clipping));
        await PointAtAsync(list, recorder);
        HeadlessTestHelpers.Render();
        int index = list.Items.Cast<object?>().ToList().FindIndex(o =>
            o is PinnableLibraryItem { UserData: SingleTypeLibraryItem library } && library.ImplementationType == typeof(Clipping));
        if (index < 0) throw new InvalidOperationException("Clipping is not in the effect picker.");
        double top, pitch;
        if (list.ContainerFromIndex(index) is { } realized)
        {
            // The tile grid creates every tile, so Clipping's own position is known.
            top = realized.TranslatePoint(default, scroll)!.Value.Y;
            pitch = realized.Bounds.Height + realized.Margin.Top + realized.Margin.Bottom;
        }
        else
        {
            // The list creates rows only around what it shows, but its rows share one height, so Clipping's row is as
            // far down as its index.
            Control[] rows = [.. list.GetRealizedContainers().OrderBy(list.IndexFromContainer)];
            double firstTop = rows[0].TranslatePoint(default, scroll)!.Value.Y;
            pitch = rows[1].TranslatePoint(default, scroll)!.Value.Y - firstTop;
            top = firstTop + (index - list.IndexFromContainer(rows[0])) * pitch;
        }
        // One gesture brings it into view with a row below it.
        double distance = Math.Min(top + 2 * pitch - scroll.Viewport.Height,
            scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y);
        if (distance > 1) await WheelSmoothlyAsync(new Avalonia.Vector(0, -distance / WheelPixels), ScrollSeconds(distance), recorder);
        ListBoxItem? item = null;
        for (int attempt = 0; ; attempt++)
        {
            HeadlessTestHelpers.Render();
            item = FindClipping();
            double y = item?.TranslatePoint(new Point(0, item.Bounds.Height / 2), scroll)?.Y ?? double.PositiveInfinity;
            if (item != null && y >= item.Bounds.Height / 2 && y <= scroll.Viewport.Height - item.Bounds.Height / 2) break;
            if (attempt == 3) throw new InvalidOperationException("Clipping was not found in the effect picker.");
            // A missed estimate finishes with another smooth gesture from where the row is now.
            double miss = item == null ? 2 * pitch : y - (scroll.Viewport.Height - 1.5 * pitch);
            await WheelSmoothlyAsync(new Avalonia.Vector(0, -miss / WheelPixels), ScrollSeconds(miss), recorder);
        }
        await WaitForThumbnailsAsync(list);
        await recorder.HoldAsync(0.8);
        await ClickAsync(item, recorder);
        Assert.That(picker.SelectedItem?.UserData,
            Is.InstanceOf<SingleTypeLibraryItem>().And.Property(nameof(SingleTypeLibraryItem.ImplementationType)).EqualTo(typeof(Clipping)));
        await recorder.CheckpointAsync("effect-picker");
        Button accept = picker.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "AcceptButton");
        await ClickAsync(accept, recorder);
        HeadlessTestHelpers.Settle();
        Assert.That(filter.Value.Value, Is.InstanceOf<FilterEffectGroup>(), "+ must add Clipping inside an effect group.");
        ObjectRow child = view.GetVisualDescendants().OfType<ObjectRow>()
            .Single(v => v.DataContext is FilterEffectEditorViewModel { Value.Value: Clipping });
        var model = (FilterEffectEditorViewModel)child.DataContext!;
        ToggleButton heading = child.FindControl<ToggleButton>("reorderHandle")!;
        _cameraTarget = CenterOf(heading);
        if (!model.IsExpanded.Value) await ClickAsync(heading, recorder);
        if (!model.IsExpanded.Value) throw new InvalidOperationException("The clipping row did not open.");
        await PointAtAsync(heading, recorder);
        await recorder.HoldAsync(0.9);
    }

    // Tiles draw their thumbnails in the background while the recording runs faster than real time. Wait, without
    // recording, until those on screen show what a person would see a moment after the picker opens.
    private static Task WaitForThumbnailsAsync(Control root) => HeadlessTestHelpers.WaitUntilAsync(() =>
    {
        HeadlessTestHelpers.Render();
        return root.GetVisualDescendants().OfType<AnimatedThumbnail>()
            .Where(t => t.IsOnScreen && t.Source != null)
            .All(t => t.Source is LibraryThumbnailSource { Failed: true }
                || t.Source!.Still != null && (!t.IsPlaying || t.Source.Frames != null));
    }, TimeSpan.FromSeconds(120), "The effect picker's thumbnails did not draw.");

    public async Task AddKeyframeAsync(Guid owner, string name, HeadlessVideoRecorder recorder)
    {
        PropertyEditorMenu menu = PropertyMenu(owner, name);
        var vm = (PropertyEditorViewModel)menu.DataContext!;
        if (!vm.HasAnimation.Value)
        {
            // The field's diamond adds the first key at the playhead, then the field's menu opens the graph.
            Button diamond = menu.FindControl<Button>("menuButton")!;
            await ClickAsync(diamond, recorder);
            Assert.That(vm.HasAnimation.Value, Is.True, "The diamond must start the animation.");
            await recorder.HoldAsync(0.4);
            var flyout = (FluentAvalonia.UI.Controls.FAMenuFlyout)diamond.ContextFlyout!;
            flyout.Popup.ShouldUseOverlayLayer = true;
            await ClickAsync(diamond, recorder, button: MouseButton.Right);
            await recorder.HoldAsync(0.8);
            var edit = flyout.Items.OfType<FluentAvalonia.UI.Controls.FAMenuFlyoutItem>()
                .Single(item => item.IsVisible && item.Text == Beutl.Language.Strings.EditAnimation);
            await PointAtAsync(edit, recorder);
            await recorder.CheckpointAsync(name + "-animation-menu");
            await ClickAsync(edit, recorder);
        }
        else
        {
            Button insert = Window.GetVisualDescendants().OfType<Button>().Single(b =>
                b.IsEffectivelyVisible && b.Classes.Contains("graph-animation")
                && b.DataContext is GraphEditorTreeItemViewModel item
                && item.Property is { } property && property.Name == name && property.GetOwnerObject()?.Id.Value == owner);
            var item = (GraphEditorTreeItemViewModel)insert.DataContext!;
            Assert.That(item.HasKeyFrame.Value, Is.False, "The tree button must insert, not remove, a key.");
            int count = item.Animation!.KeyFrames.Count;
            await PointAtAsync(insert, recorder);
            if (_pointer.Y > Window.ClientSize.Height - 40)
            {
                // Keep the whole recording cursor visible when the selected row is at the bottom.
                await WheelSmoothlyAsync(new Avalonia.Vector(0, -1), 0.2, recorder);
            }
            bool clicked = false;
            void OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs args) => clicked = true;
            insert.AddHandler(Button.ClickEvent, OnClick, handledEventsToo: true);
            try { await ClickAsync(insert, recorder); }
            finally { insert.RemoveHandler(Button.ClickEvent, OnClick); }
            Assert.That(clicked, Is.True,
                $"Graph tree button did not receive the click at {_pointer}; hit: {Window.InputHitTest(_pointer)?.GetType().Name}.");
            Assert.That(_pointer.Y, Is.LessThanOrEqualTo(Window.ClientSize.Height - 32));
            Assert.That(item.Animation!.KeyFrames.Count, Is.EqualTo(count + 1),
                $"CanAnimate={item.CanAnimate.Value}, selectedGraph={Graph?.SelectedAnimation.Value != null}, currentItem={ReferenceEquals(insert.DataContext, item)}.");
            Assert.That(item.HasKeyFrame.Value, Is.True);
            await recorder.CheckpointAsync($"{name}-tree-key-{count + 1}");
        }
    }

    public PropertyEditorMenu PropertyMenu(Guid owner, string name) => PropertyRow(owner, name).Menu;

    public PropertyEditor PropertyField(Guid owner, string name)
        => PropertyMenu(owner, name).GetVisualAncestors().OfType<PropertyEditor>().First();

    private bool ShowsFieldOf(Guid owner) => Window.GetVisualDescendants().OfType<PropertyEditorMenu>()
        .Any(v => IsShown(v) && v.DataContext is PropertyEditorViewModel vm
            && vm.EditedProperties.Any(p => p.GetEngineProperty()?.GetOwnerObject()?.Id.Value == owner));

    // A field hides its menu's button while that has nothing to say, so ask the field.
    private static bool IsShown(PropertyEditorMenu menu)
        => menu.GetVisualAncestors().OfType<PropertyEditor>().FirstOrDefault() is { } field
            ? field.IsEffectivelyVisible && field.Bounds.Height > 0 : menu.IsEffectivelyVisible;

    // Properties can share one row, such as X and Y; Component is the property's place in its row.
    private (PropertyEditorMenu Menu, int Component) PropertyRow(Guid owner, string name) => Window.GetVisualDescendants()
        .OfType<PropertyEditorMenu>()
        .Where(IsShown)
        .Select(v => (Menu: v, Component: v.DataContext is PropertyEditorViewModel vm
            ? vm.EditedProperties.ToList().FindIndex(p => p.GetEngineProperty() is { } property
                && property.Name == name && property.GetOwnerObject()?.Id.Value == owner)
            : -1))
        .Single(row => row.Component >= 0);

    public async Task TypePropertyAsync(Guid owner, string name, string value, HeadlessVideoRecorder recorder)
    {
        PropertyEditor field = PropertyField(owner, name);
        TextBox input = field.GetVisualDescendants().OfType<TextBox>().Single(t => t.Name == "PART_InnerTextBox");
        await ClickAsync(input, recorder);
        input.SelectAll();
        await recorder.HoldAsync(0.25);
        foreach (char character in value)
        {
            Window.KeyTextInput(character.ToString());
            await recorder.HoldAsync(0.1);
        }
        // Production's Enter behavior commits numeric fields; multiline text uses Ctrl+Enter.
        RawInputModifiers modifiers = input.AcceptsReturn ? RawInputModifiers.Control : RawInputModifiers.None;
        Window.KeyPressQwerty(PhysicalKey.Enter, modifiers);
        Window.KeyReleaseQwerty(PhysicalKey.Enter, modifiers);
        Assert.That(input.IsKeyboardFocusWithin, Is.False, "Enter must commit the edit.");
        HeadlessTestHelpers.Settle();
        await SeekAsync(_editor.Player.CurrentFrame.Value.ToSeconds());
        await recorder.HoldAsync(0.8);
    }

    public async Task ScrubPropertyAsync(Guid owner, string name, HeadlessVideoRecorder recorder, params DemoAdjustment[] adjustments)
    {
        (PropertyEditorMenu menu, int component) = PropertyRow(owner, name);
        TextBlock header;
        ValueSliderField? box = null;
        Func<float> value;
        float smallChange;
        if (((PropertyEditorViewModel)menu.DataContext!).EditedProperties.Count > 1)
        {
            // Each value of a joined row has its own draggable label inside the row's box.
            var vector = menu.GetVisualAncestors().OfType<Vector2Editor<float>>().First();
            header = vector.GetVisualDescendants().OfType<TextBlock>()
                .Single(t => t.Name == (component == 0 ? "PART_HeaderFirstTextBlock" : "PART_HeaderSecondTextBlock"));
            value = () => component == 0 ? vector.FirstValue : vector.SecondValue;
            smallChange = vector.SmallChange;
        }
        else
        {
            var field = menu.GetVisualAncestors().OfType<NumberEditor<float>>().First();
            header = field.GetVisualDescendants().OfType<TextBlock>().Single(t => t.Name == "PART_HeaderTextBlock");
            // In the panel the whole field takes the drag, its name included.
            box = field.GetVisualDescendants().OfType<ValueSliderField>().SingleOrDefault(v => v.IsEffectivelyVisible);
            value = () => field.Value;
            smallChange = field.SmallChange;
        }
        await RevealInspectorControlAsync(header, recorder);
        Control target = (Control?)box ?? header;
        Point press = box == null ? PressablePoint(header)
            : header.TranslatePoint(new Point(header.Bounds.Width / 2, header.Bounds.Height / 2), box)!.Value;
        await PointAtAsync(target, recorder, press);
        await recorder.HoldAsync(0.5);
        // The app holds the pointer still during such a drag, so it never brings up the tips of what this one passes over.
        ToolTip.SetServiceEnabled(Window, false);
        Window.MouseDown(_pointer, MouseButton.Left);
        try
        {
            if (box != null)
            {
                // A press on a field edits its text until it has travelled a few pixels, which do not change the value.
                MovePointer(_pointer + new Avalonia.Vector(adjustments[0].Value < value() ? -4 : 4, 0));
                Window.MouseMove(_pointer, RawInputModifiers.LeftMouseButton);
                await recorder.FrameAsync();
            }
            for (int index = 0; index < adjustments.Length; index++)
            {
                DemoAdjustment adjustment = adjustments[index];
                float initialValue = value();
                if (Math.Abs(initialValue - adjustment.Value) < 0.001f) continue;
                // Keep the mouse held while checking the preview and reversing for a small correction.
                bool coarse = Math.Abs(adjustment.Value - initialValue) / smallChange > 180;
                RawInputModifiers modifiers = coarse ? RawInputModifiers.Shift : RawInputModifiers.None;
                double coefficient = coarse ? 10 : 1;
                Point start = _pointer;
                Point end = start + new Avalonia.Vector((adjustment.Value - initialValue) / smallChange / coefficient, 0);
                if (!new Rect(Window.ClientSize).Contains(end)) throw new InvalidOperationException("Property scrub leaves the captured window.");
                int frames = (int)Math.Round(adjustment.Seconds * recorder.FrameRate);
                for (int frame = 1; frame <= frames; frame++)
                {
                    double t = (double)frame / frames;
                    t = t * t * (3 - 2 * t);
                    // Whole-pixel deltas prevent float noise from appearing in the live value.
                    MovePointer(start + new Avalonia.Vector(Math.Round((end.X - start.X) * t), 0));
                    Window.MouseMove(_pointer, RawInputModifiers.LeftMouseButton | modifiers);
                    await SeekAsync(_editor.Player.CurrentFrame.Value.ToSeconds());
                    await recorder.FrameAsync();
                }
                Assert.That(value(), Is.EqualTo(adjustment.Value).Within(0.001), $"{name} must change through the header drag.");
                if (index < adjustments.Length - 1) await recorder.HoldAsync(0.55);
            }
        }
        finally
        {
            Window.MouseUp(_pointer, MouseButton.Left);
        }
        HeadlessTestHelpers.Settle();
        await recorder.HoldAsync(0.8);
        ToolTip.SetServiceEnabled(Window, true);
    }

    // The text box beside a vector value's label covers the label's right half, so take the point nearest the
    // label's center that the label itself receives.
    private Point PressablePoint(Control label)
    {
        HeadlessTestHelpers.Render(2);
        for (double x = Math.Floor(label.Bounds.Width / 2); x >= 1; x--)
        {
            var local = new Point(x, label.Bounds.Height / 2);
            if (label.TranslatePoint(local, Window) is { } point && Window.InputHitTest(point) is Visual hit
                && (ReferenceEquals(hit, label) || hit.GetVisualAncestors().Contains(label)))
                return local;
        }
        throw new InvalidOperationException($"No part of the '{(label as TextBlock)?.Text}' label receives a press.");
    }

    public async Task ScrubAsync(double seconds, HeadlessVideoRecorder recorder)
    {
        GraphEditorView? graph = Window.GetVisualDescendants().OfType<GraphEditorView>().SingleOrDefault(v => v.IsEffectivelyVisible);
        Control view = graph ?? (Control)Window.GetVisualDescendants().OfType<TimelineTabView>().Single(v => v.IsEffectivelyVisible);
        float scale = graph?.DataContext is GraphEditorViewModel model ? model.Options.Value.Scale : Timeline.Options.Value.Scale;
        ScrollViewer scroll = view.FindControl<ScrollViewer>(graph != null ? "scroll" : "ContentScroll")!;
        Border ruler = view.FindControl<Border>("RulerBar")!;
        double x = MediaTime.FromSeconds(seconds).TimeToPixel(scale) - scroll.Offset.X;
        if (x < 0 || x > ruler.Bounds.Width - 4)
            throw new InvalidOperationException("The fixed timeline range must contain every recorded edit.");
        await PointAtAsync(ruler, recorder, new Point(Math.Clamp(x, 1, ruler.Bounds.Width - 4), 22));
        Window.MouseDown(_pointer, MouseButton.Left);
        Window.MouseUp(_pointer, MouseButton.Left);
        // Keep the composition's original sub-frame key times while the recorder samples at 30 fps.
        await SeekAsync(seconds);
        await recorder.HoldAsync(0.4);
    }

    public async Task FitGraphAsync(HeadlessVideoRecorder recorder, bool movesCamera = true)
    {
        GraphEditorView view = Window.GetVisualDescendants().OfType<GraphEditorView>().Single(v => v.IsEffectivelyVisible);
        if (movesCamera)
        {
            // Leave the inspector crop before touching controls at the bottom of the window.
            if (CapturePointer().Focus) await OverviewAsync(recorder, 1.2);
            else _focusCamera = false;
            _graphCameraTarget = CenterOf(view);
        }
        var model = (GraphEditorViewModel)view.DataContext!;
        Assert.That(model.Animation.KeyFrames.Count, Is.GreaterThan(1));
        await GraphActionAsync("FitAll", recorder);
        await recorder.HoldAsync(0.8);
        ScrollViewer scroll = view.FindControl<ScrollViewer>("scroll")!;
        TestContext.Progress.WriteLine($"Graph fit: scale={model.Options.Value.Scale}, offset={scroll.Offset}, optionOffset={model.Options.Value.Offset}, margin={model.Margin.Value}, panel={model.PanelWidth.Value}, extent={scroll.Extent}, viewport={scroll.Viewport}");
        double span = (model.Animation.KeyFrames.Last().KeyTime.Value - model.Animation.KeyFrames.First().KeyTime.Value)
            .TimeToPixel(model.Options.Value.Scale);
        Assert.That(span, Is.GreaterThan(scroll.Viewport.Width * 0.8), "Fit must use the horizontal plot area too.");
        foreach (Path key in view.GetVisualDescendants().OfType<Path>().Where(p => p.Name == "KeyTimeIcon"))
        {
            Point center = key.TranslatePoint(default, scroll)!.Value;
            // A key at absolute time zero sits on the left edge: scroll offsets cannot be negative.
            Assert.That(center.X, Is.InRange(0, scroll.Viewport.Width - 16),
                "Fitted keys must be visible horizontally before editing the curve.");
            Assert.That(center.Y, Is.InRange(16, scroll.Viewport.Height - 16),
                "Fitted keys must be visible vertically before editing the curve.");
        }
    }

    public async Task PrepareSplineHandlesAsync(HeadlessVideoRecorder recorder, bool symmetric = false)
    {
        await SelectGraphKeysAsync(recorder);
        // Expose linear tangents before shaping the curve by hand.
        await GraphActionAsync("Linear", recorder);
        if (symmetric)
        {
            GraphEditorView view = Window.GetVisualDescendants().OfType<GraphEditorView>().Single(v => v.IsEffectivelyVisible);
            Button button = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, "TangentMode"));
            var flyout = (FluentAvalonia.UI.Controls.FAMenuFlyout)button.Flyout!;
            flyout.Popup.ShouldUseOverlayLayer = true;
            await ClickAsync(button, recorder);
            var option = flyout.Items.OfType<FluentAvalonia.UI.Controls.FARadioMenuFlyoutItem>()
                .Single(item => Equals(item.Tag, "Symmetry"));
            await PointAtAsync(option, recorder);
            await recorder.CheckpointAsync("Create-symmetry-menu");
            await recorder.HoldAsync(0.4);
            await ClickAsync(option, recorder);
            var model = (GraphEditorViewModel)view.DataContext!;
            Assert.That(model.Symmetry.Value, Is.True);
            Assert.That(model.Separately.Value, Is.False);
        }
    }

    public async Task DragSplineHandleAsync(int segmentIndex, bool incoming, float x, float y, HeadlessVideoRecorder recorder,
        bool symmetric = false)
    {
        GraphEditorView view = Window.GetVisualDescendants().OfType<GraphEditorView>().Single(v => v.IsEffectivelyVisible);
        var model = (GraphEditorViewModel)view.DataContext!;
        var item = model.SelectedView.Value!.KeyFrames[segmentIndex];
        var spline = (SplineEasing)item.Model.Easing.Value;
        Path handle = view.GetVisualDescendants().OfType<Path>().Single(p =>
            ReferenceEquals(p.DataContext, item) && Equals(p.Tag, incoming ? "ControlPoint2" : "ControlPoint1"));
        Assert.That(handle.IsEffectivelyVisible, Is.True);
        await PointAtAsync(handle, recorder, default(Point));
        await recorder.HoldAsync(0.25);
        Point localStart = incoming ? item.ControlPoint2.Value : item.ControlPoint1.Value;
        Point localEnd = new(x * item.Width.Value, (item.Decreasing.Value ? y : 1 - y) * item.Height.Value);
        Point start = _pointer;
        Point end = start + (localEnd - localStart);
        RawInputModifiers modifiers = symmetric ? RawInputModifiers.None : RawInputModifiers.Alt;
        var opposite = symmetric ? GraphEditorTangentCoupling.OppositeSegment(item, incoming) : null;
        bool verifyCoupling = opposite != null && item.Height.Value > 0 && opposite.Height.Value > 0;
        if (symmetric) Assert.That(model.Symmetry.Value, Is.True);
        Window.MouseDown(start, MouseButton.Left, modifiers);
        Assert.That(view.ControlPointMoveState?.Segment, Is.SameAs(item));
        Assert.That(view.ControlPointMoveState?.Incoming, Is.EqualTo(incoming));
        try
        {
            int frames = (int)(1.4 * recorder.FrameRate);
            for (int i = 1; i <= frames; i++)
            {
                double t = (double)i / frames;
                t = t * t * (3 - 2 * t);
                MovePointer(start + (end - start) * t);
                Window.MouseMove(_pointer, RawInputModifiers.LeftMouseButton | modifiers);
                if (verifyCoupling)
                {
                    Point driver = GraphEditorTangentCoupling.Vector(item, incoming);
                    Point paired = GraphEditorTangentCoupling.Vector(opposite!, !incoming);
                    Assert.That(paired.X, Is.EqualTo(-driver.X).Within(0.00001), "The opposite handle must follow each drag frame.");
                    Assert.That(paired.Y, Is.EqualTo(-driver.Y).Within(0.001));
                }
                await SeekAsync(_editor.Player.CurrentFrame.Value.ToSeconds());
                await recorder.FrameAsync();
            }
        }
        finally { Window.MouseUp(_pointer, MouseButton.Left, modifiers); }
        HeadlessTestHelpers.Settle();
        Assert.That(incoming ? spline.X2 : spline.X1, Is.EqualTo(x).Within(0.00001));
        Assert.That(incoming ? spline.Y2 : spline.Y1, Is.EqualTo(y).Within(0.00001));
        await recorder.HoldAsync(0.2);
    }

    public async Task MoveEndingKeyAsync(double localTime, HeadlessVideoRecorder recorder)
    {
        GraphEditorView view = Window.GetVisualDescendants().OfType<GraphEditorView>().Single(v => v.IsEffectivelyVisible);
        _graphCameraTarget = CenterOf(view);
        var model = (GraphEditorViewModel)view.DataContext!;
        Path key = view.GetVisualDescendants().OfType<Path>().Where(p => p.Name == "KeyTimeIcon")
            .OrderBy(p => ((GraphEditorKeyFrameViewModel)p.DataContext!).Model.KeyTime.Value).Last();
        var item = (GraphEditorKeyFrameViewModel)key.DataContext!;
        ScrollViewer scroll = view.FindControl<ScrollViewer>("scroll")!;
        double keyY = key.TranslatePoint(default, scroll)!.Value.Y;
        if (keyY < 16 || keyY > scroll.Viewport.Height - 16)
        {
            // Smaller laptop layouts may clip a newly raised value. Fit only the height,
            // leaving enough time visible to drag the ending key later in the sequence.
            ToggleButton autoHeight = view.GetVisualDescendants().OfType<ToggleButton>()
                .Single(b => Equals(b.Tag, "AutoHeight"));
            Assert.That(autoHeight.IsChecked, Is.Not.True);
            await ClickAsync(autoHeight, recorder);
            await recorder.HoldAsync(0.6);
            Assert.That(key.TranslatePoint(default, scroll)!.Value.Y,
                Is.InRange(16, scroll.Viewport.Height - 16));
        }
        // Move the playhead a little before the endpoint so it cannot intercept the diamond.
        await ScrubAsync(model.Element!.Start.Value.ToSeconds() + item.Model.KeyTime.Value.ToSeconds() - 0.08, recorder);
        await PointAtAsync(key, recorder, default(Point));
        Point start = _pointer;
        Point end = start + new Avalonia.Vector((MediaTime.FromSeconds(localTime) - item.Model.KeyTime.Value)
            .TimeToPixel(model.Options.Value.Scale), 0);
        Window.MouseDown(start, MouseButton.Left);
        Assert.That(view.KeyTimeMoveState?.KeyFrame, Is.SameAs(item.Model));
        try
        {
            int frames = (int)(1.3 * recorder.FrameRate);
            for (int i = 1; i <= frames; i++)
            {
                double t = (double)i / frames;
                t = t * t * (3 - 2 * t);
                MovePointer(start + (end - start) * t);
                Window.MouseMove(_pointer, RawInputModifiers.LeftMouseButton | RawInputModifiers.Shift);
                await SeekAsync(_editor.Player.CurrentFrame.Value.ToSeconds());
                await recorder.FrameAsync();
            }
        }
        finally { Window.MouseUp(_pointer, MouseButton.Left); }
        Assert.That(item.Model.KeyTime.Value, Is.EqualTo(MediaTime.FromSeconds(localTime)));
        Assert.That(Convert.ToSingle(item.Model.Value), Is.EqualTo(475));
        await recorder.HoldAsync(0.5);
    }

    public async Task SelectGraphKeysAsync(HeadlessVideoRecorder recorder)
    {
        Path[] keys = Window.GetVisualDescendants().OfType<Path>()
            .Where(p => p.IsEffectivelyVisible && p.Name == "KeyTimeIcon" && p.DataContext is GraphEditorKeyFrameViewModel)
            .OrderBy(p => ((GraphEditorKeyFrameViewModel)p.DataContext!).Model.KeyTime.Value).ToArray();
        Assert.That(keys.Length, Is.GreaterThanOrEqualTo(3));
        // The playhead overlays the ending diamond. Focus the hold key, then use the native Select All shortcut.
        await ClickAsync(keys[1], recorder, new Point(0, 0));
        // The keymap decides this shortcut since Beutl 2.0.0-preview.17: Command on macOS, where Headless reports Control.
        KeyGesture selectAll = GetCommandGestureExtension.GetKeyGesture(typeof(GraphEditorTabExtension), "graphEditor.selectAll")
            ?? throw new InvalidOperationException("The graph editor's Select All has no shortcut.");
        Window.KeyPress(selectAll.Key, (RawInputModifiers)selectAll.KeyModifiers, PhysicalKey.None, null);
        Window.KeyRelease(selectAll.Key, (RawInputModifiers)selectAll.KeyModifiers, PhysicalKey.None, null);
        HeadlessTestHelpers.Settle();
        Assert.That(keys.All(k => ((GraphEditorKeyFrameViewModel)k.DataContext!).IsSelected.Value), Is.True);
        await recorder.HoldAsync(0.2);
    }

    public async Task GraphActionAsync(string action, HeadlessVideoRecorder recorder)
    {
        GraphEditorView view = Window.GetVisualDescendants().OfType<GraphEditorView>().Single(v => v.IsEffectivelyVisible);
        Button button = view.GetVisualDescendants().OfType<Button>().Single(b => Equals(b.Tag, action));
        if (!button.IsEnabled) throw new InvalidOperationException($"Graph action {action} is disabled.");
        await ClickAsync(button, recorder);
    }

    public async Task ShowTransformAsync(Guid owner, HeadlessVideoRecorder recorder)
    {
        // The panel shows the position, scale and rotation as fields. A transform stacked on these has a row that opens.
        if (ShowsFieldOf(owner)) return;
        ObjectRow row = Window.GetVisualDescendants().OfType<ObjectRow>()
            .Single(v => v.IsEffectivelyVisible && v.DataContext is TransformEditorViewModel model && model.Value.Value?.Id.Value == owner);
        await ClickAsync(row.FindControl<ToggleButton>("reorderHandle")!, recorder);
        HeadlessTestHelpers.Render(2);
        if (!ShowsFieldOf(owner)) throw new InvalidOperationException("Clicking the transform's row did not open it.");
    }

    public async Task ShowTimelineAsync(HeadlessVideoRecorder recorder)
    {
        _graphCameraTarget = null;
        if (!Timeline.IsSelected.Value)
        {
            ToolTabStripItem tab = Window.GetVisualDescendants().OfType<ToolTabStripItem>()
                .Single(t => t.DataContext is BeutlToolDockable dock && dock.ToolContext == Timeline);
            Border title = tab.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_TabTitleHost");
            await ClickAsync(title, recorder);
        }
        HeadlessTestHelpers.Render(2);
        // The graph editor shares the timeline's zoom, so after fitting a curve the timeline opens zoomed in.
        // Zoom it back out where the viewer sees it.
        if (Timeline.Options.Value.Scale > 0.86f) await ZoomTimelineOutAsync(recorder);
    }

    // Command-scrolls on the timeline's ruler back to the overview zoom, ending with the scene's start on the left edge.
    private async Task ZoomTimelineOutAsync(HeadlessVideoRecorder recorder)
    {
        TimelineTabView view = Window.GetVisualDescendants().OfType<TimelineTabView>().Single(v => v.IsEffectivelyVisible);
        Border ruler = view.FindControl<Border>("RulerBar")!;
        ScrollViewer scroll = view.FindControl<ScrollViewer>("ContentScroll")!;
        double ratio = 0.85 / Timeline.Options.Value.Scale;
        // Zooming keeps the time under the pointer in place. From this point the scene's start reaches the left edge
        // just as the zoom ends; nearer the edge the start stays pinned there. Stay clear of the start marker's grip.
        double x = Math.Clamp(Math.Max(scroll.Offset.X * ratio / (1 - ratio), 48), 1, ruler.Bounds.Width - 4);
        await PointAtAsync(ruler, recorder, new Point(x, 22));
        RawInputModifiers command = KeyGestureHelper.GetCommandModifier() == KeyModifiers.Meta
            ? RawInputModifiers.Meta : RawInputModifiers.Control;
        await WheelSmoothlyAsync(new Avalonia.Vector(0, Math.Log(ratio, 1.2)), 0.8, recorder, command);
        HeadlessTestHelpers.Render(2);
        // A plain wheel scrolls the timeline sideways.
        if (scroll.Offset.X > 0.5)
            await WheelSmoothlyAsync(new Avalonia.Vector(0, scroll.Offset.X / WheelPixels), ScrollSeconds(scroll.Offset.X), recorder);
        Assert.That(Timeline.Options.Value.Scale, Is.EqualTo(0.85f).Within(0.0005f));
        Assert.That(scroll.Offset.X, Is.LessThan(0.5), "The zoomed-out timeline must start at the scene's start.");
    }

    public void ClearSelection()
    {
        _focusCamera = false;
        ((IEditorSelection)_editor.GetService(typeof(IEditorSelection))!).Select(null);
        Timeline.ClearSelected();
    }

    private void MovePointer(Point point)
    {
        _pointer = point;
    }
}
