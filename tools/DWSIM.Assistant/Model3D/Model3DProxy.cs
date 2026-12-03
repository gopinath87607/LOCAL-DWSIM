using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DWSIM.Assistant.Tools;

namespace DWSIM.Assistant.Model3D;

public sealed record Model3DEntry(string Category, string FileName, string Path, long Bytes, string Source);

/// <summary>
/// Pluggable HTTP client for a local or cloud 3D model generator (Hunyuan3D-2, Microsoft TRELLIS,
/// Tripo/Meshy proxy, or the bundled CAD generator server). Saves validated .glb files into the
/// user's 3D models directory so LOCAL-DWSIM's 3D Flow tab picks them up immediately.
/// </summary>
public sealed class Model3DProxy
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly AssistantConfig _config;

    public Model3DProxy(AssistantConfig config)
    {
        _config = config;
    }

    public string UserModelsDirectory
    {
        get
        {
            var configured = _config.Model3D?.ModelsDirectory;
            return !string.IsNullOrWhiteSpace(configured)
                ? Path.GetFullPath(configured)
                : Path.Combine(AssistantConfig.ConfigDirectory, "models3d");
        }
    }

    public IReadOnlyList<Model3DEntry> ListModels()
    {
        var map = new Dictionary<string, Model3DEntry>(StringComparer.OrdinalIgnoreCase);

        // 1. Bundled CAD .glb assets (checked in repo / next to executable)
        foreach (var bundledDir in FindBundledModelDirectories())
        {
            if (!Directory.Exists(bundledDir)) continue;
            foreach (var file in Directory.EnumerateFiles(bundledDir, "*.glb"))
            {
                var cat = Path.GetFileNameWithoutExtension(file);
                var info = new FileInfo(file);
                map[cat] = new Model3DEntry(cat, info.Name, info.FullName, info.Length, "built-in");
            }
        }

        // 2. User-generated / custom override .glb files take precedence
        var userDir = UserModelsDirectory;
        if (Directory.Exists(userDir))
        {
            foreach (var file in Directory.EnumerateFiles(userDir, "*.glb"))
            {
                var cat = Path.GetFileNameWithoutExtension(file);
                var info = new FileInfo(file);
                map[cat] = new Model3DEntry(cat, info.Name, info.FullName, info.Length, "custom");
            }
        }

        return map.Values.OrderBy(m => m.Category, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public async Task<(bool ok, string detail)> ProbeHealthAsync(CancellationToken ct)
    {
        var url = _config.Model3D?.ApiUrl;
        if (string.IsNullOrWhiteSpace(url))
            return (false, "3D generator API URL is not configured");

        try
        {
            var origin = new Uri(url).GetLeftPart(UriPartial.Authority);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var req = new HttpRequestMessage(HttpMethod.Get, origin + "/health");
            AddAuth(req);
            using var resp = await Http.SendAsync(req, timeout.Token);
            var body = await resp.Content.ReadAsStringAsync(timeout.Token);
            return (resp.IsSuccessStatusCode, ToolSupport.Truncate(body, 2000));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    /// <summary>
    /// Calls the configured 3D creator API (POST JSON { category, prompt, format: "glb" }).
    /// Accepts either raw binary .glb (model/gltf-binary / application/octet-stream) or JSON
    /// containing { "glb_base64": "..." }.
    /// </summary>
    public async Task<(bool ok, Model3DEntry entry, string error)> GenerateAsync(
        string category,
        string prompt,
        CancellationToken ct)
    {
        var settings = _config.Model3D;
        if (settings == null || !settings.Enabled)
            return (false, null, "3D model generator is disabled in Settings.");
        if (string.IsNullOrWhiteSpace(settings.ApiUrl))
            return (false, null, "3D generator API URL is not configured.");

        var safeCat = SanitizeCategory(category);
        if (string.IsNullOrWhiteSpace(safeCat))
            return (false, null, "A valid equipment category (e.g. column, pump, exchanger, vessel) is required.");

        var effectivePrompt = string.IsNullOrWhiteSpace(prompt)
            ? $"Industrial chemical process engineering {safeCat}, clean PBR metallic CAD 3D asset"
            : prompt.Trim();

        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                category = safeCat,
                prompt = effectivePrompt,
                format = "glb"
            });

            using var req = new HttpRequestMessage(HttpMethod.Post, settings.ApiUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            AddAuth(req);

            using var resp = await Http.SendAsync(req, ct);
            if (!resp.IsSuccessStatusCode)
            {
                var err = await resp.Content.ReadAsStringAsync(ct);
                return (false, null, $"{(int)resp.StatusCode} from 3D creator API: {ToolSupport.Truncate(err, 1000)}");
            }

            byte[] glbBytes;
            var contentType = resp.Content.Headers.ContentType?.MediaType ?? "";
            if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
            {
                var json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string b64 = null;
                if (root.TryGetProperty("glb_base64", out var g1)) b64 = g1.GetString();
                else if (root.TryGetProperty("glbBase64", out var g2)) b64 = g2.GetString();
                else if (root.TryGetProperty("data", out var g3)) b64 = g3.GetString();
                if (string.IsNullOrWhiteSpace(b64))
                    return (false, null, "3D creator API returned JSON without glb_base64.");
                glbBytes = Convert.FromBase64String(b64);
            }
            else
            {
                glbBytes = await resp.Content.ReadAsByteArrayAsync(ct);
            }

            if (glbBytes.Length < 12 ||
                glbBytes[0] != (byte)'g' || glbBytes[1] != (byte)'l' ||
                glbBytes[2] != (byte)'T' || glbBytes[3] != (byte)'F')
            {
                return (false, null, "3D creator API response is not a valid glTF 2.0 (.glb) binary.");
            }

            Directory.CreateDirectory(UserModelsDirectory);
            var outPath = Path.Combine(UserModelsDirectory, safeCat + ".glb");
            await File.WriteAllBytesAsync(outPath, glbBytes, ct);
            return (true, new Model3DEntry(safeCat, safeCat + ".glb", outPath, glbBytes.Length, "custom"), null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    private void AddAuth(HttpRequestMessage req)
    {
        var key = _config.Model3D?.ApiKey;
        if (string.IsNullOrWhiteSpace(key) && !string.IsNullOrWhiteSpace(_config.Model3D?.ApiKeyEnv))
            key = Environment.GetEnvironmentVariable(_config.Model3D.ApiKeyEnv);
        if (!string.IsNullOrWhiteSpace(key))
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key.Trim());
    }

    private static string SanitizeCategory(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var sb = new StringBuilder();
        foreach (var ch in raw.Trim().ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch) || ch == '_' || ch == '-') sb.Append(ch);
        }
        return sb.ToString();
    }

    private static IEnumerable<string> FindBundledModelDirectories()
    {
        yield return Path.Combine(AppContext.BaseDirectory, "Assets", "Models3D");
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DWSIM.slnx")))
            {
                yield return Path.Combine(dir.FullName, "ui", "DWSIM.UI.Desktop.Avalonia", "Assets", "Models3D");
                break;
            }
            dir = dir.Parent;
        }
    }
}
