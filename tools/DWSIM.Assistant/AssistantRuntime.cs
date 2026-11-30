using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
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
}

/// <summary>Owns the configuration, the tool gateway and the chat loop. One instance per server.</summary>
public sealed class AssistantRuntime : IAsyncDisposable
{
    public AssistantConfig Config { get; private set; }
    public ToolGateway Tools { get; }
    public VoiceProxy Voice { get; }

    public AssistantRuntime()
    {
        Config = AssistantConfig.LoadOrCreate();
        Tools = new ToolGateway(Config, new LiveBridgeClient());
        Voice = new VoiceProxy(Config);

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
            var existing = Config.Profiles.FirstOrDefault(p =>
                string.Equals(p.Name, profile.Name, StringComparison.OrdinalIgnoreCase));
            if (existing != null && string.IsNullOrWhiteSpace(profile.ApiKey))
                profile.ApiKey = existing.ApiKey;
        }

        Config.ActiveProfile = updated.ActiveProfile;
        Config.Profiles = updated.Profiles;
        Config.Voice = updated.Voice;
        Config.Mcp = updated.Mcp;
        Config.Bridge = updated.Bridge;
        Config.SystemPrompt = updated.SystemPrompt;
        Config.UseTools = updated.UseTools;
        Config.MaxToolRounds = updated.MaxToolRounds;
        Config.Save();

        Tools.Bridge.Configure(Config.Bridge.Url);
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
        var tools = useTools
            ? await Tools.GetToolDefsAsync(ct)
            : (IReadOnlyList<ToolDef>)Array.Empty<ToolDef>();

        var system = await BuildSystemPromptAsync(ct);
        var provider = string.Equals(profile.Protocol, "anthropic", StringComparison.OrdinalIgnoreCase)
            ? (IChatProvider)new AnthropicProvider(profile)
            : new OpenAIProvider(profile);

        var run = new ProviderRunRequest(
            model,
            system,
            history,
            tools,
            profile.MaxTokens <= 0 ? 8192 : profile.MaxTokens,
            Math.Max(1, Config.MaxToolRounds));

        await foreach (var streamEvent in provider.RunAsync(run, Tools.ExecuteAsync, ct))
            yield return streamEvent;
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
                system += "\n\nCurrent DWSIM UI context (JSON):\n" + ToolSupport.Truncate(body, 6000);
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
                    system += "\n\nDWSIM start page context (JSON):\n" + ToolSupport.Truncate(body, 6000);
            }
            catch
            {
                // The catalog is optional; the model can call start_list_simulations itself.
            }
        }

        return system;
    }

    public async ValueTask DisposeAsync()
    {
        await Tools.DisposeAsync();
    }
}
