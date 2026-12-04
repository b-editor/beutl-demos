using System.Text.Json;
using System.Text.Json.Nodes;
using Beutl.Animation;
using Beutl.Graphics;
using Beutl.Graphics.Effects;
using Beutl.Graphics.Transformation;
using Beutl.ProjectSystem;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests.Demos;

// The real Claude Code in the real agent tab, replaying the edits an agent made to build the teaser: the model's side comes
// from a stand-in, and every tool call really goes through the tab's worker, the CLI and Beutl's MCP server into the open
// editor. The last part is a person taking over with real pointer input.
internal sealed class AgentDemoWorkflow(
    DemoEditor ui, HeadlessVideoRecorder video, DemoMcpClient mcp, DemoAgentEndpoint endpoint, DemoAgentTab agent,
    EditViewModel editor, JsonObject session, string instanceId, string soundPath, string reviewDirectory, string output)
{
    private const string ReplayBadge = "Replay of agent edits \u00b7 sped up";
    private const string GenerativeUiCaption = "caption|Generative UI. It builds the controls you need.";
    private const string Caption = "caption|Still a normal project. Every keyframe is yours.";
    // Two frames after "2.0" lands, with its glitch still on.
    private const double DropTime = 8.56;
    private const string TitleTwo = "Drop / 2.0";
    private const double CharactersPerSecond = 18;
    // The camera gets there before the next thing happens, so there is one thing to follow at a time.
    private const double CameraSeconds = 1.2;
    private readonly List<object> _steps = [];
    private readonly string _sceneId = editor.Scene.Id.Value.ToString();
    private readonly System.Diagnostics.Stopwatch _elapsed = System.Diagnostics.Stopwatch.StartNew();
    private int _tools;

    public async Task BuildAsync()
    {
        ui.HideCursor();

        Shot("S1 empty editor");
        agent.Focus();
        await video.CheckpointAsync("s1-empty");
        await video.HoldAsync(2.0);

        Shot("S2 type the request");
        ui.FrameOn(agent.Composer, 1.9);
        await video.HoldAsync(CameraSeconds);
        await agent.TypeAsync(session["firstPrompt"]!.GetValue<string>(), video, CharactersPerSecond);
        await video.CheckpointAsync("s2-prompt");
        await video.HoldAsync(1.2);
        ui.Badge = ReplayBadge;
        agent.Send();

        Shot("S3 measure the beat");
        ui.FrameOverview();
        DemoModelReply reply = await NextAsync();
        await video.HoldAsync(CameraSeconds);
        reply = await CallAsync(reply, "analyze_audio_rhythm", new() { ["path"] = soundPath }, 0.8);
        await video.HoldAsync(0.6);
        reply = await CallAsync(reply, "apply_edit", Edit("base"), 0.3);
        await ShowEditAsync();
        await video.HoldAsync(1.0);

        Shot("S4 the timeline fills");
        foreach ((string patch, double start) in new[]
        {
            ("layers", 0.0), ("keyframes", 2.0), ("nodes", 4.0), ("shaders", 6.0), ("drop", 8.0)
        })
        {
            reply = await CallAsync(reply, "apply_edit", Edit(patch), 0.15);
            await ShowEditAsync();
            // The new clips first, then what they do.
            await video.HoldAsync(0.5);
            await ui.SweepAsync(video, start, start + 2, 2);
        }
        await video.HoldAsync(0.5);
        await video.CheckpointAsync("s4-timeline");

        Shot("S5 review its own render");
        ui.FrameOn(new DemoCameraTarget(0.58, 0.36), 1.5);
        double[] times = [0.75, 2.2, 3.7, 5.55, 7.3, 9.7];
        reply = await CallAsync(reply, "render_storyboard", new()
        {
            ["sceneId"] = _sceneId,
            ["outputDirectory"] = System.IO.Path.Combine(reviewDirectory, "storyboard"),
            ["timeSeconds"] = new JsonArray(times.Select(time => (JsonNode)time).ToArray()),
            ["confirmOverwrite"] = true,
            // The agent looks at its own render, and the tab shows what it sees.
            ["returnImageContent"] = true
        }, 0.8);
        await video.HoldAsync(2.0);
        await video.CheckpointAsync("s5-storyboard");
        await ui.SeekAsync(3.7);
        await SayAsync(reply, "The keys are scattered. Their rotation also turns their offsets.");
        await video.HoldAsync(0.5);
        await video.CheckpointAsync("s5-before");
        await video.HoldAsync(3.3);
        reply = await CallAsync(reply, "apply_edit", Edit("fix"), 0.5);
        await ShowEditAsync();
        await video.HoldAsync(0.8);
        reply = await CallAsync(reply, "apply_edit", Edit("tail"), 0.3);
        await ShowEditAsync();
        await ui.SeekAsync(3.7);
        await EndTurnAsync(reply, "Fixed. The keys sit on the line now.");
        await video.HoldAsync(0.6);
        await video.CheckpointAsync("s5-after");
        await video.HoldAsync(1.6);

        Shot("S6 ask for options");
        ui.FrameOn(new DemoCameraTarget(0.58, 0.62), 1.3);
        await video.HoldAsync(CameraSeconds);
        await agent.TypeAsync(session["secondPrompt"]!.GetValue<string>(), video, CharactersPerSecond);
        await video.HoldAsync(1.2);
        agent.Send();
        ui.FrameOn(new DemoCameraTarget(0.58, 0.5), 1.3);
        reply = await NextAsync();
        await video.HoldAsync(CameraSeconds);
        reply = await CallAsync(reply, "get_effect_recipe", new() { ["name"] = "digital-glitch" }, 0.4);
        // The agent tries each look in the open editor, keeps a picture of it and takes it back.
        var options = new JsonArray();
        foreach (JsonObject look in session["looks"]!.AsArray().Cast<JsonObject>())
        {
            string id = look["id"]!.GetValue<string>(), title = look["title"]!.GetValue<string>();
            string picture = System.IO.Path.Combine(reviewDirectory, "looks", id + ".png");
            reply = await CallAsync(reply, "apply_edit", Edit(look["patch"]!), 0);
            await ui.SeekAsync(DropTime);
            await video.HoldAsync(0.9);
            reply = await CallAsync(reply, "render_still", new()
            {
                ["sceneId"] = _sceneId,
                ["outputPath"] = picture,
                ["timeSeconds"] = DropTime,
                ["renderScale"] = 0.5
            }, 0);
            reply = await CallAsync(reply, "undo", new() { ["sceneId"] = _sceneId }, 0);
            options.Add(new JsonObject
            {
                ["id"] = id, ["title"] = title, ["image"] = picture,
                ["action"] = new JsonObject { ["type"] = "sendPrompt", ["label"] = "Apply", ["prompt"] = $"{title}. Apply it." }
            });
        }
        await ui.SeekAsync(DropTime);
        reply = await CallAsync(reply, "present_ui", new()
        {
            ["title"] = "How should it hit?",
            ["body"] = new JsonObject { ["kind"] = "optionGallery", ["options"] = options }
        }, 0);
        await agent.FindOptionsAsync();
        ui.Overlay = GenerativeUiCaption;
        await EndTurnAsync(reply, "Four ways to hit it. Pick one.");
        await video.HoldAsync(1.2);
        await video.CheckpointAsync(DemoAgentOverlay.Poster);
        await video.HoldAsync(2.6);

        Shot("S7 pick one");
        ui.RevealCursor(0.62, 0.72);
        await video.HoldAsync(0.7);
        await agent.ApplyOptionAsync("Pixel glitch", ui, video);
        reply = await NextAsync();
        await video.HoldAsync(1.2);
        reply = await CallAsync(reply, "apply_edit", Edit("glitch"), 0.4);
        await ShowEditAsync();
        // Play the hit, then go back to it.
        await ui.SweepAsync(video, 8.0, 9.2, 1.2);
        await ui.SeekAsync(DropTime);
        await video.HoldAsync(0.4);
        var two = (Drawable)ui.Element(TitleTwo).Objects[0];
        ScaleTransform scale = ((TransformGroup)two.Transform.Value!).Children.OfType<ScaleTransform>().Single();
        var easing = (KeyFrameAnimation<float>)scale.Scale.GetKeyFrameAnimation()!;
        var landing = (Beutl.Animation.Easings.SplineEasing)easing.KeyFrames[1].Easing.Value;
        reply = await CallAsync(reply, "present_ui", new()
        {
            ["title"] = "Tune the hit",
            ["body"] = new JsonObject
            {
                ["kind"] = "stack",
                ["children"] = new JsonArray(
                    new JsonObject { ["kind"] = "propertyEditor", ["targets"] = new JsonArray(Target(new() { ["label"] = "2.0" })) },
                    new JsonObject
                    {
                        ["kind"] = "easing", ["label"] = "How it lands",
                        ["spline"] = new JsonArray(landing.X1, landing.Y1, landing.X2, landing.Y2),
                        ["target"] = Target(new() { ["keyFrameIndex"] = 1 })
                    })
            }
        }, 0);
        await EndTurnAsync(reply, "Done. Here are its controls.");
        await video.HoldAsync(2.2);
        agent.AssertNoFailures();

        Shot("S8 a person takes over");
        ui.Badge = null;
        Assert.That(landing.X1, Is.EqualTo(0.16f).Within(0.0001));
        await agent.DragCurveAsync(new Avalonia.Point(landing.X1, landing.Y1), new Avalonia.Point(0.7, 0), 3, ui, video);
        await video.HoldAsync(1.0);
        await video.CheckpointAsync("s8-curve");
        ui.FrameOn(new DemoCameraTarget(0.58, 0.62), 1.3);
        await video.HoldAsync(CameraSeconds);
        await agent.OpenGraphEditorAsync(ui, video);
        Assert.That(ui.GraphToolbarWraps, Is.False, "The list of properties must leave the graph's toolbar on one line.");
        ui.Overlay = Caption;
        await video.HoldAsync(0.8);
        await ui.FitGraphAsync(video, movesCamera: false);
        await video.HoldAsync(2.2);
        await video.CheckpointAsync("s8-graph");

        Shot("S9 one undo history");
        ui.Overlay = null;
        ui.FrameOverview();
        await video.HoldAsync(CameraSeconds);
        Assert.That(Landing().X1, Is.EqualTo(0.7f).Within(0.01));
        await PressAsync("keys|⌘ Z", undo: true);
        Assert.That(Landing().X1, Is.EqualTo(0.16f).Within(0.0001), "The first undo must revert the hand edit.");
        await PressAsync("keys|⌘ Z", undo: true);
        // A new text block starts with an empty group of effects.
        Assert.That(two.FilterEffect.Value, Is.InstanceOf<FilterEffectGroup>().With.Property(nameof(FilterEffectGroup.Children)).Empty,
            "The second undo must revert the agent's glitch.");
        await video.CheckpointAsync("s9-undone");
        await PressAsync("keys|⇧ ⌘ Z", undo: false);
        await PressAsync("keys|⇧ ⌘ Z", undo: false);
        Assert.That(two.FilterEffect.Value, Is.InstanceOf<FilterEffectGroup>().With.Property(nameof(FilterEffectGroup.Children)).Not.Empty,
            "Redo must bring the glitch back.");
        ui.Overlay = null;
        await video.HoldAsync(0.6);

        Beutl.Animation.Easings.SplineEasing Landing() => (Beutl.Animation.Easings.SplineEasing)easing.KeyFrames[1].Easing.Value;

        JsonObject Target(JsonObject target)
        {
            target["objectId"] = scale.Id.Value.ToString();
            target["propertyName"] = nameof(ScaleTransform.Scale);
            target["elementId"] = ui.Element(TitleTwo).Id.Value.ToString();
            return target;
        }

        await File.WriteAllTextAsync(System.IO.Path.Combine(output, "workflow.json"), JsonSerializer.Serialize(
            new { Language = "en-US", video.FrameRate, Steps = _steps }, new JsonSerializerOptions { WriteIndented = true }));
    }

    // The end card follows the teaser on the same timeline.
    public async Task AddEndCardAsync()
    {
        editor.Scene.Duration.Value = MediaTime.FromSeconds(14);
        HeadlessTestHelpers.Settle();
        await mcp.EditAsync(_sceneId, Patch("endCard"));
        HeadlessTestHelpers.Settle();
    }

    private async Task PressAsync(string keys, bool undo)
    {
        ui.Overlay = keys;
        await video.HoldAsync(0.4);
        Assert.That(undo ? await editor.UndoAsync() : await editor.RedoAsync(), Is.True);
        HeadlessTestHelpers.Settle();
        await ui.SeekAsync(DropTime);
        await video.HoldAsync(1.4);
        ui.Overlay = null;
        await video.HoldAsync(0.3);
    }

    private async Task<DemoModelReply> NextAsync()
    {
        DemoModelReply reply = await agent.WaitForRequestAsync(endpoint);
        HeadlessTestHelpers.Settle();
        return reply;
    }

    // Has the agent call a tool, shows it at work for as long as given, and returns once the agent asks what to do next.
    private async Task<DemoModelReply> CallAsync(DemoModelReply reply, string tool, JsonObject input, double seconds)
    {
        // The message told the agent which editor and scene it is about.
        input["instanceId"] = instanceId;
        await reply.ToolAsync(tool, input);
        await video.HoldAsync(seconds);
        reply = await NextAsync();
        await agent.WaitForToolsAsync(++_tools);
        return reply;
    }

    private async Task SayAsync(DemoModelReply reply, string text)
    {
        await reply.TextAsync(text);
        await agent.WaitForReplyAsync(text);
    }

    private async Task EndTurnAsync(DemoModelReply reply, string text)
    {
        await SayAsync(reply, text);
        await video.HoldAsync(0.5);
        await reply.EndTurnAsync();
        await agent.WaitForTurnEndAsync();
    }

    // The tool has returned; draw what it changed.
    private async Task ShowEditAsync()
    {
        HeadlessTestHelpers.Settle();
        await ui.SeekAsync(editor.Player.CurrentFrame.Value.ToSeconds());
    }

    private JsonObject Edit(JsonNode patch) => new()
    {
        ["sceneId"] = _sceneId,
        ["schemaVersion"] = "1",
        ["patch"] = Patch(patch),
        ["quiet"] = true
    };

    // A patch of the session, or its name there.
    private JsonObject Patch(JsonNode patch)
    {
        JsonObject resolved = (patch is JsonValue name ? session[name.GetValue<string>()]! : patch).DeepClone().AsObject();
        Resolve(resolved, null);
        return resolved;
    }

    // The session names its targets, because the Ids only exist once the agent has created them.
    private void Resolve(JsonNode? node, Element? element)
    {
        if (node is JsonArray array)
        {
            foreach (JsonNode? item in array) Resolve(item, element);
            return;
        }
        if (node is not JsonObject obj) return;
        if (obj.TryGetPropertyValue("@Element", out JsonNode? elementName))
        {
            obj.Remove("@Element");
            element = ui.Element(elementName!.GetValue<string>());
            obj[nameof(CoreObject.Id)] = element.Id.Value.ToString();
        }
        if (obj.TryGetPropertyValue("@Object", out JsonNode? objectName))
        {
            obj.Remove("@Object");
            string name = objectName!.GetValue<string>();
            obj[nameof(CoreObject.Id)] = element!.Objects.Single(o => o.Name.Value == name).Id.Value.ToString();
        }
        foreach ((string key, JsonNode? child) in obj.ToArray())
        {
            if (child is JsonValue value && value.TryGetValue(out string? text) && text == "@SOUND")
                obj[key] = new Uri(soundPath).AbsoluteUri;
            else
                Resolve(child, element);
        }
    }

    private void Shot(string text)
    {
        TestContext.Progress.WriteLine($"Shot at {video.FrameCount / (double)video.FrameRate:0.0}s, after {_elapsed.Elapsed.TotalSeconds:0}s of recording: {text}");
        ui.Describe(text);
        _steps.Add(new { Frame = video.FrameCount, Action = text });
    }
}
