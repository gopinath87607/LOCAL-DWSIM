using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;

namespace DWSIM.UI.Desktop.Avalonia;

/// <summary>
/// A tiny loopback HTTP bridge for the start page. It gives the assistant the recent files,
/// samples and library entries the dashboard is showing, and lets it open one or create a new
/// simulation. The token is minted per run; the assistant server gets it from the panel.
/// </summary>
public sealed class StartPageBridge : IDisposable
{
    private readonly TcpListener _listener;
    private readonly string _token;
    private readonly Func<object> _list;
    private readonly Func<string, string, string, string> _open;
    private readonly Func<string> _new;
    private readonly CancellationTokenSource _cancellation = new();

    public StartPageBridge(
        int port,
        string token,
        Func<object> list,
        Func<string, string, string, string> open,
        Func<string> newSimulation)
    {
        _token = token;
        _list = list;
        _open = open;
        _new = newSimulation;
        _listener = new TcpListener(IPAddress.Loopback, port);
    }

    public void Start()
    {
        _listener.Start();
        _ = Task.Run(AcceptLoopAsync);
    }

    private async Task AcceptLoopAsync()
    {
        while (!_cancellation.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await _listener.AcceptTcpClientAsync(_cancellation.Token);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException) { break; }
            catch { continue; }

            _ = Task.Run(() => HandleAsync(client));
        }
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = 5000;
                using var stream = client.GetStream();
                var request = await ReadRequestAsync(stream, _cancellation.Token);
                if (request == null) return;

                var (method, path, headers, body) = request.Value;
                if (!headers.TryGetValue("X-DWSIM-Token", out var token) || token != _token)
                {
                    await WriteAsync(stream, 401, new { ok = false, error = "unauthorized" });
                    return;
                }

                if (method == "GET" && path == "/api/shell/list")
                {
                    var catalog = await Dispatcher.UIThread.InvokeAsync(_list);
                    await WriteAsync(stream, 200, new { ok = true, catalog });
                    return;
                }

                if (method == "POST" && path == "/api/shell/open")
                {
                    string kind = "", filePath = "", title = "";
                    using (var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(body) ? "{}" : body))
                    {
                        var root = document.RootElement;
                        if (root.TryGetProperty("kind", out var k)) kind = k.GetString() ?? "";
                        if (root.TryGetProperty("path", out var p)) filePath = p.GetString() ?? "";
                        if (root.TryGetProperty("title", out var t)) title = t.GetString() ?? "";
                    }

                    var message = await Dispatcher.UIThread.InvokeAsync(() => _open(kind, filePath, title));
                    await WriteAsync(stream, 200, new { ok = true, message });
                    return;
                }

                if (method == "POST" && path == "/api/shell/new")
                {
                    var message = await Dispatcher.UIThread.InvokeAsync(_new);
                    await WriteAsync(stream, 200, new { ok = true, message });
                    return;
                }

                await WriteAsync(stream, 404, new { ok = false, error = "not found" });
            }
            catch
            {
                // A malformed request or a client that vanished is not worth a crash.
            }
        }
    }

    private static async Task<(string method, string path, Dictionary<string, string> headers, string body)?>
        ReadRequestAsync(NetworkStream stream, CancellationToken ct)
    {
        var headerBytes = new List<byte>(4096);
        var one = new byte[1];
        while (true)
        {
            if (await stream.ReadAsync(one.AsMemory(0, 1), ct) == 0) return null;
            headerBytes.Add(one[0]);
            var count = headerBytes.Count;
            if (count >= 4 &&
                headerBytes[count - 4] == 13 && headerBytes[count - 3] == 10 &&
                headerBytes[count - 2] == 13 && headerBytes[count - 1] == 10)
                break;
            if (count > 64 * 1024) return null;
        }

        var headerText = Encoding.UTF8.GetString(headerBytes.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0) return null;

        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 2) return null;
        var method = requestLine[0];
        var path = requestLine[1];

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var colon = lines[i].IndexOf(':');
            if (colon > 0)
                headers[lines[i].Substring(0, colon).Trim()] = lines[i].Substring(colon + 1).Trim();
        }

        var length = headers.TryGetValue("Content-Length", out var lengthText) &&
                     int.TryParse(lengthText, out var parsed)
            ? parsed
            : 0;
        var bodyBytes = new byte[length];
        var offset = 0;
        while (offset < length)
        {
            var read = await stream.ReadAsync(bodyBytes.AsMemory(offset, length - offset), ct);
            if (read == 0) break;
            offset += read;
        }

        return (method, path, headers, Encoding.UTF8.GetString(bodyBytes, 0, offset));
    }

    private static async Task WriteAsync(NetworkStream stream, int status, object payload)
    {
        var reason = status switch
        {
            200 => "OK",
            401 => "Unauthorized",
            404 => "Not Found",
            _ => "OK"
        };
        var body = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload));
        var head = Encoding.ASCII.GetBytes(
            $"HTTP/1.1 {status} {reason}\r\n" +
            "Content-Type: application/json\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Connection: close\r\n\r\n");
        await stream.WriteAsync(head);
        await stream.WriteAsync(body);
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        try { _listener.Stop(); } catch { }
        _cancellation.Dispose();
    }
}
