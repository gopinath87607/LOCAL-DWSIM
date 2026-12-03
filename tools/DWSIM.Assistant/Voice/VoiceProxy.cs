using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant.Voice;

public sealed record VoiceOption(string Id, string Name, string Group);

/// <summary>
/// Speech through OpenAI-compatible audio endpoints. The default target is the user's local
/// voice_server_gpu3.py (Parakeet STT + Kokoro TTS); any Whisper/TTS server with the same shape
/// works by changing the URLs in Settings.
/// </summary>
public sealed class VoiceProxy
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly AssistantConfig _config;
    private readonly ConcurrentDictionary<string, Recording> _recordings = new();

    /// <summary>The voices voice_server_gpu3.py ships with, used when the server is not running.</summary>
    private static readonly VoiceOption[] BuiltInVoices = BuildBuiltInVoices();

    private static VoiceOption[] BuildBuiltInVoices()
    {
        var list = new List<VoiceOption>();

        void AddGroup(string group, params string[] ids)
        {
            var label = HumanizeGroup(group);
            foreach (var id in ids) list.Add(new VoiceOption(id, id, label));
        }

        AddGroup("american_female", "af_alloy", "af_aoede", "af_bella", "af_heart",
            "af_jessica", "af_kore", "af_nicole", "af_nova", "af_river", "af_sarah", "af_sky");
        AddGroup("american_male", "am_adam", "am_echo", "am_liam", "am_michael");
        AddGroup("british_female", "bf_emma", "bf_isabella");
        AddGroup("british_male", "bm_george", "bm_lewis");

        return list.ToArray();
    }

    private static string HumanizeGroup(string group)
    {
        if (string.IsNullOrWhiteSpace(group)) return "Voices";
        var text = group.Replace('_', ' ').Trim();
        return char.ToUpperInvariant(text[0]) + text[1..];
    }

    public VoiceProxy(AssistantConfig config)
    {
        _config = config;
    }

    /// <summary>
    /// Reads every voice the configured TTS server offers. The local Kokoro server exposes
    /// /voices as groups; OpenAI-compatible servers use /v1/audio/voices. If neither answers,
    /// the full built-in Kokoro list is returned so the picker is never empty.
    /// </summary>
    public async Task<(bool live, IReadOnlyList<VoiceOption> voices, string source)> ListVoicesAsync(
        CancellationToken ct)
    {
        string origin;
        try
        {
            origin = new Uri(_config.Voice.TtsUrl).GetLeftPart(UriPartial.Authority);
        }
        catch
        {
            return (false, BuiltInVoices, "built-in");
        }

        foreach (var path in new[] { "/voices", "/v1/audio/voices" })
        {
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(2));
                using var response = await Http.GetAsync(origin + path, timeout.Token);
                if (!response.IsSuccessStatusCode) continue;

                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                var parsed = ParseVoices(body);
                if (parsed.Count > 0)
                    return (true, parsed, path == "/voices" ? "local server" : "OpenAI-compatible server");
            }
            catch
            {
                // Try the next shape, then the built-in list.
            }
        }

        return (false, BuiltInVoices, "built-in Kokoro list");
    }

    private static List<VoiceOption> ParseVoices(string body)
    {
        var voices = new List<VoiceOption>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void Add(string id, string name, string group)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) return;
            voices.Add(new VoiceOption(id, string.IsNullOrWhiteSpace(name) ? id : name, string.IsNullOrWhiteSpace(group) ? "Voices" : group));
        }

        try
        {
            using var document = JsonDocument.Parse(body);
            var root = document.RootElement;

            // Local voice_server_gpu3.py: {"american_female":["af_alloy", ...], ...}
            if (root.ValueKind == JsonValueKind.Object &&
                !root.TryGetProperty("voices", out _) && !root.TryGetProperty("data", out _))
            {
                foreach (var group in root.EnumerateObject())
                {
                    if (group.Value.ValueKind != JsonValueKind.Array) continue;
                    foreach (var item in group.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                            Add(item.GetString() ?? "", null, HumanizeGroup(group.Name));
                    }
                }
                return voices;
            }

            if (root.ValueKind == JsonValueKind.Object)
            {
                if (root.TryGetProperty("voices", out var list) || root.TryGetProperty("data", out list))
                    root = list;
            }

            if (root.ValueKind != JsonValueKind.Array) return voices;

            foreach (var item in root.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.String)
                {
                    Add(item.GetString() ?? "", null, null);
                    continue;
                }
                if (item.ValueKind != JsonValueKind.Object) continue;

                var id = item.TryGetProperty("id", out var idValue) ? idValue.GetString()
                    : item.TryGetProperty("voice_id", out var voiceId) ? voiceId.GetString()
                    : item.TryGetProperty("name", out var nameValue) ? nameValue.GetString()
                    : null;
                var name = item.TryGetProperty("name", out var display) ? display.GetString() : id;
                var group = item.TryGetProperty("group", out var groupValue) ? groupValue.GetString()
                    : item.TryGetProperty("language", out var language) ? language.GetString()
                    : null;
                Add(id ?? "", name, group);
            }
        }
        catch
        {
            // A non-JSON /voices response is not a voice list.
        }

        return voices;
    }

    public async Task<(bool ok, string text, string error)> TranscribeAsync(
        Stream audio,
        string fileName,
        CancellationToken ct)
    {
        try
        {
            using var form = new MultipartFormDataContent();
            var content = new StreamContent(audio);
            content.Headers.ContentType = new MediaTypeHeaderValue("audio/wav");
            form.Add(content, "file", string.IsNullOrWhiteSpace(fileName) ? "speech.wav" : fileName);
            form.Add(new StringContent("whisper-1"), "model");

            using var response = await Http.PostAsync(_config.Voice.SttUrl, form, ct);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (!response.IsSuccessStatusCode)
                return (false, null, $"{(int)response.StatusCode} from speech-to-text: {ToolSupport.Truncate(body, 1000)}");

            using var document = JsonDocument.Parse(body);
            var text = document.RootElement.TryGetProperty("text", out var value)
                ? value.GetString()
                : body;
            return (true, text ?? "", null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public async Task<(bool ok, byte[] audio, string contentType, string error)> SpeakAsync(
        string text,
        CancellationToken ct)
    {
        try
        {
            var payload = JsonSerializer.Serialize(new
            {
                model = "tts-1",
                input = text,
                text,
                voice = _config.Voice.TtsVoice,
                speed = _config.Voice.TtsSpeed
            });

            using var request = new HttpRequestMessage(HttpMethod.Post, _config.Voice.TtsUrl)
            {
                Content = new StringContent(payload, Encoding.UTF8, "application/json")
            };
            using var response = await Http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(ct);
                return (false, null, null,
                    $"{(int)response.StatusCode} from text-to-speech: {ToolSupport.Truncate(error, 1000)}");
            }

            var contentType = response.Content.Headers.ContentType?.MediaType ?? "audio/wav";
            var audio = await response.Content.ReadAsByteArrayAsync(ct);
            return (true, audio, contentType, null);
        }
        catch (Exception ex)
        {
            return (false, null, null, ex.Message);
        }
    }

    public async Task<(bool ok, string body)> ProbeAsync(string url, string path, CancellationToken ct)
    {
        try
        {
            var origin = new Uri(url).GetLeftPart(UriPartial.Authority);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            using var response = await Http.GetAsync(origin + path, timeout.Token);
            return (response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(timeout.Token));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    // ── Push-to-talk recording ─────────────────────────────────────────────────────────────
    // arecord writes a valid WAV when it receives SIGINT, which is the only cross-desktop way
    // to capture from the default ALSA source without a media-permission dialog in WebKitGTK.

    public (bool ok, string id, string error) StartRecording()
    {
        if (!OperatingSystem.IsLinux())
            return (false, null, "push-to-talk recording is implemented for Linux (arecord)");

        var directory = Path.Combine(Path.GetTempPath(), "dwsim-assistant");
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid().ToString("N");
        var path = Path.Combine(directory, id + ".wav");
        var command = string.IsNullOrWhiteSpace(_config.Voice.RecordCommand)
            ? "arecord"
            : _config.Voice.RecordCommand;

        try
        {
            var startInfo = new ProcessStartInfo(command,
                $"-q -f S16_LE -r 16000 -c 1 -t wav \"{path}\"")
            {
                UseShellExecute = false,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            var process = Process.Start(startInfo);
            if (process == null) return (false, null, "arecord did not start");
            var stderrTask = process.StandardError.ReadToEndAsync();
            _recordings[id] = new Recording(process, path, stderrTask);
            return (true, id, null);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
    }

    public async Task<(bool ok, string text, string error)> StopRecordingAsync(
        string id,
        CancellationToken ct)
    {
        if (!_recordings.TryRemove(id, out var recording))
            return (false, null, "unknown recording id");

        try
        {
            if (!recording.Process.HasExited)
            {
                try
                {
                    using var kill = Process.Start(new ProcessStartInfo("/bin/kill", $"-INT {recording.Process.Id}")
                    {
                        UseShellExecute = false
                    });
                    kill?.WaitForExit(2000);
                }
                catch
                {
                    // Fall through to the timeout below; the file may still be usable.
                }
            }

            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await recording.Process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            try { recording.Process.Kill(entireProcessTree: true); } catch { }
        }

        try
        {
            if (!File.Exists(recording.Path) || new FileInfo(recording.Path).Length == 0)
            {
                var detail = "";
                try
                {
                    detail = (await recording.StderrTask.WaitAsync(TimeSpan.FromSeconds(1))).Trim();
                }
                catch { }
                return (false, null, string.IsNullOrEmpty(detail)
                    ? "the recording file was not written"
                    : "recording failed: " + detail);
            }

            await using var stream = File.OpenRead(recording.Path);
            var result = await TranscribeAsync(stream, "speech.wav", ct);
            return result.ok
                ? (true, result.text, null)
                : (false, null, result.error);
        }
        catch (Exception ex)
        {
            return (false, null, ex.Message);
        }
        finally
        {
            try { File.Delete(recording.Path); } catch { }
            recording.Process.Dispose();
        }
    }

    public void CancelRecording(string id)
    {
        if (!_recordings.TryRemove(id, out var recording)) return;
        try
        {
            if (!recording.Process.HasExited)
            {
                using var kill = Process.Start(new ProcessStartInfo("/bin/kill", $"-INT {recording.Process.Id}")
                {
                    UseShellExecute = false
                });
                if (kill == null || !kill.WaitForExit(2000) || !recording.Process.WaitForExit(1000))
                    recording.Process.Kill(entireProcessTree: true);
            }
        }
        catch { }
        try { File.Delete(recording.Path); } catch { }
        recording.Process.Dispose();
    }

    private sealed record Recording(Process Process, string Path, Task<string> StderrTask);
}
