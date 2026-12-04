using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.Configuration;
using Beutl.Controls.PropertyEditors;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.HeadlessUITests.Demos;

// The real agent tab. Its own worker runs the real Claude Code, which edits through Beutl's own MCP server; only the model's
// side is a stand-in. Claude Code starts with an empty environment, a throwaway home directory and --bare (which never reads
// the keychain), so no login, user name, account or home path can reach the recording.
internal sealed class DemoAgentTab
{
    private const string ReplayKey = "sk-ant-api03-replay-not-a-real-key-000000000000";
    private readonly AgentTabView _view;
    private readonly AgentTabViewModel _model;
    private readonly Window _window;

    private DemoAgentTab(AgentTabView view, Window window)
    {
        _view = view;
        _model = (AgentTabViewModel)view.DataContext!;
        _window = window;
    }

    public Control Composer => _view.FindControl<AgentComposerView>("Composer")!;

    // Writes the throwaway home and points the agent tab's settings at a stand-in `claude` that becomes the installed one.
    public static void Configure(AiAgentConfig config, string home, string workingDirectory, string claude, string version, string endpoint)
    {
        File.WriteAllText(Path.Combine(home, ".claude.json"), new JsonObject
        {
            ["numStartups"] = 5,
            ["hasCompletedOnboarding"] = true,
            ["lastOnboardingVersion"] = version,
            ["lastReleaseNotesSeen"] = version,
            ["autoUpdates"] = false,
            ["hasSeenAutoDefaultNotice"] = true,
            ["hasSeenAutoDefaultNudge"] = true,
            ["customApiKeyResponses"] = new JsonObject
            {
                ["approved"] = new JsonArray(ReplayKey[^20..]),
                ["rejected"] = new JsonArray()
            },
            ["projects"] = new JsonObject
            {
                [workingDirectory] = new JsonObject
                {
                    ["hasTrustDialogAccepted"] = true,
                    ["hasCompletedProjectOnboarding"] = true
                }
            }
        }.ToJsonString());
        string settings = Path.Combine(home, "settings.json");
        // Beutl's own tools run unasked, so no permission classifier turns up at the stand-in model.
        File.WriteAllText(settings, new JsonObject
        {
            ["permissions"] = new JsonObject { ["allow"] = new JsonArray("mcp__beutl") }
        }.ToJsonString());
        string command = Path.Combine(home, "claude");
        // The stand-in model answers at once, so the first request has to wait for the MCP server: a tool it does not list yet
        // cannot be called.
        File.WriteAllText(command, $$"""
            #!/bin/sh
            exec /usr/bin/env -i HOME='{{home}}' PATH=/usr/bin:/bin:/usr/sbin:/sbin LANG=en_US.UTF-8 \
              ANTHROPIC_BASE_URL='{{endpoint}}' ANTHROPIC_API_KEY='{{ReplayKey}}' \
              CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC=1 DISABLE_AUTOUPDATER=1 DISABLE_TELEMETRY=1 DISABLE_ERROR_REPORTING=1 \
              MCP_CONNECTION_NONBLOCKING=0 \
              '{{claude}}' --bare --settings '{{settings}}' "$@"

            """);
        File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        config.ClaudeCodeExecutablePath.Value = command;
        config.DefaultRuntimeProviderId.Value = "claude";
        // dotnet by its full path: the empty environment has no DOTNET_ROOT for the server's own executable to find it by.
        config.StdioCommand.Value = Environment.GetEnvironmentVariable("BEUTL_DEMO_DOTNET")
            ?? throw new InvalidOperationException("Set BEUTL_DEMO_DOTNET to the dotnet executable.");
        config.StdioArguments.Value = Environment.GetEnvironmentVariable("BEUTL_DEMO_MCP")
            ?? throw new InvalidOperationException("Set BEUTL_DEMO_MCP to the built Beutl.AgentToolkit.Mcp.dll.");
    }

    // Finds the tab that the agent dock layout opened, once it has found Claude Code.
    public static async Task<DemoAgentTab> FindAsync(EditViewModel editor, Window window)
    {
        Assert.That(editor.DockHost.FindToolContext(typeof(AgentTabExtension)), Is.Not.Null, "The agent dock layout must open the agent tab.");
        HeadlessTestHelpers.Render(3);
        var tab = new DemoAgentTab(window.GetVisualDescendants().OfType<AgentTabView>().Single(), window);
        await tab.WaitAsync(() => tab._model is { CanManage: true, SelectedProvider.IsAvailable: true }, "The agent tab did not find Claude Code.");
        AgentProviderChoice provider = tab._model.SelectedProvider!;
        Assert.That(provider.Diagnostic, Is.Null, $"The agent tab reports a problem with {provider.Name} {provider.CliVersion}: {provider.Diagnostic}");
        return tab;
    }

    public void Focus()
    {
        Assert.That(((AgentComposerView)Composer).FocusPrompt(), Is.True, "The composer must take the keyboard.");
        HeadlessTestHelpers.Render();
    }

    public async Task TypeAsync(string text, HeadlessVideoRecorder recorder, double charactersPerSecond)
    {
        Focus();
        double typed = 0;
        int written = 0;
        while (written < text.Length)
        {
            typed += charactersPerSecond / recorder.FrameRate;
            int next = Math.Min(text.Length, (int)typed);
            if (next > written)
            {
                _window.KeyTextInput(text[written..next]);
                written = next;
            }
            await recorder.FrameAsync();
        }
        Assert.That(_model.Prompt, Is.EqualTo(text), "The composer must hold what was typed.");
    }

    public void Send()
    {
        Assert.That(_model.CanSend, Is.True, "The message must be ready to send.");
        _window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        _window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    }

    // Resolves once the agent asks the model what to do next, which it does only after its last tool has returned.
    public async Task<DemoModelReply> WaitForRequestAsync(DemoAgentEndpoint endpoint)
    {
        DemoModelReply? request = null;
        await WaitAsync(() => endpoint.TryTakeRequest(out request), "Claude Code did not ask the model what to do next.");
        return request!;
    }

    // The timeline folds consecutive tools that are done into one row.
    private AgentToolItem[] Tools => [.. _model.Timeline.SelectMany(item => item switch
    {
        AgentToolItem tool => [tool],
        AgentToolGroupItem group => group.Tools,
        _ => Enumerable.Empty<AgentToolItem>()
    })];

    // The tab hears of a tool's result apart from the model's next request. Wait until it shows every tool as done.
    public async Task WaitForToolsAsync(int count)
    {
        await WaitAsync(() => Tools is var tools && tools.Length >= count && !tools.Any(tool => tool.IsInProgress),
            $"The agent tab never showed {count} finished tools.");
        AssertNoFailures();
    }

    public Task WaitForReplyAsync(string text) => WaitAsync(
        () => _model.Timeline.OfType<AgentAssistantItem>().LastOrDefault()?.Text == text, $"The agent tab never showed the reply '{text}'.");

    // Presses the Apply button of an option that the agent presented.
    public async Task ApplyOptionAsync(string title, DemoEditor ui, HeadlessVideoRecorder recorder)
    {
        Border tile = (await FindOptionsAsync()).TileViews.Single(tile => AutomationProperties.GetName(tile) == title);
        Button apply = tile.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "OptionApplyButton");
        await ui.ClickAsync(apply, recorder);
        Assert.That(tile.Classes, Does.Contain(AgentOptionGalleryCard.ChosenClass), $"Apply must choose {title}.");
    }

    // The gallery of the last card, once it has loaded the pictures of its options.
    public async Task<AgentOptionGalleryCard> FindOptionsAsync()
    {
        AgentOptionGalleryCard gallery = await FindCardAsync<AgentOptionGalleryCard>();
        await gallery.PreviewsLoaded;
        HeadlessTestHelpers.Settle();
        Assert.That(gallery.PlaceholderStates, Is.All.False, "Every option must show its picture.");
        return gallery;
    }

    // Drags a control point of the last card's easing curve, in the curve's own coordinates from 0 to 1.
    public async Task DragCurveAsync(Point from, Point to, double seconds, DemoEditor ui, HeadlessVideoRecorder recorder)
    {
        AgentEasingCard card = await FindCardAsync<AgentEasingCard>();
        Assert.That(card.Live, Is.Not.Null, "The card must edit the keyframe itself.");
        EasingCurveEditor curve = card.GetVisualDescendants().OfType<EasingCurveEditor>().Single();
        Rect plot = new Rect(curve.Bounds.Size).Deflate(12);
        await ui.DragAsync(curve, Local(from), Local(to), seconds, recorder);

        Point Local(Point point) => new(plot.X + point.X * plot.Width, plot.Bottom - point.Y * plot.Height);
    }

    public async Task OpenGraphEditorAsync(DemoEditor ui, HeadlessVideoRecorder recorder)
    {
        AgentEasingCard card = await FindCardAsync<AgentEasingCard>();
        await ui.ClickAsync(card.GetVisualDescendants().OfType<Button>().Single(button => button.Name == "EasingGraphEditorButton"), recorder);
    }

    private async Task<T> FindCardAsync<T>() where T : Control
    {
        T? card = null;
        await WaitAsync(() =>
        {
            HeadlessTestHelpers.Render();
            return (card = _view.GetVisualDescendants().OfType<T>().LastOrDefault(card => card.IsEffectivelyVisible)) is not null;
        }, $"The agent tab never showed a {typeof(T).Name}.");
        return card!;
    }

    public Task WaitForTurnEndAsync() => WaitAsync(() => !_model.IsRunning, "The agent's turn did not end.");

    public void AssertNoFailures()
    {
        AgentToolItem[] failed = [.. Tools.Where(tool => tool.IsFailed)];
        Assert.That(failed, Is.Empty, string.Join("\n", failed.Select(tool => $"{tool.ToolName}: {tool.Input}\n{tool.Output}")));
        Assert.That(_model.Diagnostic?.Issue, Is.Null);
        Assert.That(_model.Timeline.OfType<AgentNoticeItem>().Select(notice => notice.Message), Is.Empty);
    }

    // Takes no frames: the wait for the process is cut out of the recording.
    private async Task WaitAsync(Func<bool> condition, string message)
    {
        try
        {
            await HeadlessTestHelpers.WaitUntilAsync(condition, TimeSpan.FromMinutes(2), message);
        }
        catch (TimeoutException ex)
        {
            string state = string.Join("\n", Tools.Select(tool => $"{tool.ToolName}: {tool.Status}\n  {Shorten(tool.Input)}\n  {Shorten(tool.Output)}")
                .Concat(_model.Timeline.OfType<AgentAssistantItem>().Select(reply => $"Reply: {reply.Text}"))
                .Concat(_model.Timeline.OfType<AgentNoticeItem>().Select(notice => $"Notice: {notice.Message}")));
            throw new TimeoutException($"{message} Running: {_model.IsRunning}, diagnostic: {_model.Diagnostic?.Issue}. It shows:\n{state}", ex);
        }

        static string Shorten(string? text) => text is { Length: > 600 } ? text[..600] + "..." : text ?? "";
    }
}
