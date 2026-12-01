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
/// Continuous 16 kHz mono capture with a small energy VAD. It emits one WAV per utterance and
/// stays out of the way otherwise. The chat panel owns the wake-word and reply logic; this class
/// only answers "has the user started, and then stopped, speaking?".
/// </summary>
internal sealed class HandsFreeVoiceController : IAsyncDisposable
{
    private const int SampleRate = 16000;
    private const int ChunkBytes = 3200;          // 100 ms of 16-bit mono
    private const int SpeechStartChunks = 2;      // 200 ms above threshold starts an utterance
    private const int SpeechEndChunks = 8;        // 800 ms below threshold ends it
    private const int PreRollChunks = 3;          // keep the 300 ms before speech starts
    private const int MaxUtteranceBytes = SampleRate * 2 * 20;
    private const int MinUtteranceBytes = SampleRate * 2 * 35 / 100; // 350 ms

    public event Action<byte[]>? UtteranceReady;
    public event Action<HandsFreeState, string?>? StateChanged;

    private Process? _process;
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _paused;

    public bool IsRunning => _process is { HasExited: false };

    public void Start()
    {
        if (IsRunning) return;

        _paused = false;
        _cts = new CancellationTokenSource();
        _process = StartRecorder();
        _loop = Task.Run(() => LoopAsync(_process, _cts.Token), CancellationToken.None);
        RaiseState(HandsFreeState.Listening, null);
    }

    public void Pause()
    {
        if (!IsRunning) return;
        _paused = true;
        RaiseState(HandsFreeState.Paused, null);
    }

    public void Resume()
    {
        if (!IsRunning) return;
        _paused = false;
        RaiseState(HandsFreeState.Listening, null);
    }

    private static Process StartRecorder()
    {
        var start = new ProcessStartInfo("arecord", "-q -f S16_LE -r 16000 -c 1 -t raw -")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };

        var process = Process.Start(start)
                      ?? throw new InvalidOperationException("arecord did not start");
        _ = process.StandardError.ReadToEndAsync(); // drain so the recorder cannot block on stderr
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
            var noiseFloor = 120.0;

            while (!ct.IsCancellationRequested)
            {
                var filled = 0;
                while (filled < chunk.Length)
                {
                    var read = await stream.ReadAsync(chunk.AsMemory(filled), ct);
                    if (read == 0) throw new EndOfStreamException("arecord stopped");
                    filled += read;
                }

                if (_paused)
                {
                    Reset(preRoll, ref utterance, ref voicedChunks, ref silenceChunks);
                    continue;
                }

                var rms = Rms(chunk);
                var threshold = Math.Max(280.0, noiseFloor * 3.0);
                var voiced = rms >= threshold;

                if (utterance == null)
                {
                    preRoll.Enqueue((byte[])chunk.Clone());
                    while (preRoll.Count > PreRollChunks) preRoll.Dequeue();

                    if (voiced)
                    {
                        voicedChunks++;
                        if (voicedChunks >= SpeechStartChunks)
                        {
                            utterance = new MemoryStream();
                            foreach (var pre in preRoll) utterance.Write(pre, 0, pre.Length);
                            preRoll.Clear();
                            silenceChunks = 0;
                            RaiseState(HandsFreeState.Hearing, null);
                        }
                    }
                    else
                    {
                        voicedChunks = 0;
                        noiseFloor = noiseFloor * 0.98 + rms * 0.02;
                    }

                    continue;
                }

                utterance.Write(chunk, 0, chunk.Length);
                if (voiced) silenceChunks = 0;
                else silenceChunks++;

                if (silenceChunks < SpeechEndChunks && utterance.Length < MaxUtteranceBytes) continue;

                var pcm = utterance.ToArray();
                Reset(preRoll, ref utterance, ref voicedChunks, ref silenceChunks);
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

    private static void Reset(Queue<byte[]> preRoll, ref MemoryStream? utterance, ref int voicedChunks, ref int silenceChunks)
    {
        preRoll.Clear();
        utterance = null;
        voicedChunks = 0;
        silenceChunks = 0;
    }

    private static double Rms(byte[] chunk)
    {
        long sum = 0;
        for (var i = 0; i + 1 < chunk.Length; i += 2)
        {
            var sample = BitConverter.ToInt16(chunk, i);
            sum += (long)sample * sample;
        }

        var count = Math.Max(1, chunk.Length / 2);
        return Math.Sqrt(sum / (double)count);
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
