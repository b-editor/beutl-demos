using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.VisualTree;
using Beutl.AgentHost;
using Beutl.Agents;
using Beutl.AgentToolkit.Sessions;
using Beutl.AgentToolkit.Tools;
using Beutl.Configuration;
using Beutl.Editor;
using Beutl.Editor.Components.AgentTab;
using Beutl.Editor.Components.AgentTab.ViewModels;
using Beutl.Editor.Components.AgentTab.Views;
using Beutl.ProjectSystem;
using Beutl.Services;
using Beutl.Testing.Headless;
using Beutl.ViewModels;

namespace Beutl.LandingAssets;

// The agent tab of an editor, with a script in the place of the model. The tools are the ones an agent has, and what they do is
// in the history as the edits of a turn. No agent, account or network is used.
internal sealed class AgentSession : IAsyncDisposable
{
    private readonly EditorService _editors;
    private readonly IAgentWorkspaceHost? _previous;
    private readonly AgentHostEndpoint _endpoint;
    private readonly AgentRuntimeManager _runtime;
    private readonly BeutlAgentWorkspaceHost _host;
    private readonly ScriptedAgent _agent = new();
    private AgentTabView _view = null!;
    private AgentTabViewModel _model = null!;
    private (object? Activity, TimeSpan Since) _activity;
    private int _tools;

    public AgentSession(ProjectService projects, EditorService editors, string home)
    {
        _editors = editors;
        // The tab only offers an agent that is installed, so there is a file to find.
        string command = Path.Combine(home, "claude");
        File.WriteAllText(command, "#!/bin/sh\n");
        File.SetUnixFileMode(command, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var config = new AiAgentConfig
        {
            StdioCommand = { Value = "unused" },
            ClaudeCodeExecutablePath = { Value = command },
            DefaultRuntimeProviderId = { Value = "claude" },
            EnableNotifications = { Value = false },
            EnableNotificationSound = { Value = false },
        };
        _endpoint = new AgentHostEndpoint(projects, editors, config, home);
        _runtime = new AgentRuntimeManager(_agent, new AgentThreadStore(home), new AgentBinaryLocator(probeVersions: false));
        _host = new BeutlAgentWorkspaceHost(_runtime, _endpoint, config, home);
        _previous = editors.AgentWorkspaceHost;
        editors.AgentWorkspaceHost = _host;
    }

    public AgentTabView View => _view;

    public AgentTabViewModel Model => _model;

    public async Task FindTabAsync(CaptureWindow window)
    {
        _view = window.All<AgentTabView>().Single();
        _model = (AgentTabViewModel)_view.DataContext!;
        await WaitAsync(() => _model is { CanManage: true, SelectedProvider.IsAvailable: true }, "The agent tab found no agent.");
    }

    public static async Task WaitAsync(Func<bool> condition, string message)
    {
        for (var time = Stopwatch.StartNew(); !condition(); await Task.Delay(10))
        {
            if (time.Elapsed > TimeSpan.FromSeconds(60)) throw new TimeoutException(message);
            HeadlessTestHelpers.Settle();
        }
        HeadlessTestHelpers.Settle();
    }

    /// <summary>Sends what is typed. Until EndTurnAsync the agent works.</summary>
    public Task SendAsync(CaptureWindow window) => ExpectTurnAsync(() =>
    {
        if (!_model.CanSend) throw new InvalidOperationException("The message cannot be sent.");
        window.Window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
        window.Window.KeyReleaseQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    });

    public async Task ExpectTurnAsync(Action begin)
    {
        Task<AgentTurnRequest> request = _agent.NextTurnAsync();
        _activity = default;
        begin();
        await WaitAsync(() => request.IsCompleted && _model.IsRunning, "The turn did not start.");
    }

    /// <summary>The app counts the seconds of a turn by the clock, which has nothing to do with the time of the recording.</summary>
    public void SetElapsed(TimeSpan elapsed)
    {
        // The text that shimmers while the agent works does so by the clock, too.
        foreach (AgentShimmerTextBlock text in _view.GetVisualDescendants().OfType<AgentShimmerTextBlock>())
            text.IsLive = false;
        if (!_model.IsRunning) return;
        AgentThreadTimeline timeline = Internals.Field<AgentThreadController>(_model, "_controller").Transcript;
        if (!timeline.Activity.Equals(_activity.Activity))
            _activity = (timeline.Activity, elapsed);
        DateTimeOffset now = DateTimeOffset.UtcNow - TimeSpan.FromMilliseconds(1);
        Internals.SetField(timeline, "_phaseSince", now - (elapsed - _activity.Since));
        foreach (AgentTurnStatsItem stats in timeline.Items.OfType<AgentTurnStatsItem>().Where(stats => stats.IsRunning))
            Internals.SetField(stats, "startedAt", now - elapsed);
        timeline.RefreshLiveStatus();
    }

    public string StartTool(string name, JsonObject? input = null)
    {
        string id = $"tool-{++_tools}";
        AgentTurnRequest turn = _agent.Turn;
        _agent.Emit(new AgentToolCallStarted(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, id, $"mcp__beutl__{name}", "beutl",
            JsonSerializer.SerializeToElement(input ?? [])));
        return id;
    }

    public void EndTool(string id, string? output = null)
    {
        AgentTurnRequest turn = _agent.Turn;
        _agent.Emit(new AgentToolCallCompleted(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, id, AgentToolStatus.Completed,
            output is null ? null : [new AgentToolOutput("text", output)]));
    }

    public void Say(string text)
    {
        AgentTurnRequest turn = _agent.Turn;
        _agent.Emit(new AgentAssistantMessageCompleted(turn.ThreadId, turn.TurnId, DateTimeOffset.UtcNow, text));
    }

    public async Task EndTurnAsync(TimeSpan duration)
    {
        _agent.EndTurn(duration);
        await WaitAsync(() => !_model.IsRunning, "The turn did not end.");
    }

    /// <summary>What the tool apply_edit does.</summary>
    public Task EditAsync(EditViewModel editor, JsonObject patch)
        => RunToolAsync(editor, sessions => Task.FromResult<object>(new EditTools(sessions).ApplyEdit(patch: patch, schemaVersion: "1", quiet: true)));

    /// <summary>What the tool undo does.</summary>
    public Task UndoAsync(EditViewModel editor)
        => RunToolAsync(editor, async sessions => await new HistoryTools(sessions).Undo());

    private async Task RunToolAsync(EditViewModel editor, Func<AgentSessionManager, Task<object>> run)
    {
        AgentTurnRequest turn = _agent.Turn;
        var binding = new EditViewModelLiveBinding(editor);
        await Task.Run(() => _endpoint.TurnHistory.RunRequestAsync(turn.ThreadId, async () =>
        {
            using var origin = HistoryOriginScope.Enter(HistoryOrigin.ForAgentTurn(turn.ThreadId, AgentTurnHistoryTracker.RequestTurn?.Id));
            var sessions = new AgentSessionManager();
            sessions.UseRequestTarget(() => LiveEditingSession.Create(binding, (Beutl.Media.FontManager)editor.GetService(typeof(Beutl.Media.FontManager))!));
            string result = JsonSerializer.Serialize(await run(sessions), JsonSerializerOptions.Web);
            if (JsonNode.Parse(result)?["isSuccess"]?.GetValue<bool>() != true)
                throw new InvalidOperationException(result);
        }));
        CaptureWindow.Settle();
    }

    public async ValueTask DisposeAsync()
    {
        _editors.AgentWorkspaceHost = _previous;
        await _host.ThreadSessions.DisposeAsync();
        await _runtime.DisposeAsync();
        await _endpoint.DisposeAsync();
    }

    // Beutl asks an agent through this, and it answers with what the script says.
    private sealed class ScriptedAgent : IAgentRuntimeBridge
    {
        private TaskCompletionSource<AgentTurnRequest> _began = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource<TimeSpan> _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public event Action<AgentTimelineEvent>? TimelineEventReceived;

        public event Action? NodeStatusChanged { add { } remove { } }

        public Func<AgentPermissionRequest, CancellationToken, Task<AgentPermissionDecision>>? PermissionHandler { get; set; }

        public Func<AgentUserQuestionRequest, CancellationToken, Task<IReadOnlyDictionary<string, string[]>>>? QuestionHandler { get; set; }

        public bool HasNode => true;

        public RuntimeComponents.RuntimeComponentStatus NodeStatus => RuntimeComponents.RuntimeComponentStatus.Idle;

        public AgentTurnRequest Turn { get; private set; } = null!;

        public Task<AgentTurnRequest> NextTurnAsync()
        {
            _began = new(TaskCreationOptions.RunContinuationsAsynchronously);
            return _began.Task;
        }

        public void EndTurn(TimeSpan duration) => _ended.SetResult(duration);

        public void Emit(AgentTimelineEvent entry) => TimelineEventReceived?.Invoke(entry);

        public async Task<AgentTurnSummary> RunTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default)
        {
            Turn = request;
            _ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
            Emit(new AgentTurnStarted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow));
            Emit(new AgentUserMessage(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, request.Text));
            _began.SetResult(request);
            TimeSpan duration = await _ended.Task.WaitAsync(cancellationToken);
            Emit(new AgentTurnCompleted(request.ThreadId, request.TurnId, DateTimeOffset.UtcNow, (long)duration.TotalMilliseconds));
            return new AgentTurnSummary(request.TurnId, AgentTurnStatus.Completed);
        }

        public Task PrepareAsync(bool isAskedFor, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<IReadOnlyList<AgentModelDescriptor>> ListModelsAsync(AgentModelListRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentModelDescriptor>>([]);

        public Task<IReadOnlyList<AgentComposerSuggestion>> ListComposerSuggestionsAsync(AgentComposerSuggestionRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentComposerSuggestion>>([]);

        public Task<IReadOnlyList<AgentUsageLimit>> ReadUsageLimitsAsync(AgentUsageLimitRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<AgentUsageLimit>>([]);

        public Task<string> GenerateTextAsync(AgentTextRequest request, CancellationToken cancellationToken = default) => Task.FromResult("");

        public Task<AgentSessionInfo> OpenSessionAsync(AgentSessionOpenRequest request, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentSessionInfo(request.ExternalSessionId));

        public Task<bool> SteerTurnAsync(AgentTurnRequest request, CancellationToken cancellationToken = default) => Task.FromResult(false);

        public Task<AgentBackgroundStopResult> StopBackgroundTaskAsync(Guid threadId, Guid turnId, string toolCallId, CancellationToken cancellationToken = default)
            => Task.FromResult(AgentBackgroundStopResult.Unsupported);

        public Task<AgentCompactionResult> CompactContextAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default)
            => Task.FromResult(new AgentCompactionResult(AgentCompactionStatus.Unsupported));

        public Task CancelTurnAsync(Guid threadId, Guid turnId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetPermissionModeAsync(Guid threadId, AgentPermissionMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetModelAsync(Guid threadId, string? model, string? reasoningEffort, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task CloseSessionAsync(Guid threadId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
