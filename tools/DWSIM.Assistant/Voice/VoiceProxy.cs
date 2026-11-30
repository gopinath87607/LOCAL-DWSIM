using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.Assistant.Voice;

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

    public VoiceProxy(AssistantConfig config)
    {
        _config = config;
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
            using var response = await Http.GetAsync(origin + path, ct);
            return (response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync(ct));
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
            _recordings[id] = new Recording(process, path);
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
            if (!File.Exists(recording.Path))
                return (false, null, "the recording file was not written");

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
                Process.Start(new ProcessStartInfo("/bin/kill", $"-INT {recording.Process.Id}")
                {
                    UseShellExecute = false
                })?.WaitForExit(2000);
        }
        catch { }
        try { File.Delete(recording.Path); } catch { }
        recording.Process.Dispose();
    }

    private sealed record Recording(Process Process, string Path);
}
