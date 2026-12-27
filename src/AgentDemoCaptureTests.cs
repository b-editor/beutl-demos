using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.NUnit;
using Avalonia.Interactivity;
using Avalonia.Styling;
using Beutl.Configuration;
using Beutl.Controls.Styling.Themes;
using Beutl.Editor.Components.DockLayoutTab;
using Beutl.Editor.Components.GraphEditorTab.Views;
using Beutl.Editor.Components.TimelineTab.ViewModels;
using Beutl.Editor.Components.TimelineTab.Views;
using Beutl.Extensibility;
using Beutl.Graphics.Rendering;
using Beutl.Media;
using Beutl.Media.Decoding;
using Beutl.Models;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;
using Beutl.ViewModels.Dialogs;
using Beutl.Views;
using Dock.Model.Controls;
using Dock.Model.Core;
using FluentAvalonia.Styling;
using Path = System.IO.Path;

namespace Beutl.HeadlessUITests.Demos;

[TestFixture]
[SetCulture("en-US")]
[SetUICulture("en-US")]
[Explicit("Records the agent walkthrough through Headless and the agent tab; requires a GPU, FFmpeg and Claude Code.")]
public sealed class AgentDemoCaptureTests
{
    private const int FinaleFrames = 14 * 30;
    // The project list shows where the project is, so this has to be a folder without a user name that a person could pick.
    private const string ProjectsFolder = "/Users/Shared/Beutl";
    private const string ProjectsMarker = ProjectsFolder + "/.beutl-demo";

    [AvaloniaTest]
    public async Task Record_agent_workflow()
    {
        Assert.That(Environment.GetEnvironmentVariable("BEUTL_DEMO_CULTURE"), Is.EqualTo("en-US"));
        Assert.That(TestGpu.IsAvailable, Is.True, TestGpu.UnavailableReason);
        await using FileStream marker = CreateProjectsFolder();
        await TestReset.ResetShellAsync();
        using (Stream font = typeof(AgentDemoCaptureTests).Assembly.GetManifestResourceStream("DemoHeroFont.ttf")!)
            TestShell.FontManager.AddFont(font);

        string assets = Environment.GetEnvironmentVariable("BEUTL_DEMO_ASSETS")
            ?? throw new InvalidOperationException("Set BEUTL_DEMO_ASSETS to the assets directory.");
        string parent = Environment.GetEnvironmentVariable("BEUTL_DEMO_OUTPUT_DIR")
            ?? Path.Combine(TestContext.CurrentContext.WorkDirectory, "demo-captures");
        string output = Path.GetFullPath(Path.Combine(parent,
            $"agent-{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}"));
        Directory.CreateDirectory(output);
        TestContext.Progress.WriteLine($"Demo output: {output}");
        bool stillsOnly = Environment.GetEnvironmentVariable("BEUTL_DEMO_STILLS_ONLY") == "1";
        // The whole app is in the recording, with its own title bar.
        DemoCameraSettings camera = await DemoCameraSettings.LoadAsync(Environment.GetEnvironmentVariable("BEUTL_DEMO_CAMERA_SETTINGS")
            ?? throw new InvalidOperationException("Set BEUTL_DEMO_CAMERA_SETTINGS.")) with { TitleBarPath = null, CornerRadius = 12 };
        camera.Validate();

        JsonObject session = JsonNode.Parse(await File.ReadAllTextAsync(Path.Combine(assets, "agent-session.json")))!.AsObject();
        // Claude Code's throwaway home, with the command that the agent tab runs. It never shows, so it can be a folder that other
        // users of this machine can neither guess nor open.
        string agentHome = Directory.CreateTempSubdirectory("beutl-demo-").FullName;

        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        Application.Current.Styles.OfType<FluentAvaloniaTheme>().Single().CustomAccentColor = BeutlDarkBorderTheme.AccentColor;
        GlobalConfiguration configuration = TestShell.Configuration;
        bool pointerLock = configuration.EditorConfig.EnablePointerLockInProperty.Value;
        configuration.EditorConfig.EnablePointerLockInProperty.Value = false;
        configuration.AiAgentConfig.EnableNotificationSound.Value = false;

        DemoEditor? ui = null;
        try
        {
            await using DemoMcpClient mcp = await DemoMcpClient.StartAsync();
            await using DemoAgentEndpoint endpoint = await DemoAgentEndpoint.StartAsync();
            string workingDirectory = Path.Combine(ProjectsFolder, "teaser");
            DemoAgentTab.Configure(configuration.AiAgentConfig, agentHome, workingDirectory,
                Environment.GetEnvironmentVariable("BEUTL_DEMO_CLAUDE") ?? throw new InvalidOperationException("Set BEUTL_DEMO_CLAUDE to the Claude Code binary."),
                Environment.GetEnvironmentVariable("BEUTL_DEMO_CLAUDE_VERSION") ?? throw new InvalidOperationException("Set BEUTL_DEMO_CLAUDE_VERSION."),
                endpoint.Url);
            EditViewModel editor = await CreateProjectAsync(ProjectsFolder, "teaser");
            string soundPath = Path.Combine(workingDirectory, "teaser-beat.wav");
            File.Copy(Path.Combine(assets, "agent-teaser-beat.wav"), soundPath);
            File.Copy(soundPath, Path.Combine(output, "teaser-beat.wav"));
            if (camera.WallpaperPath is { } wallpaper)
            {
                string wallpaperPath = Path.Combine(output, "wallpaper.png");
                File.Copy(wallpaper, wallpaperPath);
                camera = camera with { WallpaperPath = wallpaperPath };
            }

            ui = new DemoEditor(editor, camera.WindowWidth, camera.WindowHeight, camera.RenderScale, showsWholeApp: true)
            {
                TravelScale = 1.7,
                PressDelay = 0.4
            };
            await TestShell.MainViewModel.AgentHostEndpoint.StartAsync();
            DemoAgentTab agent = await DemoAgentTab.FindAsync(editor, ui.Window);
            ArrangeWorkspace(editor, ui);
            using IDisposable propertyList = NarrowPropertyList();
            await ui.SeekAsync(0);
            string originalVideo = Path.Combine(output, "editor-demo.mp4");
            await using var video = new HeadlessVideoRecorder(ui.Window, originalVideo, 30, ui.CapturePointer, !stillsOnly, motionInRealTime: false);
            var workflow = new AgentDemoWorkflow(ui, video, mcp, endpoint, agent, editor, session,
                TestShell.MainViewModel.AgentHostEndpoint.InstanceId, soundPath, workingDirectory, output);
            await workflow.BuildAsync();
            await video.CompleteAsync();
            TestContext.Progress.WriteLine($"Captured {video.FrameCount} frames: {output}");
            if (stillsOnly) return;

            await workflow.AddEndCardAsync();
            await RenderFinaleAsync(editor, Path.Combine(output, "agent-finale.mp4"));
            await File.WriteAllTextAsync(Path.Combine(output, "camera-settings.json"), JsonSerializer.Serialize(camera with
            {
                WallpaperPath = Path.GetFileName(camera.WallpaperPath)
            }, new JsonSerializerOptions { WriteIndented = true }));
            await DemoCameraRenderer.RenderAsync(originalVideo, Path.Combine(output, "editor-demo-camera.mp4"), camera);
        }
        catch
        {
            using var failure = ui?.Window.CaptureRenderedFrame();
            failure?.Save(Path.Combine(output, "failed-step.png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
            throw;
        }
        finally
        {
            configuration.EditorConfig.EnablePointerLockInProperty.Value = pointerLock;
            // The app's view follows view models that outlive this window, so let go of them first.
            if (ui?.Window.Content is MainView shell) shell.DataContext = null;
            ui?.Window.Close();
            await TestReset.ResetShellAsync();
            Directory.Delete(ProjectsFolder, true);
            Directory.Delete(agentHome, true);
        }
    }

    // Returns the folder's marker, held open while the recording runs. A second recording then stops here instead of deleting
    // the project of the first. One that was stopped before its end has let go of it, and what it left is deleted.
    private static FileStream CreateProjectsFolder()
    {
        if (Directory.Exists(ProjectsFolder))
        {
            Assert.That(File.Exists(ProjectsMarker), Is.True, $"{ProjectsFolder} is not the recording's own. Move it away: the recording needs the path.");
            HoldMarker(FileMode.Open).Dispose();
            Directory.Delete(ProjectsFolder, true);
        }
        Directory.CreateDirectory(ProjectsFolder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return HoldMarker(FileMode.CreateNew);

        static FileStream HoldMarker(FileMode mode) => new(ProjectsMarker, mode, FileAccess.ReadWrite, FileShare.None);
    }

    // What the Create New Project dialog does when its Agent dock layout is picked.
    private static async Task<EditViewModel> CreateProjectAsync(string location, string name)
    {
        TestShell.Configuration.VersionControlConfig.EnableForNewProjects.Value = false;
        var dialog = new CreateNewProjectViewModel(TestShell.Project, TestShell.MainViewModel.VersionControl, TestShell.Configuration, location);
        dialog.Name.Value = name;
        dialog.SelectedLayout.Value = dialog.LayoutOptions.Single(option => option.BuiltIn == BuiltInDockLayout.Agent);
        // The dialog looks at the location in the background, and its button waits for that.
        await HeadlessTestHelpers.WaitUntilAsync(() => dialog.CanCreate.Value, TimeSpan.FromSeconds(30), "The project's location was not accepted.");
        await dialog.Create.ExecuteAsync();
        Scene scene = TestShell.Project.CurrentProject.Value!.Items.OfType<Scene>().Single();
        TestShell.Editor.ActivateTabItem(scene);
        HeadlessTestHelpers.Settle();
        var editor = (EditViewModel)TestShell.Editor.SelectedTabItem.Value!.Context.Value;
        scene.Duration.Value = MediaTime.FromSeconds(10);
        HeadlessTestHelpers.Settle();
        editor.HistoryManager.Commit();
        editor.HistoryManager.Clear();
        return editor;
    }

    // What a person would drag before the recording: the agent wider than its layout starts it, the timeline just as high as the
    // teaser's fourteen rows, its headers down to their reorder handles, and the zoom to the whole scene.
    private static void ArrangeWorkspace(EditViewModel editor, DemoEditor ui)
    {
        TimelineTabViewModel timeline = ui.Timeline;
        IToolDock agent = editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Left)!;
        IDock previewAndTimeline = ((IDock)agent.Owner!).VisibleDockables!.OfType<IProportionalDock>().Single();
        // From here an option gallery has two columns.
        agent.Proportion = 0.43;
        previewAndTimeline.Proportion = 0.57;
        editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Player)!.Proportion = 0.5295;
        editor.DockHost.Factory.GetAnchoredDock(DockAnchor.Bottom)!.Proportion = 0.4705;
        timeline.HeaderWidth.Value = TimelineTabView.HeaderMinWidth;
        HeadlessTestHelpers.Render(3);
        timeline.FitAll.Execute();
        // The zoom moves there. The recording starts once it has arrived.
        float scale;
        do
        {
            scale = timeline.Options.Value.Scale;
            FrameClock.SkipMotion(ui.Window);
        } while (timeline.Options.Value.Scale != scale);
    }

    // The graph editor only opens during the recording, with its list of properties as wide as in a wide dock. Narrower, as a
    // person would drag it here, the list leaves the graph's toolbar on one line.
    private static IDisposable NarrowPropertyList() => Control.LoadedEvent.AddClassHandler<GraphEditorTabView>(
        (view, _) => ((Grid)view.Content!).ColumnDefinitions[0].Width = new GridLength(176));

    private static async Task RenderFinaleAsync(EditViewModel editor, string path)
    {
        await using var video = new DemoVideoEncoder(path, 1920, 1080, 30, "bgra");
        FontManager fonts = TestShell.FontManager;
        DecoderRegistry decoders = TestShell.Decoders;
        SceneRenderer renderer = await RenderThread.Dispatcher.InvokeAsync(() => ExportRendererFactory.Create(editor.Scene, fonts, decoders));
        try
        {
            for (int frame = 0; frame < FinaleFrames; frame++)
            {
                int current = frame;
                byte[] pixels = await RenderThread.Dispatcher.InvokeAsync(() =>
                {
                    renderer.Render(renderer.Compositor.EvaluateGraphics(MediaTime.FromFrames(current, new Rational(30))));
                    using Bitmap raw = renderer.Snapshot();
                    using Bitmap bitmap = raw.Convert(BitmapColorType.Bgra8888, colorSpace: BitmapColorSpace.Srgb);
                    return bitmap.GetPixelSpan().ToArray();
                });
                await video.WriteAsync(pixels);
            }
        }
        finally
        {
            await RenderThread.Dispatcher.InvokeAsync(() => renderer.Dispose());
        }
        await video.CompleteAsync();
    }
}
