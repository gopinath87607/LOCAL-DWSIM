using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant.Tools;

/// <summary>
/// Minimal MCP client: spawns DWSIM.MCPServer over stdio and speaks the line-delimited
/// JSON-RPC that its StdioTransport implements (initialize, tools/list, tools/call).
/// </summary>
public sealed class McpClient : IAsyncDisposable
{
    private Process _process;
    private StreamWriter _stdin;
    private StreamReader _stdout;
    private readonly ConcurrentDictionary<long, TaskCompletionSource<JsonNode>> _pending = new();
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private Task _readTask;
    private Task _errorTask;
    private long _nextId;
    private readonly StringBuilder _stderr = new();
    private readonly object _stderrLock = new();

    public bool IsRunning => _process is { HasExited: false };
    public string LastError { get; private set; } = "";
    public string Stderr
    {
        get { lock (_stderrLock) return _stderr.ToString(); }
    }

    public async Task StartAsync(
        string command,
        string arguments,
        string workingDirectory,
        TimeSpan timeout,
        CancellationToken ct)
    {
        _pending.Clear();
        _nextId = 0;
        LastError = "";
        lock (_stderrLock) _stderr.Clear();

        var startInfo = new ProcessStartInfo(command, arguments)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory)
                ? Environment.CurrentDirectory
                : workingDirectory
        };

        try
        {
            _process = Process.Start(startInfo)
                       ?? throw new InvalidOperationException("The MCP server process did not start.");
        }
        catch (Exception ex)
        {
            throw new InvalidOperationException($"Could not start '{command} {arguments}': {ex.Message}", ex);
        }

        _stdin = _process.StandardInput;
        _stdin.AutoFlush = true;
        _stdout = _process.StandardOutput;
        _readTask = Task.Run(ReadLoopAsync);
        _errorTask = Task.Run(ErrorLoopAsync);

        var init = await RequestAsync("initialize", new JsonObject
        {
            ["protocolVersion"] = "2024-11-05",
            ["capabilities"] = new JsonObject(),
            ["clientInfo"] = new JsonObject
            {
                ["name"] = "dwsim-assistant",
                ["version"] = "1.0.0"
            }
        }, timeout, ct);

        if (init["error"] is JsonNode error)
            throw new InvalidOperationException("MCP initialize failed: " + error.ToJsonString());

        await NotifyAsync("notifications/initialized", null, ct);
    }

    public async Task<IReadOnlyList<ToolDef>> ListToolsAsync(TimeSpan timeout, CancellationToken ct)
    {
        var response = await RequestAsync("tools/list", new JsonObject(), timeout, ct);
        if (response["error"] is JsonNode error)
            throw new InvalidOperationException("MCP tools/list failed: " + error.ToJsonString());

        var result = new List<ToolDef>();
        if (response["result"]?["tools"] is not JsonArray tools) return result;

        foreach (var node in tools)
        {
            if (node is not JsonObject tool) continue;
            var name = tool["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var description = tool["description"]?.GetValue<string>() ?? "";
            var schema = tool["inputSchema"] is JsonNode schemaNode
                ? schemaNode.Deserialize<JsonElement>()
                : JsonSerializer.SerializeToElement(new { type = "object", properties = new { } });

            result.Add(new ToolDef(name, description, schema, "mcp", ToolSupport.LooksLikeWrite(name)));
        }

        return result;
    }

    public async Task<(bool ok, string content)> CallToolAsync(
        string name,
        string argumentsJson,
        TimeSpan timeout,
        CancellationToken ct)
    {
        JsonNode arguments;
        try
        {
            arguments = string.IsNullOrWhiteSpace(argumentsJson)
                ? new JsonObject()
                : JsonNode.Parse(argumentsJson);
        }
        catch (Exception ex)
        {
            return (false, JsonSerializer.Serialize(new { error = "invalid tool arguments: " + ex.Message }));
        }

        var response = await RequestAsync("tools/call", new JsonObject
        {
            ["name"] = name,
            ["arguments"] = arguments ?? new JsonObject()
        }, timeout, ct);

        if (response["error"] is JsonNode error)
        {
            return (false, JsonSerializer.Serialize(new
            {
                error = error["message"]?.GetValue<string>() ?? error.ToJsonString()
            }));
        }

        var result = response["result"];
        var isError = result?["isError"]?.GetValue<bool>() ?? false;
        var builder = new StringBuilder();

        if (result?["content"] is JsonArray content)
        {
            foreach (var item in content)
            {
                if (item?["text"] is JsonNode text)
                {
                    if (builder.Length > 0) builder.Append('\n');
                    builder.Append(text.GetValue<string>());
                }
            }
        }

        if (builder.Length == 0) builder.Append(result?.ToJsonString() ?? "");
        return (!isError, builder.ToString());
    }

    private async Task<JsonNode> RequestAsync(
        string method,
        JsonNode parameters,
        TimeSpan timeout,
        CancellationToken ct)
    {
        if (!IsRunning) throw new InvalidOperationException("The MCP server is not running.");

        var id = Interlocked.Increment(ref _nextId);
        var completion = new TaskCompletionSource<JsonNode>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;

        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["method"] = method
        };
        if (parameters != null) message["params"] = parameters;

        try
        {
            await _writeLock.WaitAsync(ct);
            try
            {
                await _stdin.WriteLineAsync(message.ToJsonString()).WaitAsync(ct);
            }
            finally
            {
                _writeLock.Release();
            }
            return await completion.Task.WaitAsync(timeout, ct);
        }
        finally
        {
            _pending.TryRemove(id, out _);
        }
    }

    private async Task NotifyAsync(string method, JsonNode parameters, CancellationToken ct)
    {
        if (!IsRunning) return;
        var message = new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["method"] = method
        };
        if (parameters != null) message["params"] = parameters;
        await _writeLock.WaitAsync(ct);
        try
        {
            await _stdin.WriteLineAsync(message.ToJsonString()).WaitAsync(ct);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            string line;
            while ((line = await _stdout.ReadLineAsync()) != null)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                JsonNode node;
                try { node = JsonNode.Parse(line); }
                catch { continue; }

                if (node is not JsonObject obj) continue;
                if (obj["id"] is not JsonValue idValue) continue;
                if (!idValue.TryGetValue<long>(out var id))
                {
                    if (!idValue.TryGetValue<int>(out var intId)) continue;
                    id = intId;
                }
                if (_pending.TryRemove(id, out var completion))
                    completion.TrySetResult(node);
            }
        }
        catch (Exception ex)
        {
            LastError = "MCP reader stopped: " + ex.Message;
        }
        finally
        {
            foreach (var pair in _pending)
                pair.Value.TrySetException(new InvalidOperationException(
                    "The MCP server closed its output." + (LastError.Length > 0 ? " " + LastError : "")));
            _pending.Clear();
        }
    }

    private async Task ErrorLoopAsync()
    {
        try
        {
            string line;
            while ((line = await _process.StandardError.ReadLineAsync()) != null)
            {
                lock (_stderrLock)
                {
                    _stderr.AppendLine(line);
                    if (_stderr.Length > 16000) _stderr.Remove(0, _stderr.Length - 12000);
                }
            }
        }
        catch
        {
            // Diagnostics only; losing stderr must not take the assistant down.
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_stdin != null)
            {
                try { _stdin.Close(); } catch { }
            }
            if (_process is { HasExited: false })
            {
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                    await _process.WaitForExitAsync(cts.Token);
                }
                catch
                {
                    try { _process.Kill(entireProcessTree: true); } catch { }
                }
            }
        }
        finally
        {
            _process?.Dispose();
            _process = null;
        }
    }
}
