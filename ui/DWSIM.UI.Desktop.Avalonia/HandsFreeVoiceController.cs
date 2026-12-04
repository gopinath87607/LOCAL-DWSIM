using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DWSIM.UI.Desktop.Avalonia;

internal enum HandsFreeState
{
    Stopped,
    Listening,
    Hearing,
    Paused,
    Error
}

/// <summary>
/// Low-latency continuous 16 kHz mono capture with adaptive high-pass energy VAD and hysteresis.
/// Emits one trimmed WAV per spoken utterance, automatically calibrates to noisy server/room
/// environments, and drains audio cleanly while paused so playback never leaks into the mic.
/// </summary>
internal sealed class HandsFreeVoiceController : IAsyncDisposable
{
    private const int SampleRate = 16000;
    private const int BytesPerMs = SampleRate * 2 / 1000;     // 32 bytes/ms (16-bit mono)
    private const int ChunkMs = 40;
    private const int ChunkBytes = BytesPerMs * ChunkMs;      // 1280 bytes (40 ms)
    private const int CalibrationChunks = 8;                  // 320 ms quick room-floor calibration
    private const int SpeechStartChunks = 2;                  // 80 ms above start threshold
    private const int SpeechEndChunks = 12;                   // 480 ms below hold threshold
    private const int PreRollChunks = 6;                      // 240 ms pre-roll so first consonant is kept
    private const int TailKeepChunks = 4;                     // keep 160 ms natural tail, trim excess silence
    private const int MaxUtteranceBytes = SampleRate * 2 * 15;
    private const int MinUtteranceBytes = BytesPerMs * 240;   // 240 ms minimum speech

    public event Action<byte[]>? UtteranceReady;
    public event Action<HandsFreeState, string?>? StateChanged;

    private Process? _process;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _paused;
    private volatile bool _justResumed;

    public bool IsRunning => _process is { HasExited: false };

    public void Start()
    {
        if (IsRunning) return;

        _paused = false;
        _justResumed = false;
        _cts = new CancellationTokenSource();
        _process = StartRecorder();
        _loop = Task.Run(() => LoopAsync(_process, _cts.Token), CancellationToken.None);
        RaiseState(HandsFreeState.Listening, null);
    }

    public void Pause()
    {
        if (!IsRunning) return;
        if (_paused) return;
        _paused = true;
        RaiseState(HandsFreeState.Paused, null);
    }

    public void Resume()
    {
        if (!IsRunning) return;
        if (!_paused) return;
        _justResumed = true;
        _paused = false;
        RaiseState(HandsFreeState.Listening, null);
    }

    private static Process StartRecorder()
    {
        // Request a 40 ms ALSA buffer / 10 ms period so PipeWire/ALSA flushes speech immediately
        // instead of holding 500 ms chunks before writing to stdout.
        var start = new ProcessStartInfo(
            "arecord",
            "-q -f S16_LE -r 16000 -c 1 --buffer-time=40000 --period-time=10000 -t raw -")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var process = Process.Start(start)
                      ?? throw new InvalidOperationException("arecord did not start");
        _ = process.StandardError.ReadToEndAsync();
        return process;
    }

    private async Task LoopAsync(Process process, CancellationToken ct)
    {
        try
        {
            var stream = process.StandardOutput.BaseStream;
            var chunk = new byte[ChunkBytes];
            var preRoll = new Queue<byte[]>();
            MemoryStream? utterance = null;
            var voicedChunks = 0;
            var silenceChunks = 0;
            var calibrationCount = 0;
            var calibrationSum = 0.0;
            var noiseFloor = 200.0;
            var utteranceMinRms = double.MaxValue;
            var utteranceMaxRms = 0.0;

            // First-order ~200 Hz high-pass filter state (strips DC offset & low-frequency fan rumble
            // for VAD decisions while keeping the original PCM intact for Parakeet STT).
            var hpPrevX = 0.0;
            var hpPrevY = 0.0;

            while (!ct.IsCancellationRequested)
            {
                var filled = 0;
                while (filled < chunk.Length)
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(filled), ct);
                    if (read == 0) throw new EndOfStreamException("arecord stopped");
                    filled += read;
                }

                var rms = HighPassRms(chunk, ref hpPrevX, ref hpPrevY);

                if (_paused)
                {
                    Reset(preRoll, ref utterance, ref voicedChunks, ref silenceChunks, ref utteranceMinRms, ref utteranceMaxRms);
                    // Slowly track ambient noise even while paused (downward only, so speaker playback
                    // never inflates the floor).
                    if (rms < noiseFloor)
                        noiseFloor = noiseFloor * 0.90 + rms * 0.10;
                    continue;
                }

                if (_justResumed)
                {
                    _justResumed = false;
                    Reset(preRoll, ref utterance, ref voicedChunks, ref silenceChunks, ref utteranceMinRms, ref utteranceMaxRms);
                    continue;
                }

                // Fast initial room calibration (320 ms) so noisy workstations/servers settle
                // immediately instead of triggering false utterances on fan noise.
                if (calibrationCount < CalibrationChunks)
                {
                    calibrationSum += rms;
                    calibrationCount++;
                    noiseFloor = Math.Max(40.0, calibrationSum / calibrationCount);
                    preRoll.Enqueue((byte[])chunk.Clone());
                    while (preRoll.Count > PreRollChunks) preRoll.Dequeue();
                    continue;
                }

                // Dual-threshold hysteresis: snappy start when voice rises above ambient floor,
                // lower hold threshold so quiet syllables don't cut off mid-sentence.
                var startThreshold = Math.Max(200.0, noiseFloor * 1.85 + 140.0);
                var holdThreshold = Math.Max(130.0, noiseFloor * 1.45 + 80.0);

                if (utterance == null)
                {
                    preRoll.Enqueue((byte[])chunk.Clone());
                    while (preRoll.Count > PreRollChunks) preRoll.Dequeue();

                    if (rms >= startThreshold)
                    {
                        voicedChunks++;
                        if (voicedChunks >= SpeechStartChunks)
                        {
                            utterance = new MemoryStream(SampleRate * 2 * 4);
                            foreach (var pre in preRoll) utterance.Write(pre, 0, pre.Length);
                            preRoll.Clear();
                            silenceChunks = 0;
                            utteranceMinRms = rms;
                            utteranceMaxRms = rms;
                            RaiseState(HandsFreeState.Hearing, null);
                        }
                    }
                    else
                    {
                        voicedChunks = 0;
                        // Asymmetric floor tracking: drops quickly when room gets quiet, rises gently
                        // when ambient fan noise rises.
                        var alpha = rms < noiseFloor ? 0.14 : 0.05;
                        noiseFloor = Math.Clamp(noiseFloor * (1.0 - alpha) + rms * alpha, 35.0, 4500.0);
                    }

                    continue;
                }

                utterance.Write(chunk, 0, chunk.Length);
                if (rms < utteranceMinRms) utteranceMinRms = rms;
                if (rms > utteranceMaxRms) utteranceMaxRms = rms;

                if (rms >= holdThreshold) silenceChunks = 0;
                else silenceChunks++;

                if (silenceChunks < SpeechEndChunks && utterance.Length < MaxUtteranceBytes) continue;

                // Anti-stuck guard: if we hit the 15 s ceiling with flat steady energy (e.g. fan
                // ramped up), raise the noise floor and discard instead of sending 15 s of hum.
                if (utterance.Length >= MaxUtteranceBytes && utteranceMaxRms < utteranceMinRms * 1.5)
                {
                    noiseFloor = Math.Clamp(Math.Max(noiseFloor, utteranceMinRms * 1.15), 35.0, 4500.0);
                    Reset(preRoll, ref utterance, ref voicedChunks, ref silenceChunks, ref utteranceMinRms, ref utteranceMaxRms);
                    RaiseState(HandsFreeState.Listening, null);
                    continue;
                }

                // Trim excess trailing silence while keeping a 160 ms natural tail so STT finishes
                // quickly and doesn't hallucinate on trailing room noise.
                var trimChunks = Math.Max(0, silenceChunks - TailKeepChunks);
                var keepBytes = (int)Math.Max(0, utterance.Length - trimChunks * ChunkBytes);
                var pcm = new byte[keepBytes];
                if (keepBytes > 0)
                    Buffer.BlockCopy(utterance.GetBuffer(), 0, pcm, 0, keepBytes);

                Reset(preRoll, ref utterance, ref voicedChunks, ref silenceChunks, ref utteranceMinRms, ref utteranceMaxRms);
                RaiseState(HandsFreeState.Listening, null);

                if (pcm.Length >= MinUtteranceBytes)
                    RaiseUtterance(Wav(pcm));
            }
        }
        catch (OperationCanceledException)
        {
            // Expected while stopping.
        }
        catch (Exception ex)
        {
            if (!ct.IsCancellationRequested)
                RaiseState(HandsFreeState.Error, ex.GetBaseException().Message);
        }
    }

    private static void Reset(
        Queue<byte[]> preRoll,
        ref MemoryStream? utterance,
        ref int voicedChunks,
        ref int silenceChunks,
        ref double minRms,
        ref double maxRms)
    {
        preRoll.Clear();
        utterance = null;
        voicedChunks = 0;
        silenceChunks = 0;
        minRms = double.MaxValue;
        maxRms = 0.0;
    }

    private static double HighPassRms(byte[] chunk, ref double prevX, ref double prevY)
    {
        const double alpha = 0.92; // ~200 Hz high-pass at 16 kHz
        double sum = 0;
        var count = chunk.Length / 2;
        for (var i = 0; i + 1 < chunk.Length; i += 2)
        {
            double x = BitConverter.ToInt16(chunk, i);
            var y = alpha * (prevY + x - prevX);
            prevX = x;
            prevY = y;
            sum += y * y;
        }

        return Math.Sqrt(sum / Math.Max(1, count));
    }

    private static byte[] Wav(byte[] pcm)
    {
        using var stream = new MemoryStream(44 + pcm.Length);
        using var writer = new BinaryWriter(stream);

        writer.Write(new[] { (byte)'R', (byte)'I', (byte)'F', (byte)'F' });
        writer.Write(36 + pcm.Length);
        writer.Write(new[] { (byte)'W', (byte)'A', (byte)'V', (byte)'E' });
        writer.Write(new[] { (byte)'f', (byte)'m', (byte)'t', (byte)' ' });
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(SampleRate);
        writer.Write(SampleRate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(new[] { (byte)'d', (byte)'a', (byte)'t', (byte)'a' });
        writer.Write(pcm.Length);
        writer.Write(pcm);
        writer.Flush();

        return stream.ToArray();
    }

    private void RaiseUtterance(byte[] wav)
    {
        try { UtteranceReady?.Invoke(wav); } catch { }
    }

    private void RaiseState(HandsFreeState state, string? message)
    {
        try { StateChanged?.Invoke(state, message); } catch { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts?.Cancel();

        try
        {
            if (_process != null && !_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch
        {
            // Already gone.
        }

        if (_loop != null)
        {
            try { await _loop; } catch { }
        }

        _process?.Dispose();
        _process = null;
        _cts?.Dispose();
        _cts = null;
        RaiseState(HandsFreeState.Stopped, null);
    }
}
