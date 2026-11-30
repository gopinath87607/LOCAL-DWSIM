using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant;

/// <summary>A tool the model may call, whatever server executes it.</summary>
public sealed record ToolDef(
    string Name,
    string Description,
    JsonElement Schema,
    string Source,
    bool IsWrite);

public sealed record ToolCall(string Id, string Name, string ArgumentsJson);

public sealed record ToolResult(string Id, string Name, bool Ok, string Content);

public sealed record ChatTurn(string Role, string Content);

public sealed record ProviderRunRequest(
    string Model,
    string System,
    IReadOnlyList<ChatTurn> History,
    IReadOnlyList<ToolDef> Tools,
    int MaxTokens,
    int MaxToolRounds);

public abstract record ProviderEvent;
public sealed record TextDelta(string Text) : ProviderEvent;
public sealed record ThinkingDelta(string Text) : ProviderEvent;
public sealed record ToolStarted(ToolCall Call) : ProviderEvent;
public sealed record ToolFinished(ToolResult Result) : ProviderEvent;
public sealed record RunFinished(string StopReason) : ProviderEvent;

public interface IChatProvider
{
    IAsyncEnumerable<ProviderEvent> RunAsync(
        ProviderRunRequest request,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        CancellationToken ct);
}

internal sealed class ToolCallBuilder
{
    public string Id = "";
    public string Name = "";
    public System.Text.StringBuilder Arguments = new();
}

internal static class ToolSupport
{
    /// <summary>Heuristic used only to label a tool as modifying in the UI.</summary>
    public static bool LooksLikeWrite(string name)
    {
        foreach (var verb in new[]
                 {
                     "add", "create", "set", "connect", "modify", "remove", "delete", "rename",
                     "clear", "build", "materialise", "materialize", "run", "abort", "tune",
                     "event", "setup", "controller", "object", "edit", "speak"
                 })
        {
            if (name.Contains("_" + verb, StringComparison.OrdinalIgnoreCase) ||
                name.StartsWith(verb + "_", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static string Truncate(string text, int max)
    {
        if (string.IsNullOrEmpty(text) || text.Length <= max) return text ?? "";
        return text.Substring(0, max) + "\n… (" + (text.Length - max) + " more characters)";
    }
}
