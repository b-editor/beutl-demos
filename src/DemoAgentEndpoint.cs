using System.Net;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Beutl.HeadlessUITests.Demos;

// A stand-in for the model API that Claude Code asks what to do next. It replays a recorded session one step at a time;
// the tools that Claude Code then calls are Beutl's own, through the agent tab's MCP server. Nothing leaves this machine.
internal sealed class DemoAgentEndpoint : IAsyncDisposable
{
    private readonly Channel<DemoModelReply> _requests = Channel.CreateUnbounded<DemoModelReply>();
    private readonly WebApplication _app;

    private DemoAgentEndpoint(WebApplication app) => _app = app;

    public string Url => _app.Urls.Single();

    public static async Task<DemoAgentEndpoint> StartAsync()
    {
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0));
        WebApplication app = builder.Build();
        var endpoint = new DemoAgentEndpoint(app);
        app.MapPost("/v1/messages", endpoint.AnswerAsync);
        app.MapPost("/v1/messages/count_tokens", () => Results.Json(new { input_tokens = 1200 }));
        await app.StartAsync();
        return endpoint;
    }

    // Resolves once the agent asks the model what to do next, which it does only after its last tool has returned.
    public ValueTask<DemoModelReply> NextRequestAsync() => _requests.Reader.ReadAsync();

    private async Task AnswerAsync(HttpContext context)
    {
        JsonObject request = (await JsonNode.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted))!.AsObject();
        // The agent tab shows how full the context is, so count what Claude Code really sends, at four characters a token.
        var reply = new DemoModelReply(context.Response, request["model"]?.GetValue<string>() ?? "replay", request.ToJsonString().Length / 4);
        // Only the agent's own turns have tools; a side request, such as naming the session, is not part of the replay.
        if (request["tools"] is not JsonArray { Count: > 0 })
        {
            await reply.EndTurnAsync();
            return;
        }
        _requests.Writer.TryWrite(reply);
        await reply.Completed.WaitAsync(context.RequestAborted);
    }

    public async ValueTask DisposeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await _app.StopAsync(timeout.Token);
        await _app.DisposeAsync();
    }
}

// One streamed model response, written as the recording reaches each part of it.
internal sealed class DemoModelReply(HttpResponse response, string model, int inputTokens)
{
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _started;
    private int _block;

    public Task Completed => _completed.Task;

    public async Task TextAsync(string text)
    {
        await StartAsync();
        await SendAsync("content_block_start", new()
        {
            ["index"] = _block,
            ["content_block"] = new JsonObject { ["type"] = "text", ["text"] = "" }
        });
        await SendAsync("content_block_delta", new()
        {
            ["index"] = _block,
            ["delta"] = new JsonObject { ["type"] = "text_delta", ["text"] = text }
        });
        await SendAsync("content_block_stop", new() { ["index"] = _block });
        _block++;
    }

    public async Task ToolAsync(string name, JsonObject input)
    {
        await StartAsync();
        await SendAsync("content_block_start", new()
        {
            ["index"] = _block,
            ["content_block"] = new JsonObject
            {
                ["type"] = "tool_use",
                ["id"] = $"toolu_replay_{Guid.NewGuid():N}",
                ["name"] = "mcp__beutl__" + name,
                ["input"] = new JsonObject()
            }
        });
        await SendAsync("content_block_delta", new()
        {
            ["index"] = _block,
            ["delta"] = new JsonObject { ["type"] = "input_json_delta", ["partial_json"] = input.ToJsonString() }
        });
        await SendAsync("content_block_stop", new() { ["index"] = _block });
        _block++;
        await FinishAsync("tool_use");
    }

    public async Task EndTurnAsync()
    {
        await StartAsync();
        await FinishAsync("end_turn");
    }

    private async Task StartAsync()
    {
        if (_started) return;
        _started = true;
        response.ContentType = "text/event-stream";
        await SendAsync("message_start", new()
        {
            ["message"] = new JsonObject
            {
                ["id"] = $"msg_replay_{Guid.NewGuid():N}",
                ["type"] = "message",
                ["role"] = "assistant",
                ["model"] = model,
                ["content"] = new JsonArray(),
                ["stop_reason"] = null,
                ["stop_sequence"] = null,
                ["usage"] = new JsonObject { ["input_tokens"] = inputTokens, ["output_tokens"] = 1 }
            }
        });
    }

    private async Task FinishAsync(string reason)
    {
        await SendAsync("message_delta", new()
        {
            ["delta"] = new JsonObject { ["stop_reason"] = reason, ["stop_sequence"] = null },
            ["usage"] = new JsonObject { ["output_tokens"] = 120 }
        });
        await SendAsync("message_stop", []);
        _completed.TrySetResult();
    }

    private async Task SendAsync(string type, JsonObject data)
    {
        data["type"] = type;
        await response.WriteAsync($"event: {type}\ndata: {data.ToJsonString()}\n\n");
        await response.Body.FlushAsync();
    }
}
