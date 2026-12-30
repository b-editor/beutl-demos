using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Agents;
using Beutl.Animation;
using Beutl.Animation.Easings;
using Beutl.Controls;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Services;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Graphics.Transformation;
using Beutl.Media;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.Views;
using Dock.Model.Controls;
using Dock.Model.Core;
using Bitmap = Avalonia.Media.Imaging.Bitmap;
using Point = Avalonia.Point;
using Rect = Avalonia.Rect;

namespace Beutl.LandingAssets;

// An agent builds a teaser in the editor, and a person goes on from there. Everything in it is done as in the app: typing, the
// tools of an agent, its cards, and dragging a curve. It runs once in each language for the shapes of the app, and once more for
// what the preview shows, which is a film on the page.
internal sealed class AgentFilm
{
    private const int FrameRate = 30;
    // The page draws what is between two frames of the shapes itself.
    private const int FramesPerShapes = 2;
    // The agent takes longer than the film. The app shows the time, so it runs faster too.
    private const double TimeLapse = 8;
    // Just after "2.0" has landed, with its glitch still on.
    private const double Drop = 8.56;

    private readonly OpenedProject _project;
    private readonly Job _job;
    private readonly CaptureWindow _window;
    private readonly AgentSession _agent;
    private readonly JsonObject _session;
    private readonly IEditorClock _clock;
    private readonly SceneRenderer _renderer;
    private readonly FrameClock _motion;
    private readonly Process? _film;
    private readonly string _shapes;
    private readonly string _pictures;
    private Point? _pointer;
    private double _time;
    private double _turnStart;
    private int _frame;

    private AgentFilm(OpenedProject project, Job job, CaptureWindow window, AgentSession agent, SceneRenderer renderer, FrameClock motion, string pictures)
    {
        (_project, _job, _window, _agent, _renderer, _motion, _pictures) = (project, job, window, agent, renderer, motion, pictures);
        _session = JsonNode.Parse(File.ReadAllText(Path.Combine(job.Assets!, "agent-session.json")))!.AsObject();
        _clock = (IEditorClock)project.Editor.GetService(typeof(IEditorClock))!;
        _shapes = job.Output + "-play";
        if (job.Film)
            _film = FilmRenderer.Encode(job.Output + ".mp4", project.Scene, new Rational(FrameRate), 1);
        else
            Directory.CreateDirectory(_shapes);
    }

    public static async Task RecordAsync(OpenedProject project, Job job)
    {
        using (Stream font = File.OpenRead(Path.Combine(job.Assets!, "fonts/Inter_28pt-Black.ttf")))
            project.Fonts.AddFont(font);
        string home = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(project.File)!, "home")).FullName;
        await using var agent = new AgentSession(project.Projects, project.Editors, home);
        project.Editor.DockHost.ApplyBuiltInLayout(BuiltInDockLayout.Agent);
        using var window = new CaptureWindow(new EditView { DataContext = project.Editor }, job.Width, job.Height);
        await agent.FindTabAsync(window);
        Arrange(project.Editor);
        await window.WaitUntilStableAsync();
        string pictures = job.Output + "-pictures";
        Directory.CreateDirectory(pictures);
        var mark = (Bitmap)window.All<AgentProviderIcon>().First().GetVisualDescendants().OfType<Image>().Single().Source!;
        mark.Save(Path.Combine(pictures, "claude-code.png"));
        AddFile(mark, "claude-code");
        if (!job.Film) await window.SaveAsync(job.Output);
        // The page has a video in this place.
        window.All<BitmapView>().Single().Opacity = 0;

        SvgExport.Reset();
        // What fades in or scrolls in the app takes as long in the recording, however long a frame takes to capture.
        using var motion = new FrameClock(window.Window);
        SceneRenderer renderer = await RenderThread.Dispatcher.InvokeAsync(
            () => ExportRendererFactory.Create(project.Scene, project.Fonts, LandingApp.Instance.Decoders));
        try
        {
            var film = new AgentFilm(project, job, window, agent, renderer, motion, pictures);
            await film.PlayAsync();
            if (film._film is { } ffmpeg)
                await FilmRenderer.FinishAsync(ffmpeg);
            else
                SvgExport.SaveRuns(Path.Combine(film._shapes, "runs.json"));
        }
        finally
        {
            SvgExport.Files.Clear();
            await RenderThread.Dispatcher.InvokeAsync(renderer.Dispose);
        }
    }

    // As a person would arrange it: the agent wide enough for two columns of pictures, and below 550, where the tab gets wide
    // margins. The preview takes no more height than its picture needs, and the timeline has what is left: eight layers.
    private static void Arrange(EditViewModel editor)
    {
        IToolDock agent = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
        IDock others = ((IDock)agent.Owner!).VisibleDockables!.OfType<IProportionalDock>().Single();
        (agent.Proportion, others.Proportion) = (.39, .61);
        editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Player)!.Proportion = .657;
        editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!.Proportion = .343;
        CaptureWindow.Settle();
        editor.FindToolTab<TimelineTabViewModel>()!.FitAll.Execute();
        CaptureWindow.Settle();
    }

    // The page has the pictures in the tab as files, the same for all languages.
    private static void AddFile(Bitmap bitmap, string name)
        => SvgExport.Files.Add(Internals.Property<object>(Internals.Property<object>(bitmap, "PlatformImpl"), "Item"), name);

    private async Task PlayAsync()
    {
        await HoldAsync(.6);
        await TypeAsync("request", 2);
        await HoldAsync(.4);
        await SendAsync();
        await HoldAsync(.5);
        await UseToolAsync("analyze_audio_rhythm", .5);
        await EditAsync("base", .3);
        foreach ((string[] patches, double from) in new[] {
            (new[] { "layers" }, 0.0), (["keyframes"], 2), (["nodes"], 4), (["shaders"], 6), (["drop", "tail"], 8) })
        {
            await EditAsync(patches[0], .15, patches[1..]);
            await SweepAsync(from, from + 2, 1.25);
        }
        await AnswerAsync("built");
        await HoldAsync(1.2);

        await TypeAsync("ask", 1);
        await HoldAsync(.3);
        await SendAsync();
        Seek(Drop);
        await HoldAsync(.4);
        // The agent tries each look in the open editor, takes a picture of it, and takes it back.
        var options = new List<AgentUiOption>();
        foreach (JsonObject look in _session["looks"]!.AsArray().Cast<JsonObject>())
        {
            string id = look["id"]!.GetValue<string>(), picture = Path.Combine(_pictures, id + ".png");
            string tool = _agent.StartTool("apply_edit");
            await _agent.EditAsync(_project.Editor, Resolve(look["patch"]!));
            await HoldAsync(.3);
            await SavePictureAsync(picture);
            await _agent.UndoAsync(_project.Editor);
            _agent.EndTool(tool);
            options.Add(new AgentUiOption(id, Text(id), picture, Action: new AgentUiPromptAction(Text("apply"), string.Format(Text("choose"), Text(id)))));
        }
        await PresentAsync(new AgentUiSurface("looks", Text("looks"), new AgentUiOptionGalleryNode(options)));
        AgentOptionGalleryCard gallery = _window.All<AgentOptionGalleryCard>().Single();
        await gallery.PreviewsLoaded;
        foreach ((Border tile, AgentUiOption option) in gallery.TileViews.Zip(options))
            AddFile((Bitmap)tile.GetVisualDescendants().OfType<Image>().Single(image => image.Source != null).Source!, option.Id);
        await AnswerAsync("options");
        await HoldAsync(.8);

        // Now the person goes on.
        Border chosen = gallery.TileViews.Single(tile => AutomationProperties.GetName(tile) == Text("pixel-glitch"));
        Button apply = chosen.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "OptionApplyButton");
        _pointer = new Point(_window.BoundsOf(apply).Center.X + 60, _job.Height + 10);
        await MoveAsync(_window.BoundsOf(apply).Center, .8);
        await HoldAsync(.3);
        await _agent.ExpectTurnAsync(() => HeadlessTestHelpers.Click(_window.Window, _pointer.Value));
        _turnStart = _time;
        // Out of the way: under the pointer a message shows when it was sent.
        Rect preview = _window.BoundsOf(_window.All<PlayerView>().Single());
        await MoveAsync(new Point(preview.X + 18, preview.Bottom - 130), .5);
        await EditAsync("glitch", .3);
        await SweepAsync(8, 9.2, 1.2);
        Seek(Drop);
        ScaleTransform scale = OpenedProject.Find<ScaleTransform>(Find("Drop / 2.0"));
        var animation = (KeyFrameAnimation<float>)scale.Scale.GetKeyFrameAnimation()!;
        var landing = (SplineEasing)animation.KeyFrames[1].Easing.Value;
        string objectId = scale.Id.Value.ToString(), elementId = Find("Drop / 2.0").Id.Value.ToString();
        await PresentAsync(new AgentUiSurface("tune", Text("tune"), new AgentUiStackNode([
            new AgentUiPropertyEditorNode([new AgentUiPropertyTarget(objectId, "Scale", elementId, Label: "2.0")]),
            new AgentUiEasingNode(Spline: [landing.X1, landing.Y1, landing.X2, landing.Y2], Label: Text("curve"),
                Target: new AgentUiEasingTarget(objectId, "Scale", elementId, KeyFrameIndex: 1)),
        ])));
        await AnswerAsync("done");
        await HoldAsync(.7);

        EasingCurveEditor curve = _window.All<AgentEasingCard>().Single().GetVisualDescendants().OfType<EasingCurveEditor>().Single();
        Rect plot = _window.BoundsOf(curve).Deflate(12);
        await MoveAsync(On(landing.X1, landing.Y1), .7);
        await HoldAsync(.2);
        _window.Window.MouseDown(_pointer.Value, MouseButton.Left);
        await MoveAsync(On(.7, 0), 1.6, RawInputModifiers.LeftMouseButton);
        await HoldAsync(.1);
        _window.Window.MouseUp(_pointer.Value, MouseButton.Left);
        await SweepAsync(8, 9.2, 1.2);
        await HoldAsync(1.2);

        Point On(double x, double y) => new(plot.X + x * plot.Width, plot.Bottom - y * plot.Height);
    }

    private string Text(string name) => _job.Texts![name];

    private async Task TypeAsync(string name, double seconds)
    {
        var composer = _agent.View.FindControl<AgentComposerView>("Composer")!;
        if (!composer.FocusPrompt()) throw new InvalidOperationException("The composer does not take the keyboard.");
        // The caret does not blink while somebody types.
        foreach (TextPresenter presenter in composer.GetVisualDescendants().OfType<TextPresenter>())
            presenter.CaretBlinkInterval = TimeSpan.FromHours(1);
        string text = Text(name);
        int frames = (int)Math.Round(seconds * FrameRate), written = 0;
        for (int frame = 1; frame <= frames; frame++)
        {
            int next = text.Length * frame / frames;
            if (next > written) _window.Window.KeyTextInput(text[written..next]);
            written = next;
            await FrameAsync();
        }
    }

    // The way starts and ends slowly.
    private async Task MoveAsync(Point to, double seconds, RawInputModifiers held = RawInputModifiers.None)
    {
        Point from = _pointer!.Value;
        int frames = (int)Math.Round(seconds * FrameRate);
        for (int frame = 1; frame <= frames; frame++)
        {
            double part = frame / (double)frames;
            _pointer = from + (to - from) * (part * part * (3 - 2 * part));
            _window.Window.MouseMove(_pointer.Value, held);
            await FrameAsync();
        }
    }

    private async Task SendAsync()
    {
        await _agent.SendAsync(_window);
        _turnStart = _time;
    }

    private async Task UseToolAsync(string name, double seconds)
    {
        string tool = _agent.StartTool(name);
        await HoldAsync(seconds);
        _agent.EndTool(tool);
        await HoldAsync(.1);
    }

    private async Task EditAsync(string patch, double seconds, params string[] more)
    {
        string tool = _agent.StartTool("apply_edit");
        await HoldAsync(seconds);
        foreach (string name in (string[])[patch, .. more])
        {
            await _agent.EditAsync(_project.Editor, Resolve(_session[name]!));
            // The agent put some things right after it had looked at all of the teaser. Here it gets them right at once.
            string?[] made = [.. Elements(name).Select(element => element["Name"]?.GetValue<string>())];
            JsonNode[] put = [.. Elements("fix").Where(element => made.Contains(element["@Element"]!.GetValue<string>())).Select(element => element.DeepClone())];
            if (put.Length > 0)
                await _agent.EditAsync(_project.Editor, Resolve(new JsonObject { ["Elements"] = new JsonArray(put) }));
        }
        _agent.EndTool(tool);
        CaptureWindow.Settle();

        IEnumerable<JsonNode> Elements(string name) => _session[name]!["Elements"]!.AsArray().Select(element => element!);
    }

    private async Task PresentAsync(AgentUiSurface surface)
    {
        string tool = _agent.StartTool("present_ui");
        await HoldAsync(.1);
        _agent.EndTool(tool, JsonSerializer.Serialize(new { isSuccess = true, value = new { uiVersion = surface.Version, surface = AgentUiSurfaceCodec.ToJsonElement(surface) } }));
        CaptureWindow.Settle();
    }

    private async Task AnswerAsync(string name)
    {
        _agent.Say(Text(name));
        await HoldAsync(.2);
        await _agent.EndTurnAsync(TimeSpan.FromSeconds((_time - _turnStart) * TimeLapse));
    }

    private void Seek(double seconds) => _clock.Seek(MediaTime.FromSeconds(seconds));

    private async Task SweepAsync(double from, double to, double seconds)
    {
        int frames = (int)Math.Round(seconds * FrameRate);
        for (int frame = 0; frame < frames; frame++)
        {
            Seek(from + (to - from) * frame / frames);
            await FrameAsync();
        }
    }

    private async Task HoldAsync(double seconds)
    {
        for (int frame = (int)Math.Round(seconds * FrameRate); frame > 0; frame--)
            await FrameAsync();
    }

    private async Task FrameAsync()
    {
        if (_film is { } ffmpeg)
        {
            // The tab has to scroll here as well, or the button that the person clicks is out of sight.
            _motion.Advance(TimeSpan.FromSeconds(1.0 / FrameRate));
            CaptureWindow.Settle();
            await FilmRenderer.WriteAsync(ffmpeg, _renderer, _clock.CurrentTime.Value);
        }
        else if (_frame % FramesPerShapes == 0)
        {
            _agent.SetElapsed(TimeSpan.FromSeconds((_time - _turnStart) * TimeLapse));
            _motion.Advance(TimeSpan.FromSeconds((double)FramesPerShapes / FrameRate));
            await _window.WaitUntilDrawnAsync();
            SvgExport.Save((Control)_window.Window.Content!, Path.Combine(_shapes, $"{_frame / FramesPerShapes:0000}.svg"), pictures: false, _pointer);
        }
        _frame++;
        _time += 1.0 / FrameRate;
    }

    private async Task SavePictureAsync(string path)
    {
        MediaTime time = _clock.CurrentTime.Value;
        await RenderThread.Dispatcher.InvokeAsync(() =>
        {
            using Media.Bitmap frame = FilmRenderer.Render(_renderer, time);
            frame.Save(path, Graphics.EncodedImageFormat.Png);
        });
    }

    // Elements are called by their name in this language, and never two of them the same.
    private Element Find(string name) => _project.Scene.Children.Single(element => element.Name.Value == NameOf(name));

    private string NameOf(string name) => _job.Texts!.GetValueOrDefault(name, name);

    // The session goes up to layer 13. Scenes that do not meet share their layers here, so that a low timeline shows nearly
    // all of them. Three small elements lie below its edge, and a free layer before them, so that none of them looks out.
    private static int LayerOf(string name, int layer) => name switch
    {
        "Soundtrack" => 7,
        "Keyframes / Keys" => 9,
        "Keyframes / Playhead" => 10,
        "Nodes / Blue wipe" => 11,
        _ when name.StartsWith("Nodes /") || name.StartsWith("Shaders /") => layer - 6,
        _ => layer,
    };

    // The session names its targets, because they only get an Id when the agent makes them.
    private JsonObject Resolve(JsonNode patch)
    {
        JsonObject resolved = (patch is JsonValue name ? _session[name.GetValue<string>()]! : patch).DeepClone().AsObject();
        Resolve(resolved, null);
        return resolved;
    }

    private void Resolve(JsonNode? node, Element? element)
    {
        if (node is JsonArray array)
            foreach (JsonNode? child in array) Resolve(child, element);
        if (node is not JsonObject item) return;
        if (Take(item, "@Element") is { } target)
        {
            element = Find(target);
            item["Id"] = element.Id.Value.ToString();
        }
        if (Take(item, "@Object") is { } part)
            item["Id"] = element!.Objects.Single(child => child.Name.Value == part).Id.Value.ToString();
        if (item["$type"]?.GetValue<string>() == "[Beutl.ProjectSystem]:Element")
        {
            string name = item["Name"]!.GetValue<string>();
            item["Name"] = NameOf(name);
            item["ZIndex"] = LayerOf(name, item["ZIndex"]!.GetValue<int>());
        }
        // The session is of preview.24, where the space between letters was in pixels. Now it is a part of their size.
        if (item["Spacing"] is JsonValue spacing && spacing.TryGetValue(out double pixels))
        {
            double size = item["Size"]?.GetValue<double>() ?? OpenedProject.Find<Graphics.Shapes.TextBlock>(element!).Size.Value;
            item.Remove("Spacing");
            item["LetterSpacing"] = pixels / size * 100;
        }
        foreach ((string key, JsonNode? child) in item.ToArray())
        {
            if (child is JsonValue value && value.TryGetValue(out string? text) && text == "@SOUND")
                item[key] = new Uri(Path.Combine(_job.Assets!, "agent-teaser-beat.wav")).AbsoluteUri;
            else
                Resolve(child, element);
        }

        static string? Take(JsonObject from, string key)
        {
            if (!from.TryGetPropertyValue(key, out JsonNode? value)) return null;
            from.Remove(key);
            return value!.GetValue<string>();
        }
    }
}
