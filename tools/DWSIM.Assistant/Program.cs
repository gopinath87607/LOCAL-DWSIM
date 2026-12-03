using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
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
    ContentRootPath = AppContext.BaseDirectory
});
builder.WebHost.UseUrls(url);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNameCaseInsensitive = true;
});
builder.Services.AddSingleton<AssistantRuntime>();

var app = builder.Build();
var runtime = app.Services.GetRequiredService<AssistantRuntime>();

// The launcher passes ?token=... when opening the assistant; the bridge wants that token on every call.
app.Use(async (context, next) =>
{
    if (context.Request.Query.TryGetValue("token", out var token) &&
        !string.IsNullOrWhiteSpace(token))
    {
        runtime.SetBridgeToken(token);
    }
    await next();
});

app.MapGet("/", () => Results.Ok(new
{
    name = "LOCAL-DWSIM Assistant API",
    status = "running",
    ui = "Use the built-in Assistant panel inside LOCAL-DWSIM."
}));

app.MapGet("/api/ask", async (CancellationToken ct) =>
{
    var ask = await runtime.GetPendingAskAsync(ct);
    return Results.Ok(new { ask });
});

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
    handControl = new
    {
        enabled = runtime.Config.HandControl.Enabled,
        udpHost = runtime.Config.HandControl.UdpHost,
        udpPort = runtime.Config.HandControl.UdpPort,
        apiUrl = runtime.Config.HandControl.ApiUrl
    },
    model3d = new
    {
        enabled = runtime.Config.Model3D.Enabled,
        apiUrl = runtime.Config.Model3D.ApiUrl,
        modelsCount = runtime.Model3D.ListModels().Count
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
    handControl = runtime.Config.HandControl,
    model3d = new
    {
        enabled = runtime.Config.Model3D.Enabled,
        apiUrl = runtime.Config.Model3D.ApiUrl,
        apiKey = "",
        apiKeyEnv = runtime.Config.Model3D.ApiKeyEnv,
        modelsDirectory = runtime.Config.Model3D.ModelsDirectory,
        hasKey = !string.IsNullOrWhiteSpace(runtime.Config.Model3D.ApiKey) ||
                 (!string.IsNullOrWhiteSpace(runtime.Config.Model3D.ApiKeyEnv) &&
                  !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(runtime.Config.Model3D.ApiKeyEnv)))
    },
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

// ── 3D Model Creator & Hand-Gesture APIs ──────────────────────────────────────────────────

app.MapGet("/api/3d/health", async (CancellationToken ct) =>
{
    var (ok, detail) = await runtime.Model3D.ProbeHealthAsync(ct);
    return Results.Ok(new { ok, apiUrl = runtime.Config.Model3D.ApiUrl, detail });
});

app.MapGet("/api/3d/models", () =>
{
    var models = runtime.Model3D.ListModels();
    return Results.Ok(new
    {
        directory = runtime.Model3D.UserModelsDirectory,
        models
    });
});

app.MapPost("/api/3d/generate", async (Generate3DRequest request, CancellationToken ct) =>
{
    var (ok, entry, error) = await runtime.Model3D.GenerateAsync(request.Category, request.Prompt, ct);
    return ok
        ? Results.Ok(new { ok = true, model = entry })
        : Results.Json(new { ok = false, error }, statusCode: 502);
});

app.MapPost("/api/hand/gesture", async (HttpContext context) =>
{
    using var reader = new StreamReader(context.Request.Body, Encoding.UTF8);
    var raw = await reader.ReadToEndAsync(context.RequestAborted);
    if (string.IsNullOrWhiteSpace(raw))
        return Results.BadRequest(new { error = "JSON gesture payload is required" });

    var host = runtime.Config.HandControl.UdpHost;
    var port = runtime.Config.HandControl.UdpPort;
    var bytes = Encoding.UTF8.GetBytes(raw);
    using var udp = new UdpClient();
    await udp.SendAsync(bytes, bytes.Length, host, port);
    return Results.Ok(new { ok = true, target = $"{host}:{port}" });
});

app.MapPost("/api/hand/test", async (CancellationToken ct) =>
{
    var hc = runtime.Config.HandControl;
    var host = string.IsNullOrWhiteSpace(hc.UdpHost) ? "127.0.0.1" : hc.UdpHost;
    var port = hc.UdpPort > 0 ? hc.UdpPort : 5836;
    var msg = JsonSerializer.Serialize(new { type = "status", message = "Hand API bridge OK", hands = 0 });
    var bytes = Encoding.UTF8.GetBytes(msg);
    using var udp = new UdpClient();
    await udp.SendAsync(bytes, bytes.Length, host, port);
    return Results.Ok(new { ok = true, target = $"udp://{host}:{port}", detail = "Sent status ping to 3D Flow bridge" });
});

static async Task<(bool Ok, string Detail)> ProbeLlmProfileAsync(ProviderProfile profile, CancellationToken ct)
{
    if (profile == null || string.IsNullOrWhiteSpace(profile.BaseUrl))
        return (false, "No base URL configured");

    var baseUrl = profile.BaseUrl.Trim().TrimEnd('/');
    var apiKey = !string.IsNullOrWhiteSpace(profile.ApiKey)
        ? profile.ApiKey
        : (!string.IsNullOrWhiteSpace(profile.ApiKeyEnv) ? Environment.GetEnvironmentVariable(profile.ApiKeyEnv) : null);

    var probeUrl = string.Equals(profile.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase)
        ? (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseUrl + "/models" : baseUrl + "/v1/models")
        : (baseUrl.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? baseUrl + "/models" : baseUrl + "/v1/models");

    try
    {
        using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(4) };
        using var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, probeUrl);
        if (!string.IsNullOrWhiteSpace(apiKey))
        {
            if (string.Equals(profile.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase))
            {
                req.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                req.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            }
            else
            {
                req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
            }
        }
        using var resp = await http.SendAsync(req, ct);
        var code = (int)resp.StatusCode;
        // 200 OK = endpoint answered models list; 401/403/404/405 on cloud/Anthropic endpoints still proves live HTTPS reachability
        if (resp.IsSuccessStatusCode)
            return (true, $"Online ({profile.Protocol}) · {profile.Model}");
        if (code == 401 || code == 403)
            return (!string.IsNullOrWhiteSpace(apiKey), $"Reachable (HTTP {code} · verify API key)");
        if (code == 404 || code == 405)
            return (true, $"Online ({profile.Protocol}) · {profile.Model}");
        return (false, $"HTTP {code}");
    }
    catch (Exception ex)
    {
        return (false, ex.InnerException?.Message ?? ex.Message);
    }
}

static (bool Ok, string Detail, string PythonPath, string ScriptPath, bool CameraPresent) ProbeHandLocal(HandControlSettings hc)
{
    var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    var pyCandidates = new[]
    {
        hc.PythonPath,
        Path.Combine(home, ".dwsim-hand-env", "bin", "python3"),
        Path.Combine(home, "hand_env", "bin", "python3")
    };
    var py = pyCandidates.FirstOrDefault(p => !string.IsNullOrWhiteSpace(p) && File.Exists(p)) ?? "";

    var scriptCandidates = new List<string>();
    if (!string.IsNullOrWhiteSpace(hc.ScriptPath)) scriptCandidates.Add(hc.ScriptPath);
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir != null)
    {
        scriptCandidates.Add(Path.Combine(dir.FullName, "tools", "DWSIM.HandControl", "hand_gesture_server.py"));
        if (File.Exists(Path.Combine(dir.FullName, "DWSIM.slnx"))) break;
        dir = dir.Parent;
    }
    var script = scriptCandidates.FirstOrDefault(File.Exists) ?? "";
    var camDev = $"/dev/video{hc.CameraIndex}";
    var camPresent = !OperatingSystem.IsLinux() || File.Exists(camDev);
    var ok = hc.Enabled && !string.IsNullOrWhiteSpace(script) && !string.IsNullOrWhiteSpace(py);
    var detail = ok
        ? (camPresent ? $"Ready · MediaPipe venv + camera #{hc.CameraIndex} -> udp://{hc.UdpHost}:{hc.UdpPort}"
                      : $"MediaPipe venv ready, camera #{hc.CameraIndex} not attached")
        : (!hc.Enabled ? "Disabled in settings"
                       : string.IsNullOrWhiteSpace(py) ? "MediaPipe venv (~/.dwsim-hand-env) not found" : "hand_gesture_server.py not found");
    return (ok, detail, py, script, camPresent);
}

static ProviderProfile FindActiveProfile(AssistantConfig cfg, string requested = "")
{
    if (!string.IsNullOrWhiteSpace(requested))
    {
        var match = cfg.Profiles.FirstOrDefault(p => string.Equals(p.Name, requested, StringComparison.OrdinalIgnoreCase));
        if (match != null) return match;
    }
    return cfg.Profiles.FirstOrDefault(p => string.Equals(p.Name, cfg.ActiveProfile, StringComparison.OrdinalIgnoreCase))
        ?? cfg.Profiles.FirstOrDefault();
}

app.MapGet("/api/llm/health", async (CancellationToken ct, string profile = "") =>
{
    var target = FindActiveProfile(runtime.Config, profile);
    var (ok, detail) = await ProbeLlmProfileAsync(target, ct);
    return Results.Ok(new
    {
        ok,
        profile = target?.Name ?? "",
        protocol = target?.Protocol ?? "",
        baseUrl = target?.BaseUrl ?? "",
        model = target?.Model ?? "",
        detail
    });
});

app.MapGet("/api/hand/health", () =>
{
    var hc = runtime.Config.HandControl;
    var (ok, detail, py, script, camPresent) = ProbeHandLocal(hc);
    return Results.Ok(new
    {
        ok,
        enabled = hc.Enabled,
        udpTarget = $"udp://{hc.UdpHost}:{hc.UdpPort}",
        apiUrl = hc.ApiUrl,
        cameraIndex = hc.CameraIndex,
        cameraPresent = camPresent,
        pythonPath = py,
        scriptPath = script,
        detail
    });
});

app.MapGet("/api/models/health", async (CancellationToken ct) =>
{
    var active = FindActiveProfile(runtime.Config);
    var llmTask = ProbeLlmProfileAsync(active, ct);
    var sttTask = runtime.Voice.ProbeAsync(runtime.Config.Voice.SttUrl, "/health", ct);
    var ttsTask = runtime.Voice.ProbeAsync(runtime.Config.Voice.TtsUrl, "/health", ct);
    var m3dTask = runtime.Model3D.ProbeHealthAsync(ct);

    await Task.WhenAll(llmTask, sttTask, ttsTask, m3dTask);

    var (llmOk, llmDetail) = llmTask.Result;
    var (sttOk, sttBody) = sttTask.Result;
    var (ttsOk, ttsBody) = ttsTask.Result;
    var (m3dOk, m3dDetail) = m3dTask.Result;
    var (handOk, handDetail, _, _, camPresent) = ProbeHandLocal(runtime.Config.HandControl);

    static string ExtractJsonString(string body, string prop)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String)
                return el.GetString() ?? "";
        }
        catch { }
        return "";
    }

    var sttModelName = sttOk ? ExtractJsonString(sttBody, "stt_model") : "";
    var ttsModelName = ttsOk ? ExtractJsonString(ttsBody, "tts_model") : "";
    var m3dModelName = m3dOk ? ExtractJsonString(m3dDetail, "model") : "";
    var m3dGpuName = m3dOk ? ExtractJsonString(m3dDetail, "gpu") : "";
    var m3dSummary = m3dOk
        ? (!string.IsNullOrWhiteSpace(m3dModelName)
            ? $"{m3dModelName}{(string.IsNullOrWhiteSpace(m3dGpuName) ? "" : " · " + m3dGpuName)} · {runtime.Model3D.ListModels().Count} .glb assets"
            : $"3D API online · {runtime.Model3D.ListModels().Count} .glb assets")
        : m3dDetail;

    if (!string.IsNullOrWhiteSpace(runtime.Config.HandControl.ApiUrl))
    {
        try
        {
            using var hHttp = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(2) };
            using var hResp = await hHttp.GetAsync(runtime.Config.HandControl.ApiUrl.TrimEnd('/') + "/health", ct);
            if (hResp.IsSuccessStatusCode)
            {
                var hBody = await hResp.Content.ReadAsStringAsync(ct);
                var hModel = ExtractJsonString(hBody, "model");
                if (!string.IsNullOrWhiteSpace(hModel))
                {
                    handOk = runtime.Config.HandControl.Enabled;
                    handDetail = $"{hModel} · live -> udp://{runtime.Config.HandControl.UdpHost}:{runtime.Config.HandControl.UdpPort}";
                }
            }
        }
        catch { }
    }

    return Results.Ok(new
    {
        ttt = new
        {
            ok = llmOk,
            name = active?.Name ?? "Not configured",
            model = active?.Model ?? "",
            url = active?.BaseUrl ?? "",
            detail = llmDetail
        },
        stt = new
        {
            ok = runtime.Config.Voice.Enabled && sttOk,
            enabled = runtime.Config.Voice.Enabled,
            url = runtime.Config.Voice.SttUrl,
            detail = sttOk
                ? (string.IsNullOrWhiteSpace(sttModelName) ? "STT server online" : $"{sttModelName} · online")
                : ToolSupport.Truncate(sttBody, 140)
        },
        tts = new
        {
            ok = runtime.Config.Voice.Enabled && ttsOk,
            enabled = runtime.Config.Voice.Enabled,
            url = runtime.Config.Voice.TtsUrl,
            voice = runtime.Config.Voice.TtsVoice,
            detail = ttsOk
                ? (string.IsNullOrWhiteSpace(ttsModelName) ? $"TTS online · voice {runtime.Config.Voice.TtsVoice}" : $"{ttsModelName} · voice {runtime.Config.Voice.TtsVoice}")
                : ToolSupport.Truncate(ttsBody, 140)
        },
        hand = new
        {
            ok = handOk,
            enabled = runtime.Config.HandControl.Enabled,
            url = $"udp://{runtime.Config.HandControl.UdpHost}:{runtime.Config.HandControl.UdpPort}",
            cameraPresent = camPresent,
            detail = handDetail
        },
        model3d = new
        {
            ok = runtime.Config.Model3D.Enabled && m3dOk,
            enabled = runtime.Config.Model3D.Enabled,
            url = runtime.Config.Model3D.ApiUrl,
            modelsCount = runtime.Model3D.ListModels().Count,
            detail = m3dSummary
        }
    });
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

internal sealed class Generate3DRequest
{
    public string Category { get; set; }
    public string Prompt { get; set; }
}
