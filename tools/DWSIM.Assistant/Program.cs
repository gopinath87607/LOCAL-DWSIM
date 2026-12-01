using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DWSIM.Assistant;
using DWSIM.Assistant.Providers;
using DWSIM.Assistant.Tools;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

var url = Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_URL");
if (string.IsNullOrWhiteSpace(url)) url = "http://localhost:5834";

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot")
});
builder.WebHost.UseUrls(url);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});
builder.Services.AddSingleton<AssistantRuntime>();

var app = builder.Build();
var runtime = app.Services.GetRequiredService<AssistantRuntime>();

// The launcher opens /?token=...; the bridge wants that token on every call.
app.Use(async (context, next) =>
{
    if (context.Request.Query.TryGetValue("token", out var token) &&
        !string.IsNullOrWhiteSpace(token))
    {
        runtime.SetBridgeToken(token);
    }
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles();

app.MapGet("/api/status", async (CancellationToken ct) =>
{
    var live = await runtime.GetLiveStatusAsync(ct);
    return Results.Ok(new
{
    version = "1.0.0",
    activeProfile = runtime.Config.ActiveProfile,
    profiles = runtime.Config.Profiles.Select(p => new
    {
        name = p.Name,
        protocol = p.Protocol,
        baseUrl = p.BaseUrl,
        model = p.Model,
        isLocal = p.IsLocal,
        hasKey = !string.IsNullOrWhiteSpace(p.ApiKey) ||
                 (!string.IsNullOrWhiteSpace(p.ApiKeyEnv) &&
                  !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(p.ApiKeyEnv)))
    }),
    mcp = runtime.Tools.McpStatus,
    live,
    voice = new
    {
        enabled = runtime.Config.Voice.Enabled,
        sttUrl = runtime.Config.Voice.SttUrl,
        ttsUrl = runtime.Config.Voice.TtsUrl,
        voice = runtime.Config.Voice.TtsVoice
    },
    tools = runtime.Tools.DescribeTools()
});
});

app.MapGet("/api/config", () => Results.Ok(new
{
    activeProfile = runtime.Config.ActiveProfile,
    profiles = runtime.Config.Profiles.Select(p => new
    {
        name = p.Name,
        protocol = p.Protocol,
        baseUrl = p.BaseUrl,
        model = p.Model,
        apiKey = "",
        apiKeyEnv = p.ApiKeyEnv,
        maxTokens = p.MaxTokens,
        isLocal = p.IsLocal,
        hasKey = !string.IsNullOrWhiteSpace(p.ApiKey) ||
                 (!string.IsNullOrWhiteSpace(p.ApiKeyEnv) &&
                  !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(p.ApiKeyEnv)))
    }),
    voice = runtime.Config.Voice,
    mcp = runtime.Config.Mcp,
    bridge = runtime.Config.Bridge,
    systemPrompt = runtime.Config.SystemPrompt,
    useTools = runtime.Config.UseTools,
    maxToolRounds = runtime.Config.MaxToolRounds,
    configPath = AssistantConfig.ConfigPath
}));

app.MapPost("/api/config", (AssistantConfig updated) =>
{
    runtime.ApplyConfig(updated);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/session", (SessionRequest request) =>
{
    if (!string.IsNullOrWhiteSpace(request.Token)) runtime.SetBridgeToken(request.Token);
    if (!string.IsNullOrWhiteSpace(request.ShellToken))
        runtime.SetShellSession(request.ShellUrl, request.ShellToken);
    return Results.Ok(new { ok = true });
});

app.MapGet("/api/tools", () => Results.Ok(runtime.Tools.DescribeTools()));

// Local diagnostic for the live flowsheet bridge: confirms the panel handed the server a token
// and that the routes the live_* tools call actually answer. Never returns the token itself.
app.MapGet("/api/debug/bridge", async (CancellationToken ct) =>
{
    var (ok, body) = await runtime.Tools.Bridge.GetAsync("/api/summary", ct);
    var (uiOk, uiBody) = await runtime.Tools.Bridge.GetAsync("/api/ui-context", ct);
    var (sectionOk, sectionBody) = await runtime.Tools.Bridge.GetAsync("/api/section-types", ct);
    return Results.Ok(new
    {
        hasToken = runtime.Tools.Bridge.HasToken,
        summary = new { ok, body = ToolSupport.Truncate(body, 1500) },
        uiContext = new { ok = uiOk, body = ToolSupport.Truncate(uiBody, 1500) },
        sectionTypes = new { ok = sectionOk, body = ToolSupport.Truncate(sectionBody, 3000) }
    });
});

app.MapPost("/api/chat", async (ChatRequest request, HttpContext context) =>
{
    context.Response.ContentType = "text/event-stream";
    context.Response.Headers.CacheControl = "no-cache";
    context.Response.Headers.Connection = "keep-alive";

    try
    {
        await foreach (var streamEvent in runtime.ChatAsync(request, context.RequestAborted))
        {
            object payload = streamEvent switch
            {
                TextDelta text => new { type = "text", text = text.Text },
                ThinkingDelta thinking => new { type = "thinking", text = thinking.Text },
                ToolStarted started => new
                {
                    type = "tool_start",
                    id = started.Call.Id,
                    name = started.Call.Name,
                    arguments = started.Call.ArgumentsJson
                },
                ToolFinished finished => new
                {
                    type = "tool_end",
                    id = finished.Result.Id,
                    name = finished.Result.Name,
                    ok = finished.Result.Ok,
                    content = ToolSupport.Truncate(finished.Result.Content, 4000)
                },
                RunFinished done => new { type = "done", stop = done.StopReason },
                _ => null
            };

            if (payload != null)
                await SseWriter.WriteAsync(context, payload, context.RequestAborted);
        }
    }
    catch (OperationCanceledException)
    {
        // The user closed the panel or pressed Stop.
    }
    catch (Exception ex)
    {
        await SseWriter.WriteAsync(context, new { type = "error", message = ex.Message },
            CancellationToken.None);
    }
    finally
    {
        try
        {
            await SseWriter.WriteAsync(context, new { type = "end" }, CancellationToken.None);
        }
        catch
        {
            // The client is gone; there is nobody to tell.
        }
    }
});

// ── Voice ─────────────────────────────────────────────────────────────────────────────────

app.MapPost("/api/voice/transcribe", async (HttpContext context) =>
{
    if (!context.Request.HasFormContentType)
        return Results.BadRequest(new { error = "multipart/form-data is required" });

    var form = await context.Request.ReadFormAsync(context.RequestAborted);
    var file = form.Files.GetFile("file") ?? form.Files.FirstOrDefault();
    if (file == null) return Results.BadRequest(new { error = "no audio file was uploaded" });

    await using var stream = file.OpenReadStream();
    var (ok, text, error) = await runtime.Voice.TranscribeAsync(
        stream, file.FileName ?? "speech.wav", context.RequestAborted);
    return ok
        ? Results.Ok(new { text })
        : Results.Json(new { error }, statusCode: 502);
});

app.MapPost("/api/voice/record/start", () =>
{
    var (ok, id, error) = runtime.Voice.StartRecording();
    return ok
        ? Results.Ok(new { id })
        : Results.Json(new { error }, statusCode: 500);
});

app.MapPost("/api/voice/record/stop", async (RecordRequest request, HttpContext context) =>
{
    var (ok, text, error) = await runtime.Voice.StopRecordingAsync(
        request.Id ?? "", context.RequestAborted);
    return ok
        ? Results.Ok(new { text })
        : Results.Json(new { error }, statusCode: 502);
});

app.MapPost("/api/voice/record/cancel", (RecordRequest request) =>
{
    if (!string.IsNullOrWhiteSpace(request.Id)) runtime.Voice.CancelRecording(request.Id);
    return Results.Ok(new { ok = true });
});

app.MapPost("/api/voice/speak", async (SpeakRequest request, HttpContext context) =>
{
    if (string.IsNullOrWhiteSpace(request.Text))
        return Results.BadRequest(new { error = "text is required" });

    var (ok, audio, contentType, error) = await runtime.Voice.SpeakAsync(
        request.Text, context.RequestAborted);
    return ok
        ? Results.File(audio, contentType ?? "audio/wav")
        : Results.Json(new { error }, statusCode: 502);
});

app.MapGet("/api/voice/health", async (HttpContext context) =>
{
    var (ok, body) = await runtime.Voice.ProbeAsync(
        runtime.Config.Voice.TtsUrl, "/health", context.RequestAborted);
    return Results.Ok(new { ok, detail = ToolSupport.Truncate(body, 3000) });
});

app.MapGet("/api/voice/voices", async (HttpContext context) =>
{
    var (live, voices, source) = await runtime.Voice.ListVoicesAsync(context.RequestAborted);
    return Results.Ok(new { live, source, voices });
});

app.MapGet("/api/voices", async (HttpContext context) =>
{
    var (_, body) = await runtime.Voice.ProbeAsync(
        runtime.Config.Voice.TtsUrl, "/voices", context.RequestAborted);
    return Results.Content(body ?? "{}", "application/json");
});

app.Run();

internal static class SseWriter
{
    public static async Task WriteAsync(HttpContext context, object payload, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(payload);
        await context.Response.WriteAsync("data: " + json + "\n\n", ct);
        await context.Response.Body.FlushAsync(ct);
    }
}

internal sealed class RecordRequest
{
    public string Id { get; set; }
}

internal sealed class SpeakRequest
{
    public string Text { get; set; }
}

internal sealed class SessionRequest
{
    public string Token { get; set; }
    public string ShellUrl { get; set; }
    public string ShellToken { get; set; }
}
