using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant.Providers;

/// <summary>
/// Chat Completions over plain HTTP. Covers OpenAI itself and every server that copies its
/// shape: llama.cpp's llama-server, llama-swap, Ollama, vLLM, LM Studio, Maya, OpenRouter, Groq.
/// </summary>
public sealed class OpenAIProvider : IChatProvider
{
    private static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };
    private readonly ProviderProfile _profile;

    public OpenAIProvider(ProviderProfile profile)
    {
        _profile = profile;
    }

    private string ApiKey
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(_profile.ApiKey)) return _profile.ApiKey;
            if (!string.IsNullOrWhiteSpace(_profile.ApiKeyEnv))
                return Environment.GetEnvironmentVariable(_profile.ApiKeyEnv);
            return null;
        }
    }

    private string Endpoint()
    {
        var root = (_profile.BaseUrl ?? "").TrimEnd('/');
        if (root.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return root;
        if (root.EndsWith("/v1", StringComparison.OrdinalIgnoreCase)) return root + "/chat/completions";
        return root + "/v1/chat/completions";
    }

    public async IAsyncEnumerable<ProviderEvent> RunAsync(
        ProviderRunRequest request,
        Func<ToolCall, CancellationToken, Task<ToolResult>> executeTool,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var messages = new List<Dictionary<string, object>>();
        if (!string.IsNullOrWhiteSpace(request.System))
            messages.Add(new() { ["role"] = "system", ["content"] = request.System });
        foreach (var turn in request.History)
            messages.Add(new() { ["role"] = turn.Role, ["content"] = turn.Content });

        var tools = request.Tools
            .Select(t => new Dictionary<string, object>
            {
                ["type"] = "function",
                ["function"] = new Dictionary<string, object>
                {
                    ["name"] = t.Name,
                    ["description"] = t.Description,
                    ["parameters"] = t.Schema
                }
            })
            .ToList();

        var rounds = Math.Max(1, request.MaxToolRounds);
        for (var round = 0; round < rounds; round++)
        {
            var body = new Dictionary<string, object>
            {
                ["model"] = request.Model,
                ["messages"] = messages,
                ["stream"] = true,
                ["max_tokens"] = request.MaxTokens
            };
            if (tools.Count > 0)
            {
                body["tools"] = tools;
                body["tool_choice"] = "auto";
            }

            var json = JsonSerializer.Serialize(body);
            using var httpRequest = new HttpRequestMessage(HttpMethod.Post, Endpoint());
            httpRequest.Content = new StringContent(json, Encoding.UTF8, "application/json");
            var key = ApiKey;
            if (!string.IsNullOrWhiteSpace(key))
                httpRequest.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);

            using var response = await Http.SendAsync(httpRequest, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                throw new InvalidOperationException(
                    $"{(int)response.StatusCode} {response.ReasonPhrase} from {Endpoint()}: {ToolSupport.Truncate(error, 2000)}");
            }

            var text = new StringBuilder();
            var calls = new SortedDictionary<int, ToolCallBuilder>();
            string finishReason = null;

            using (var stream = await response.Content.ReadAsStreamAsync(ct))
            using (var reader = new StreamReader(stream))
            {
                while (true)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line == null) break;
                    if (line.Length == 0 || line[0] == ':') continue;
                    if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                    var data = line.Substring(5).Trim();
                    if (data == "[DONE]") break;
                    if (data.Length == 0) continue;

                    using var doc = JsonDocument.Parse(data);
                    if (!doc.RootElement.TryGetProperty("choices", out var choices) ||
                        choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() == 0)
                        continue;

                    var choice = choices[0];
                    if (choice.TryGetProperty("finish_reason", out var fr) &&
                        fr.ValueKind == JsonValueKind.String && fr.GetString() is { Length: > 0 } reason)
                        finishReason = reason;

                    if (!choice.TryGetProperty("delta", out var delta)) continue;

                    if (delta.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String)
                    {
                        var piece = content.GetString();
                        if (!string.IsNullOrEmpty(piece))
                        {
                            text.Append(piece);
                            yield return new TextDelta(piece);
                        }
                    }

                    // DeepSeek and some other servers stream the reasoning separately.
                    if (delta.TryGetProperty("reasoning_content", out var reasoning) &&
                        reasoning.ValueKind == JsonValueKind.String)
                    {
                        var piece = reasoning.GetString();
                        if (!string.IsNullOrEmpty(piece)) yield return new ThinkingDelta(piece);
                    }

                    if (!delta.TryGetProperty("tool_calls", out var toolCalls) ||
                        toolCalls.ValueKind != JsonValueKind.Array) continue;

                    foreach (var tc in toolCalls.EnumerateArray())
                    {
                        var tcId = tc.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                            ? id.GetString()
                            : null;
                        int index;
                        if (tc.TryGetProperty("index", out var ix) && ix.ValueKind == JsonValueKind.Number)
                        {
                            index = ix.GetInt32();
                        }
                        else if (!string.IsNullOrEmpty(tcId))
                        {
                            var existing = calls.FirstOrDefault(p => string.Equals(p.Value.Id, tcId, StringComparison.Ordinal));
                            index = existing.Value != null ? existing.Key : calls.Count;
                        }
                        else
                        {
                            index = 0;
                        }

                        if (!calls.TryGetValue(index, out var builder))
                        {
                            builder = new ToolCallBuilder();
                            calls[index] = builder;
                        }

                        if (!string.IsNullOrEmpty(tcId))
                            builder.Id = tcId;
                        if (tc.TryGetProperty("function", out var fn))
                        {
                            if (fn.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String)
                                builder.Name += name.GetString();
                            if (fn.TryGetProperty("arguments", out var args) && args.ValueKind == JsonValueKind.String)
                                builder.Arguments.Append(args.GetString());
                        }
                    }
                }
            }

            if (calls.Count == 0)
            {
                yield return new RunFinished(finishReason ?? "stop");
                yield break;
            }

            var assistantCalls = new List<Dictionary<string, object>>();
            foreach (var pair in calls)
            {
                var builder = pair.Value;
                if (string.IsNullOrEmpty(builder.Id)) builder.Id = $"call_{round}_{pair.Key}";
                assistantCalls.Add(new Dictionary<string, object>
                {
                    ["id"] = builder.Id,
                    ["type"] = "function",
                    ["function"] = new Dictionary<string, object>
                    {
                        ["name"] = builder.Name,
                        ["arguments"] = builder.Arguments.ToString()
                    }
                });
            }

            messages.Add(new Dictionary<string, object>
            {
                ["role"] = "assistant",
                ["content"] = text.Length > 0 ? text.ToString() : null,
                ["tool_calls"] = assistantCalls
            });

            foreach (var pair in calls)
            {
                var builder = pair.Value;
                var call = new ToolCall(builder.Id, builder.Name, builder.Arguments.ToString());
                yield return new ToolStarted(call);
                var result = await executeTool(call, ct);
                yield return new ToolFinished(result);
                messages.Add(new Dictionary<string, object>
                {
                    ["role"] = "tool",
                    ["tool_call_id"] = call.Id,
                    ["content"] = result.Content ?? ""
                });
            }
        }

        yield return new RunFinished("max_tool_rounds");
    }
}
