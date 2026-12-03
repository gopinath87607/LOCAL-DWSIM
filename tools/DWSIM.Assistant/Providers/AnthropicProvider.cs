using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Anthropic;
using Anthropic.Models.Messages;

namespace DWSIM.Assistant.Providers;

/// <summary>
/// Anthropic Messages API, through the official C# SDK. Point BaseUrl at any server that speaks
/// the same protocol; the Claude API, Maya's /v1/messages and local Anthropic-compatible proxies
/// all use the same code path.
/// </summary>
public sealed class AnthropicProvider : IChatProvider
{
    private readonly ProviderProfile _profile;

    public AnthropicProvider(ProviderProfile profile)
    {
        _profile = profile;
    }

    private string ApiKey
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_profile.ApiKey)) return _profile.ApiKey;
            if (!string.IsNullOrWhiteSpace(_profile.ApiKeyEnv))
            {
                var envKey = Environment.GetEnvironmentVariable(_profile.ApiKeyEnv);
                if (!string.IsNullOrWhiteSpace(envKey)) return envKey;
            }
            // Local Anthropic-compatible servers usually ignore the key, but the SDK wants one.
            return _profile.IsLocal || string.IsNullOrWhiteSpace(_profile.ApiKeyEnv) ? "local" : null;
        }
    }

    public async IAsyncEnumerable<ProviderEvent> RunAsync(
        ProviderRunRequest request,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var client = new AnthropicClient
        {
            ApiKey = ApiKey,
            BaseUrl = string.IsNullOrWhiteSpace(_profile.BaseUrl)
                ? null
                : _profile.BaseUrl.TrimEnd('/')
        };

        var normalized = new List<(string Role, StringBuilder Content)>();
        foreach (var turn in request.History)
        {
            var role = string.Equals(turn.Role, "assistant", StringComparison.OrdinalIgnoreCase)
                ? "assistant"
                : "user";
            if (normalized.Count == 0 && role != "user") continue;
            if (normalized.Count > 0 && normalized[^1].Role == role)
            {
                normalized[^1].Content.Append("\n\n").Append(turn.Content);
            }
            else
            {
                normalized.Add((role, new StringBuilder(turn.Content)));
            }
        }

        var messages = new List<MessageParam>();
        foreach (var (role, content) in normalized)
        {
            if (role == "user")
                messages.Add(new UserMessageParam { Content = content.ToString() });
            else
                messages.Add(new AssistantMessageParam { Content = content.ToString() });
        }

        var tools = request.Tools.Select(ToAnthropicTool).ToList();
        var rounds = Math.Max(1, request.MaxToolRounds);

        for (var round = 0; round < rounds; round++)
        {
            var parameters = new MessageCreateParams
            {
                Model = request.Model,
                MaxTokens = request.MaxTokens,
                System = request.System,
                Messages = messages,
                Tools = tools.Count > 0 ? tools : null
            };

            var blocks = new SortedDictionary<long, Block>();
            string stopReason = null;

            await foreach (var streamEvent in client.Messages.CreateStreaming(parameters, ct))
            {
                if (streamEvent.TryPickContentBlockStart(out var start))
                {
                    var block = new Block();
                    if (start.ContentBlock.TryPickToolUse(out var toolUse))
                    {
                        block.Kind = BlockKind.ToolUse;
                        block.ToolId = toolUse.ID;
                        block.ToolName = toolUse.Name;
                    }
                    else if (start.ContentBlock.TryPickThinking(out _))
                    {
                        block.Kind = BlockKind.Thinking;
                    }
                    else if (start.ContentBlock.TryPickRedactedThinking(out var redacted))
                    {
                        block.Kind = BlockKind.RedactedThinking;
                        block.Signature = redacted.Data;
                    }
                    else
                    {
                        block.Kind = BlockKind.Text;
                    }
                    blocks[start.Index] = block;
                }
                else if (streamEvent.TryPickContentBlockDelta(out var delta))
                {
                    if (!blocks.TryGetValue(delta.Index, out var block))
                    {
                        block = new Block { Kind = BlockKind.Text };
                        blocks[delta.Index] = block;
                    }

                    if (delta.Delta.TryPickText(out var text))
                    {
                        block.Text.Append(text.Text);
                        if (!string.IsNullOrEmpty(text.Text)) yield return new TextDelta(text.Text);
                    }
                    else if (delta.Delta.TryPickThinking(out var thinking))
                    {
                        block.Text.Append(thinking.Thinking);
                        if (!string.IsNullOrEmpty(thinking.Thinking)) yield return new ThinkingDelta(thinking.Thinking);
                    }
                    else if (delta.Delta.TryPickInputJson(out var input))
                    {
                        block.Text.Append(input.PartialJson);
                    }
                    else if (delta.Delta.TryPickSignature(out var signature))
                    {
                        block.Signature = signature.Signature;
                    }
                }
                else if (streamEvent.TryPickDelta(out var messageDelta))
                {
                    stopReason = messageDelta.Delta.StopReason?.ToString()?.Trim('"');
                }
                else if (streamEvent.TryPickStop(out _))
                {
                    // message_stop carries no fields; the reason arrived in message_delta.
                }
            }

            var assistantContent = new List<ContentBlockParam>();
            var calls = new List<ToolCall>();
            foreach (var pair in blocks)
            {
                var block = pair.Value;
                switch (block.Kind)
                {
                    case BlockKind.Text:
                        if (block.Text.Length > 0)
                            assistantContent.Add(new TextBlockParam { Text = block.Text.ToString() });
                        break;
                    case BlockKind.Thinking:
                        assistantContent.Add(new ThinkingBlockParam
                        {
                            Thinking = block.Text.ToString(),
                            Signature = block.Signature ?? ""
                        });
                        break;
                    case BlockKind.RedactedThinking:
                        assistantContent.Add(new RedactedThinkingBlockParam { Data = block.Signature ?? "" });
                        break;
                    case BlockKind.ToolUse:
                        var call = new ToolCall(block.ToolId, block.ToolName, block.Text.ToString());
                        calls.Add(call);
                        assistantContent.Add(new ToolUseBlockParam
                        {
                            ID = call.Id,
                            Name = call.Name,
                            Input = ParseInput(call.ArgumentsJson)
                        });
                        break;
                }
            }

            if (calls.Count == 0)
            {
                yield return new RunFinished(stopReason ?? "stop");
                yield break;
            }

            messages.Add(new AssistantMessageParam { Content = assistantContent });

            var toolResults = new List<ContentBlockParam>();
            foreach (var call in calls)
            {
                yield return new ToolStarted(call);
                var result = await executeTool(call, ct);
                yield return new ToolFinished(result);
                toolResults.Add(new ToolResultBlockParam
                {
                    ToolUseID = call.Id,
                    Content = result.Content,
                    IsError = !result.Ok
                });
            }

            messages.Add(new UserMessageParam { Content = toolResults });
        }

        yield return new RunFinished("max_tool_rounds");
    }

    private static ToolUnion ToAnthropicTool(ToolDef definition)
    {
        var properties = new Dictionary<string, JsonElement>();
        var required = new List<string>();
        if (definition.Schema.ValueKind == JsonValueKind.Object)
        {
            if (definition.Schema.TryGetProperty("properties", out var props) &&
                props.ValueKind == JsonValueKind.Object)
            {
                foreach (var property in props.EnumerateObject())
                    properties[property.Name] = property.Value.Clone();
            }
            if (definition.Schema.TryGetProperty("required", out var req) &&
                req.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in req.EnumerateArray())
                    if (item.ValueKind == JsonValueKind.String)
                        required.Add(item.GetString());
            }
        }

        return new Tool
        {
            Name = definition.Name,
            Description = definition.Description,
            InputSchema = new InputSchema
            {
                Properties = properties,
                Required = required
            }
        };
    }

    private static Dictionary<string, JsonElement> ParseInput(string json)
    {
        var result = new Dictionary<string, JsonElement>();
        if (string.IsNullOrWhiteSpace(json)) return result;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return result;
            foreach (var property in doc.RootElement.EnumerateObject())
                result[property.Name] = property.Value.Clone();
        }
        catch (JsonException)
        {
            // Malformed tool arguments are reported back by the tool executor instead of aborting the stream.
        }
        return result;
    }

    private enum BlockKind
    {
        Text,
        Thinking,
        RedactedThinking,
        ToolUse
    }

    private sealed class Block
    {
        public BlockKind Kind;
        public readonly StringBuilder Text = new();
        public string Signature = "";
        public string ToolId = "";
        public string ToolName = "";
    }
}
