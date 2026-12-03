using System;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant.Tools;

/// <summary>
/// Client for the open flowsheet bridge the AI Assistant extension runs on port 5002.
/// The bridge requires the per-launch X-DWSIM-Token the extension mints.
/// </summary>
public sealed class LiveBridgeClient
{
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(5) };
    private string _baseUrl = "http://127.0.0.1:5002";
    private volatile string _token = "";

    public void Configure(string baseUrl)
    {
        if (!string.IsNullOrWhiteSpace(baseUrl)) _baseUrl = baseUrl.TrimEnd('/');
    }

    public void SetToken(string token)
    {
        if (!string.IsNullOrWhiteSpace(token)) _token = token.Trim();
    }

    public bool HasToken => !string.IsNullOrEmpty(_token);

    public async Task<(bool ok, string body)> GetAsync(string path, CancellationToken ct)
    {
        return await SendAsync(HttpMethod.Get, path, null, ct);
    }

    public async Task<(bool ok, string body)> PostAsync(string path, string json, CancellationToken ct)
    {
        return await SendAsync(HttpMethod.Post, path, json, ct);
    }

    public async Task<(int statusCode, bool ok, string body)> ProbeAsync(string path, CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _baseUrl + path);
            if (HasToken)
                request.Headers.TryAddWithoutValidation("X-DWSIM-Token", _token);

            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return ((int)response.StatusCode, response.IsSuccessStatusCode, body);
        }
        catch (Exception ex)
        {
            return (0, false, ex.Message);
        }
    }

    private async Task<(bool ok, string body)> SendAsync(
        HttpMethod method,
        string path,
        string json,
        CancellationToken ct)
    {
        try
        {
            using var request = new HttpRequestMessage(method, _baseUrl + path);
            if (json != null)
                request.Content = new StringContent(json, Encoding.UTF8, "application/json");
            if (HasToken)
                request.Headers.TryAddWithoutValidation("X-DWSIM-Token", _token);

            using var response = await _http.SendAsync(request, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            return (response.IsSuccessStatusCode, body);
        }
        catch (Exception ex)
        {
            return (false, new System.Text.Json.Nodes.JsonObject
            {
                ["error"] = "live bridge unavailable: " + ex.Message,
                ["hint"] = "Open the LOCAL-DWSIM Assistant from the LOCAL-DWSIM Tools menu so the bridge is running."
            }.ToJsonString());
        }
    }
}
