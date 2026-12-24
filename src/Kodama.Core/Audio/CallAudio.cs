using System.Diagnostics;
using System.Net;
using SIPSorcery.Media;
using SIPSorcery.Net;
using SIPSorceryMedia.Abstractions;

namespace Kodama.Core.Audio;

/// <summary>ある時点の、通話の音声の様子。</summary>
/// <param name="Active">通話の音声が動いているか（通話が終われば false。数字は終わったときのまま残る）。</param>
/// <param name="SendingToneHz">送っている音の高さ（ふつうは識別トーン。保留にしている間は保留音。何も送っていない・音の出入り口（マイクなど）の音を送っているなら 0）。</param>
/// <param name="FramesSent">送った音のかたまり（20 ミリ秒ずつ）の数。</param>
/// <param name="PacketsReceived">受けた RTP の数。</param>
/// <param name="PacketsLost">抜けた RTP の数。</param>
/// <param name="OutOfOrder">順番が前後して届いた RTP の数。</param>
/// <param name="JitterMs">ジッタ（ミリ秒）。</param>
/// <param name="HeardToneHz">今聞こえている識別トーンの高さ。聞こえていない・見分けられないなら null。</param>
/// <param name="HeardLevelDb">今聞こえている音の大きさ（dBFS。0 が最大。届いていなければ -100）。</param>
/// <param name="MsSinceLastPacket">最後に RTP を受けてからの時間（ミリ秒）。まだ受けていなければ null。</param>
/// <param name="RecordingPath">受けた音を録音しているファイル。録音していなければ null。</param>
public sealed record AudioStatus(
    bool Active,
    int SendingToneHz,
    long FramesSent,
    long PacketsReceived,
    long PacketsLost,
    long OutOfOrder,
    double JitterMs,
    int? HeardToneHz,
    double HeardLevelDb,
    double? MsSinceLastPacket,
    string? RecordingPath);

/// <summary>通話で送る音。</summary>
internal enum SendMode
{
    /// <summary>自分の識別トーン。</summary>
    Tone,
    /// <summary>保留音（自分が保留にしている間）。</summary>
    HoldTone,
    /// <summary>何も送らない（相手に保留にされている間）。</summary>
    Silent,
}

/// <summary>
/// 通話 1 本ぶんの音声。識別トーンを送り続け、受けた音がどのトーンかを当て、RTP の統計を取り、録音する。
/// 音の出入り口（Port。マイクとスピーカーなど）が付いていれば、識別トーンの代わりにその音を送り、受けた音をそこへ渡す。
/// </summary>
internal sealed class CallAudio
{
    /// <summary>当てるのに使う、直近のかたまりの数（20 ミリ秒 × 10 = 200 ミリ秒）。</summary>
    private const int Window = 10;

    /// <summary>直近のうち、これだけ同じ高さなら、そのトーンが聞こえているとする。</summary>
    private const int Agree = 8;

    /// <summary>これだけ RTP が来なければ、何も聞こえていないとする（ミリ秒）。</summary>
    private const double QuietMs = 300;

    private readonly object _lock = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly AudioExtrasSource _source;
    private readonly Tones.Generator _tone;
    private readonly Tones.Generator _holdTone = new(Tones.HoldHz);
    private int _mode;
    private IAudioPort? _port;

    /// <summary>音の出入り口。null なら識別トーンを送る。通話の途中でも付け替えられる。</summary>
    public IAudioPort? Port
    {
        get => Volatile.Read(ref _port);
        set => Volatile.Write(ref _port, value);
    }

    /// <summary>今送る音。</summary>
    public SendMode Mode
    {
        get => (SendMode)Volatile.Read(ref _mode);
        set => Volatile.Write(ref _mode, (int)value);
    }
    private readonly RtpStats _stats = new();
    private readonly WavWriter? _recording;
    private readonly Queue<int?> _recent = new();
    private readonly CancellationTokenSource _stop = new();
    private double _lastRms;
    private TimeSpan? _lastPacket;
    private long _framesSent;
    private int _stopped;
    private int _sendALaw;
    private int _dtmfSending;
    private readonly DtmfTracker _dtmf = new();
    private readonly WaveHistory? _sentWave;
    private readonly WaveHistory? _receivedWave;

    /// <summary>DTMF を 1 つ受けた（0〜9 は 0〜9、* は 10、# は 11、A〜D は 12〜15）。</summary>
    public event Action<byte>? DtmfReceived;

    /// <summary>止まっているか（通話が終わった）。</summary>
    public bool IsStopped => Volatile.Read(ref _stopped) != 0;

    /// <summary>
    /// DTMF を 1 つ送る（RFC 4733 の RTP イベント）。送っている間、音は止める（電話機と同じ）。
    /// </summary>
    public async Task SendDtmfAsync(byte key, CancellationToken cancel)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancel, _stop.Token);
        Interlocked.Increment(ref _dtmfSending);
        try
        {
            await Session.SendDtmf(key, linked.Token).ConfigureAwait(false);
        }
        finally
        {
            Interlocked.Decrement(ref _dtmfSending);
        }
    }

    public VoIPMediaSession Session { get; }

    /// <param name="sentWave">送った音の波形を足す先（画面の波形メーター用）。null なら覚えない。</param>
    /// <param name="receivedWave">受けた音の波形を足す先。</param>
    /// <param name="bindAddress">RTP を待ち受けるアドレス（電話機の SIP と同じもの）。null ならすべてのアドレスで待ち受ける。</param>
    public CallAudio(int toneHz, string? recordingPath, WaveHistory? sentWave = null, WaveHistory? receivedWave = null,
        System.Net.IPAddress? bindAddress = null)
    {
        _sentWave = sentWave;
        _receivedWave = receivedWave;
        _tone = new Tones.Generator(toneHz);
        _recording = recordingPath != null ? new WavWriter(recordingPath) : null;

        _source = new AudioExtrasSource(
            new AudioEncoder(),
            new AudioSourceOptions { AudioSource = AudioSourcesEnum.None });
        _source.RestrictFormats(f => f.Codec is AudioCodecsEnum.PCMU or AudioCodecsEnum.PCMA);

        // 音源は、使えるコーデック（G.711 だけ）を SDP に載せるために渡す。音そのものは、SendLoopAsync が自分で送る。
        // RTP も、SIP と同じアドレスだけで待ち受ける（2026-12-21 のレビュー。前は --bind 127.0.0.1 でも、RTP はすべてのアドレスで待ち受けていた）。
        try
        {
            Session = new VoIPMediaSession(new VoIPMediaSessionConfig
            {
                MediaEndPoint = new MediaEndPoints { AudioSource = _source },
                BindAddress = bindAddress,
            });
        }
        catch
        {
            _recording?.Dispose();   // RTP のポートを開けなかった。録音のファイルを開いたままにしない。
            throw;
        }
        Session.AcceptRtpFromAny = true;
        Session.OnAudioFormatsNegotiated += formats =>
        {
            if (formats is { Count: > 0 })
            {
                Volatile.Write(ref _sendALaw, formats[0].Codec == AudioCodecsEnum.PCMA ? 1 : 0);
            }
        };
        Session.OnRtpPacketReceived += OnRtpPacket;
        Session.OnRtpEvent += OnRtpEvent;
        Session.OnRtpClosed += _ => Stop(closeSession: false);

        _ = Task.Run(SendLoopAsync);
    }

    public AudioStatus Status
    {
        get
        {
            lock (_lock)
            {
                var active = Volatile.Read(ref _stopped) == 0;
                double? since = _lastPacket is { } t ? (_clock.Elapsed - t).TotalMilliseconds : null;
                var hearing = active && since is < QuietMs;

                int? heard = null;
                if (hearing && _recent.Count >= Agree)
                {
                    foreach (var group in _recent.GroupBy(x => x))
                    {
                        if (group.Key != null && group.Count() >= Agree)
                        {
                            heard = group.Key;
                        }
                    }
                }
                var level = hearing && _lastRms > 0 ? 20 * Math.Log10(_lastRms / short.MaxValue) : -100;

                return new AudioStatus(
                    active,
                    Mode switch { SendMode.Tone => Port is null ? _tone.Hz : 0, SendMode.HoldTone => Tones.HoldHz, _ => 0 },
                    Interlocked.Read(ref _framesSent),
                    _stats.Received, _stats.Lost, _stats.OutOfOrder, _stats.JitterMs,
                    heard, Math.Max(-100, level), since, _recording?.Path);
            }
        }
    }

    /// <summary>音声を止める。数字は残る。何度呼んでもよい。</summary>
    public void Stop(bool closeSession = true)
    {
        if (Interlocked.Exchange(ref _stopped, 1) != 0)
        {
            return;
        }
        _stop.Cancel();
        if (closeSession)
        {
            try
            {
                if (!Session.IsClosed)
                {
                    Session.Close("call ended");
                }
            }
            catch (Exception)
            {
            }
        }
        _recording?.Dispose();
    }

    private void OnRtpPacket(IPEndPoint remote, SDPMediaTypesEnum media, RTPPacket packet)
    {
        if (media != SDPMediaTypesEnum.audio || Volatile.Read(ref _stopped) != 0)
        {
            return;
        }

        try
        {
            var header = packet.Header;
            var now = _clock.Elapsed;
            _stats.OnPacket(header.SyncSource, header.SequenceNumber, header.Timestamp, now);

            var samples = G711.Decode(header.PayloadType, packet.Payload);
            if (samples == null || samples.Length == 0)
            {
                // 音でないもの（DTMF の知らせなど）。
                lock (_lock) { _lastPacket = now; }
                return;
            }

            var heard = Tones.Detect(samples, out var rms);
            lock (_lock)
            {
                _lastPacket = now;
                _lastRms = rms;
                _recent.Enqueue(heard);
                while (_recent.Count > Window)
                {
                    _recent.Dequeue();
                }
            }
            _recording?.Write(samples);
            _receivedWave?.Add(samples);

            // 自分が保留にしている間は、相手の音を出さない（相手に保留にされている間の保留音は出す）。
            if (Port is { } port && Mode != SendMode.HoldTone)
            {
                try
                {
                    port.Play(samples);
                }
                catch (Exception)
                {
                    // 出入り口のつまずきで、通話を止めない。
                }
            }
        }
        catch (Exception)
        {
            // 壊れたパケットで通話を止めない。
        }
    }

    /// <summary>
    /// RTP イベント（DTMF）を受けた。1 つの DTMF は知らせが何個も続くので、DtmfTracker で 1 つにまとめる。
    /// SIPUserAgent.OnDtmfTone は使わない（終わりの知らせが届かないと、次の DTMF を取りこぼす）。
    /// </summary>
    private void OnRtpEvent(IPEndPoint remote, RTPEvent rtpEvent, RTPHeader header)
    {
        if (Volatile.Read(ref _stopped) != 0)
        {
            return;
        }
        try
        {
            var now = _clock.Elapsed;
            bool isNew;
            lock (_lock)
            {
                _stats.OnPacket(header.SyncSource, header.SequenceNumber, header.Timestamp, now);
                _lastPacket = now;
                isNew = _dtmf.OnEvent(rtpEvent.EventID, rtpEvent.EndOfEvent, header.Timestamp, now);
            }
            if (isNew)
            {
                DtmfReceived?.Invoke(rtpEvent.EventID);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>出入り口から 1 かたまり読む。まだ無い・つまずいたときは無音。</summary>
    private static short[] ReadPort(IAudioPort port)
    {
        var frame = new short[Tones.FrameSamples];
        try
        {
            if (!port.ReadFrame(frame))
            {
                Array.Clear(frame, 0, frame.Length);
            }
        }
        catch (Exception)
        {
            Array.Clear(frame, 0, frame.Length);
        }
        return frame;
    }

    /// <summary>通話が始まったら、20 ミリ秒ごとに音（識別トーンか、出入り口の音）を送り続ける。</summary>
    private async Task SendLoopAsync()
    {
        var token = _stop.Token;
        try
        {
            while (!Session.IsAudioStarted)
            {
                if (Session.IsClosed)
                {
                    return;
                }
                await Task.Delay(10, token).ConfigureAwait(false);
            }

            var pace = Stopwatch.StartNew();
            long sent = 0;
            while (!token.IsCancellationRequested && !Session.IsClosed)
            {
                // 遅れた分は追いつく（ただし、長く止まっていた分をまとめて送ることはしない）。
                var due = pace.ElapsedMilliseconds / Tones.FrameMs + 1;
                if (due - sent > 5)
                {
                    sent = due - 1;
                }
                while (sent < due)
                {
                    var mode = Mode;
                    if (mode == SendMode.Silent || Volatile.Read(ref _dtmfSending) != 0)
                    {
                        sent++;
                        continue;
                    }
                    var samples = mode == SendMode.HoldTone ? _holdTone.Next() : Port is { } port ? ReadPort(port) : _tone.Next();
                    var aLaw = Volatile.Read(ref _sendALaw) != 0;
                    var payload = new byte[samples.Length];
                    for (var i = 0; i < samples.Length; i++)
                    {
                        payload[i] = aLaw ? G711.EncodeALaw(samples[i]) : G711.EncodeMuLaw(samples[i]);
                    }
                    try
                    {
                        Session.SendAudio((uint)samples.Length, payload);
                        Interlocked.Increment(ref _framesSent);
                        _sentWave?.Add(samples);
                    }
                    catch (Exception)
                    {
                    }
                    sent++;
                }
                var wait = (sent * Tones.FrameMs) - pace.ElapsedMilliseconds;
                await Task.Delay((int)Math.Min(Math.Max(wait, 1), Tones.FrameMs), token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception)
        {
        }
    }
}
