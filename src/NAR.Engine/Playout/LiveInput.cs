using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using NAR.Core.Config;
using NAR.Core.Media;

namespace NAR.Engine.Playout;

/// <summary>
/// Prise d'antenne en direct : un FFmpeg écoute en SRT chiffré (OBS s'y connecte), décode et met au
/// format de la chaîne. Contrairement à un fichier, un direct ne se freine pas : les images sont
/// gardées dans une petite réserve et les plus anciennes sont jetées (avec leur son) si elle déborde.
/// L'écoute reprend toute seule après chaque déconnexion.
/// </summary>
public sealed class LiveInput : IAsyncDisposable
{
    private readonly LiveConfig _config;
    private readonly ChannelFormat _format;
    private readonly string _ffmpeg;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _lock = new();
    private readonly Queue<byte[]> _frames = new();
    private readonly Task _loop;
    private readonly int _target, _max, _audioPerFrame;
    private AudioBuffer _audio;
    private int _audioDebt;
    private bool _primed;
    private bool _noAudio;
    private long _lastFrameAt;
    private volatile string? _error;

    public LiveInput(LiveConfig config, ChannelFormat format, string ffmpegPath, ILogger logger)
    {
        _config = config;
        _format = format;
        _ffmpeg = ffmpegPath;
        _logger = logger;
        var fps = format.Rate.NominalFps;
        _target = Math.Max(5, fps * 6 / 10);   // réserve visée : 0,6 s
        _max = Math.Max(_target + 5, fps * 3 / 2);
        _audioPerFrame = format.AudioBytesForFrame(0);
        _audio = NewAudio();
        _loop = Task.Run(RunAsync);
    }

    public static string KeyOf(LiveConfig c) => c.Enabled ? $"{c.Port}|{c.Passphrase}|{c.LatencyMs}" : "";

    public string? Error => _error;

    /// <summary>Un signal arrive et la réserve est constituée.</summary>
    public bool Ready
    {
        get { lock (_lock) return _primed && Stopwatch.GetElapsedTime(_lastFrameAt) < TimeSpan.FromSeconds(1); }
    }

    private AudioBuffer NewAudio() => new(_format.SampleRate * _format.AudioChannels * ChannelFormat.BytesPerSample * 6);

    private async Task RunAsync()
    {
        _logger.LogInformation("Direct : en attente d'une source SRT sur le port {Port} (UDP)", _config.Port);
        while (!_cts.IsCancellationRequested)
        {
            var started = Stopwatch.GetTimestamp();
            try { await SessionAsync(); }
            catch (OperationCanceledException) { return; }
            catch (Exception ex) { _error = ex.Message; }
            Reset();
            // Un port occupé ou un FFmpeg sans SRT échoue tout de suite : on espace les essais.
            var quick = Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(2);
            if (quick && _error is not null) _logger.LogWarning("Direct : écoute impossible ({Error})", _error);
            try { await Task.Delay(quick ? 5000 : 300, _cts.Token); } catch (OperationCanceledException) { return; }
        }
    }

    private void Reset()
    {
        lock (_lock)
        {
            while (_frames.TryDequeue(out var f)) FramePool.Shared.Return(f);
            _primed = false;
            _audioDebt = 0;
            _audio.Cancel();
            _audio = NewAudio();
        }
    }

    private async Task SessionAsync()
    {
        var ci = CultureInfo.InvariantCulture;
        var f = _format;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        var withAudio = !_noAudio;
        if (withAudio) listener.Start(1);
        var audioPort = withAudio ? ((IPEndPoint)listener.LocalEndpoint).Port : 0;

        var url = string.Create(ci, $"srt://0.0.0.0:{_config.Port}?mode=listener&passphrase={Uri.EscapeDataString(_config.Passphrase)}&pbkeylen=16&latency={_config.LatencyMs * 1000}");
        var args = new List<string>
        {
            "-hide_banner", "-nostdin", "-loglevel", "error", "-fflags", "+genpts+discardcorrupt",
            "-probesize", "3000000", "-analyzeduration", "2000000", "-i", url,
            "-map", "0:v:0", "-vf", string.Create(ci,
                $"bwdif=deint=interlaced,scale={f.Width}:{f.Height}:force_original_aspect_ratio=decrease:flags=bicubic," +
                $"pad={f.Width}:{f.Height}:(ow-iw)/2:(oh-ih)/2:color=black,setsar=1,fps={f.Rate.Numerator}/{f.Rate.Denominator}:start_time=0,format=yuv420p"),
            "-f", "rawvideo", "pipe:1",
        };
        if (withAudio)
            args.AddRange(["-map", "0:a:0", "-af", string.Create(ci, $"aresample={f.SampleRate}:async=1000:first_pts=0,aformat=sample_fmts=s16:channel_layouts=stereo"),
                "-ac", f.AudioChannels.ToString(ci), "-ar", f.SampleRate.ToString(ci), "-f", "s16le", $"tcp://127.0.0.1:{audioPort}"]);

        string? lastLine = null;
        _error = null;
        var process = FfmpegProcess.Start(_ffmpeg, args, redirectInput: false, redirectOutput: true, _logger, "direct", l =>
        {
            lastLine = l;
            if (l.Contains("matches no streams", StringComparison.Ordinal) && l.Contains("0:a", StringComparison.Ordinal)) _noAudio = true;
        });
        using var kill = _cts.Token.Register(() => FfmpegProcess.Kill(process));
        AudioBuffer audio;
        lock (_lock) audio = _audio;
        if (withAudio) _ = Task.Factory.StartNew(() => PumpAudio(listener, audio), TaskCreationOptions.LongRunning);
        else audio.Complete();

        long read = 0;
        try
        {
            var stream = process.StandardOutput.BaseStream;
            while (!_cts.IsCancellationRequested)
            {
                var buffer = FramePool.Shared.Rent(f.VideoFrameBytes);
                if (await stream.ReadAtLeastAsync(buffer.AsMemory(0, f.VideoFrameBytes), f.VideoFrameBytes, false, _cts.Token) < f.VideoFrameBytes)
                {
                    FramePool.Shared.Return(buffer);
                    break;
                }
                if (read++ == 0) _logger.LogInformation("Direct : signal reçu{Audio}", withAudio ? "" : " (sans son)");
                lock (_lock)
                {
                    _frames.Enqueue(buffer);
                    _lastFrameAt = Stopwatch.GetTimestamp();
                    if (_frames.Count > _max)
                        while (_frames.Count > _target)
                        {
                            FramePool.Shared.Return(_frames.Dequeue());
                            SkipAudio(_audioPerFrame);
                        }
                    if (_frames.Count >= _target) _primed = true;
                }
            }
        }
        finally
        {
            FfmpegProcess.Kill(process);
            try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
            process.Dispose();
        }
        if (read > 0) _logger.LogInformation("Direct : signal terminé après {Seconds:0} s", read / f.Rate.FramesPerSecond);
        else if (!_noAudio || withAudio) _error = lastLine;
    }

    private static void PumpAudio(TcpListener listener, AudioBuffer audio)
    {
        try
        {
            using var client = listener.AcceptTcpClient();
            using var stream = client.GetStream();
            var chunk = new byte[16 * 1024];
            int n;
            while ((n = stream.Read(chunk, 0, chunk.Length)) > 0 && audio.Write(chunk.AsSpan(0, n))) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException or InvalidOperationException) { }
        finally { audio.Complete(); }
    }

    private void SkipAudio(int bytes)
    {
        _audioDebt += bytes;
        _audioDebt -= _audio.Skip(_audioDebt);
    }

    /// <summary>Image suivante du direct avec son son. Faux si rien n'est prêt.</summary>
    public bool TryReadFrame(Span<byte> video, Span<byte> audio)
    {
        byte[]? frame;
        lock (_lock)
        {
            if (!_primed) return false;
            if (!_frames.TryDequeue(out frame))
            {
                // À sec : on reconstitue la réserve avant de reprendre. Les dernières images qu'un FFmpeg
                // recrache en se fermant ne passent donc pas pour un retour du signal.
                _primed = false;
                return false;
            }
            if (_audioDebt > 0) _audioDebt -= _audio.Skip(_audioDebt);
            var got = _audioDebt > 0 ? 0 : _audio.Read(audio);
            if (got < audio.Length)
            {
                audio[got..].Clear();
                if (!_audio.IsCompleted) _audioDebt += audio.Length - got;
            }
        }
        frame.AsSpan(0, video.Length).CopyTo(video);
        FramePool.Shared.Return(frame);
        return true;
    }

    /// <summary>Hors antenne : vide la réserve au-delà de la cible (le direct reste « frais »).</summary>
    public void Trim()
    {
        lock (_lock)
            while (_frames.Count > _target)
            {
                FramePool.Shared.Return(_frames.Dequeue());
                SkipAudio(_audioPerFrame);
            }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { await _loop.WaitAsync(TimeSpan.FromSeconds(5)); } catch { }
        Reset();
        _cts.Dispose();
    }
}
