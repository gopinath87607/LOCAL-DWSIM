using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DWSIM.Assistant.Model3D;
using DWSIM.Assistant.Providers;
using DWSIM.Assistant.Tools;
using DWSIM.Assistant.Voice;

namespace DWSIM.Assistant;

public sealed class ChatRequest
{
    public List<ChatTurn> Messages { get; set; } = new();
    public string Profile { get; set; }
    public string Model { get; set; }
    public bool? UseTools { get; set; }
    /// <summary>Live edit mode: only the tools that change the open DWSIM window are offered.</summary>
    public bool? LiveOnly { get; set; }
}

/// <summary>Owns the configuration, the tool gateway and the chat loop. One instance per server.</summary>
public sealed class AssistantRuntime : IAsyncDisposable
{
    public AssistantConfig Config { get; private set; }
    public ToolGateway Tools { get; }
    public VoiceProxy Voice { get; }
    public Model3DProxy Model3D { get; }

    public AssistantRuntime()
    {
        Config = AssistantConfig.LoadOrCreate();
        Tools = new ToolGateway(Config, new LiveBridgeClient());
        Voice = new VoiceProxy(Config);
        Model3D = new Model3DProxy(Config);

        var envToken = Environment.GetEnvironmentVariable("DWSIM_ASSISTANT_TOKEN");
        if (!string.IsNullOrWhiteSpace(envToken)) Tools.Bridge.SetToken(envToken);

        Tools.StartMcpInBackground();
    }

    public void SetBridgeToken(string token)
    {
        Tools.Bridge.SetToken(token);
    }

    public void SetShellSession(string url, string token)
    {
        Tools.SetShellSession(url, token);
    }

    public void ApplyConfig(AssistantConfig updated)
    {
        updated.Normalize();

        // A blank key in the submitted form means "keep the stored key for this profile".
        foreach (var profile in updated.Profiles)
        {
            var lookupName = string.IsNullOrWhiteSpace(profile.OriginalName) ? profile.Name : profile.OriginalName;
            var existing = Config.Profiles.FirstOrDefault(p =>
                string.Equals(p.Name, lookupName, StringComparison.OrdinalIgnoreCase));
            if (existing != null && string.IsNullOrWhiteSpace(profile.ApiKey))
                profile.ApiKey = existing.ApiKey;
            profile.OriginalName = null;
        }

        if (updated.Model3D != null && string.IsNullOrWhiteSpace(updated.Model3D.ApiKey))
            updated.Model3D.ApiKey = Config.Model3D?.ApiKey ?? "";

        Config.ActiveProfile = updated.ActiveProfile;
        Config.Profiles = updated.Profiles;
        Config.Voice = updated.Voice;
        Config.Mcp = updated.Mcp;
        Config.Bridge = updated.Bridge;
        Config.HandControl = updated.HandControl;
        Config.Model3D = updated.Model3D;
        Config.SystemPrompt = updated.SystemPrompt;
        Config.UseTools = updated.UseTools;
        Config.MaxToolRounds = updated.MaxToolRounds;
        Config.Save();

        Tools.ApplyConfigChanges();
    }

    public async IAsyncEnumerable<ProviderEvent> ChatAsync(
        ChatRequest request,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var profile = Config.Profiles.FirstOrDefault(p =>
                          string.Equals(p.Name, request.Profile ?? Config.ActiveProfile,
                              StringComparison.OrdinalIgnoreCase))
                      ?? Config.Active();

        var model = string.IsNullOrWhiteSpace(request.Model) ? profile.Model : request.Model.Trim();
        if (string.IsNullOrWhiteSpace(model))
            throw new InvalidOperationException(
                $"No model is set for profile '{profile.Name}'. Open Settings and enter one.");

        var history = (request.Messages ?? new List<ChatTurn>())
            .Where(m => !string.IsNullOrWhiteSpace(m.Content) &&
                        (string.Equals(m.Role, "user", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(m.Role, "assistant", StringComparison.OrdinalIgnoreCase)))
            .Select(m => new ChatTurn(m.Role.ToLowerInvariant(), m.Content))
            .ToList();

        if (history.Count == 0)
            throw new InvalidOperationException("There is no message to send.");

        var useTools = request.UseTools ?? Config.UseTools;
        var liveOnly = request.LiveOnly == true;
        var tools = useTools
            ? await Tools.GetToolDefsAsync(includeMcp: !liveOnly, ct)
            : (IReadOnlyList<ToolDef>)Array.Empty<ToolDef>();

        if (liveOnly)
        {
            // Live edit mode is a promise to the user that everything happens on the visible
            // canvas. The headless build tools would silently work somewhere else.
            tools = tools
                .Where(t => !t.Name.StartsWith("dwsim_", StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        var system = await BuildSystemPromptAsync(ct);
        if (liveOnly)
        {
            system +=
                "\n\nLIVE EDIT MODE: the user is watching and interacting with the open LOCAL-DWSIM flowsheet canvas. " +
                "Do every step on the open flowsheet with live_* tools, one visible action at a time, " +
                "and let the canvas update before moving on. The headless dwsim_* tools are disabled in " +
                "this mode. If no simulation is open, call start_list_simulations/start_open_simulation or " +
                "start_new_simulation first and wait for the window to open. Use live_list_section_types " +
                "and live_fluent_catalog to discover units (live_list_sections only shows sections already " +
                "created); live_add_section can add one unit plus its streams, including component_separator " +
                "and chromatography_column, live_connect_sections connects sections, live_set_feed_conditions " +
                "sets feeds, live_modify_unit configures units, live_auto_layout tidies the canvas, and live_solve " +
                "solves. Read results with live_* before reporting them. Explain each step briefly so the " +
                "user can learn by watching.";
        }

        var provider = string.Equals(profile.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase)
            ? (IChatProvider)new AnthropicProvider(profile)
            : new OpenAIProvider(profile);

        Console.WriteLine($"[chat] profile={profile.Name} model={model} tools={tools.Count} live={liveOnly} prompt={system.Length} chars");

        var run = new ProviderRunRequest(
            model,
            system,
            history,
            tools,
            profile.MaxTokens <= 0 ? 8192 : profile.MaxTokens,
            Math.Max(1, Config.MaxToolRounds));

        var firstEvent = true;
        await foreach (var streamEvent in provider.RunAsync(run, Tools.ExecuteAsync, ct))
        {
            if (firstEvent)
            {
                Console.WriteLine($"[chat] model responded with {streamEvent.GetType().Name}");
                firstEvent = false;
            }

            switch (streamEvent)
            {
                case ToolStarted started:
                    Console.WriteLine($"[chat] tool_start {started.Call.Name}");
                    break;
                case ToolFinished finished:
                    Console.WriteLine($"[chat] tool_end {finished.Result.Name} ok={finished.Result.Ok}");
                    break;
                case RunFinished done:
                    Console.WriteLine($"[chat] done stop={done.StopReason}");
                    break;
            }

            yield return streamEvent;
        }
        Console.WriteLine("[chat] finished");
    }

    private async Task<string> BuildSystemPromptAsync(CancellationToken ct)
    {
        var system = Config.SystemPrompt;
        if (!Tools.Bridge.HasToken) return system;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(4));
            var (ok, body) = await Tools.Bridge.GetAsync("/api/ui-context", timeout.Token);
            if (ok && !string.IsNullOrWhiteSpace(body))
                system += "\n\nCurrent LOCAL-DWSIM UI context (JSON):\n" + ToolSupport.Truncate(body, 6000);
        }
        catch
        {
            // The context is a bonus; a slow bridge must not fail the chat.
        }

        if (Tools.Shell.HasToken)
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(4));
                var (ok, body) = await Tools.Shell.GetAsync("/api/shell/list", timeout.Token);
                if (ok && !string.IsNullOrWhiteSpace(body))
                    system += "\n\nLOCAL-DWSIM start page context (JSON):\n" + ToolSupport.Truncate(body, 6000);
            }
            catch
            {
                // The catalog is optional; the model can call start_list_simulations itself.
            }
        }

        return system;
    }

    /// <summary>
    /// Probes the open-flowsheet bridge instead of trusting the token alone: a host/port
    /// mismatch used to show "ready" while every live_* call got HttpListener's 404 page.
    /// </summary>
    public async Task<string> GetLiveStatusAsync(CancellationToken ct)
    {
        if (!Tools.Bridge.HasToken) return "waiting for the flowsheet token";

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(1));
            var (statusCode, ok, _) = await Tools.Bridge.ProbeAsync("/api/check", timeout.Token);
            if (ok) return "ready";
            return statusCode == 503 ? "no flowsheet open" : "unreachable";
        }
        catch
        {
            return "unreachable";
        }
    }

    public async Task<JsonElement?> GetPendingAskAsync(CancellationToken ct)
    {
        if (!Tools.Bridge.HasToken) return null;

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            var (ok, body) = await Tools.Bridge.GetAsync("/api/ui-context", timeout.Token);
            if (!ok || string.IsNullOrWhiteSpace(body)) return null;

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.TryGetProperty("ask", out var ask) && ask.ValueKind == JsonValueKind.Object)
                return ask.Clone();
        }
        catch
        {
            // Best-effort poll; transient bridge errors shouldn't break the UI.
        }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        await Tools.DisposeAsync();
    }
}
