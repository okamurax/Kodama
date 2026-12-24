using System.Runtime.InteropServices;
using Kodama.Core.Audio;
using NAudio;
using NAudio.Wave;

namespace Kodama.Phone;

/// <summary>
/// マイクとスピーカー（Windows の音声機器）を、通話の音の出入り口にする。
/// マイクの音は MicBuffer にためておき、通話が読みに来たら渡す。受けた音は、スピーカーの待ち行列に足す。
/// どちらも、たまりすぎたら古いほうを捨てる（遅れが積み重ならないように）。
/// 通話がしばらく読みに来なかったとき（保留中など）にたまった音は、MicBuffer が捨てる（解除した直後に、保留中に話した声が相手へ届かないように）。
/// </summary>
public sealed class SoundDevice : IAudioPort, IDisposable
{
    /// <summary>既定の機器（Windows の「既定のデバイス」）を表す番号。</summary>
    public const int DefaultDevice = -1;

    private static readonly WaveFormat Format = new(Tones.SampleRate, 16, 1);

    /// <summary>スピーカーの待ち行列の上限。越えたら捨てて、遅れを詰める。</summary>
    private static readonly TimeSpan MaxSpeakerDelay = TimeSpan.FromMilliseconds(300);

    /// <summary>音のやり取りがこれだけ途絶えたら、機器が止まったとみなす（ふだんは 0.05 秒ほどごとに続く）。</summary>
    private static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(3);

    private readonly WaveInEvent _mic;
    private readonly WaveOutEvent _speaker;
    private readonly BufferedWaveProvider _speakerQueue;
    private readonly MicBuffer _micBuffer = new();
    private readonly DeviceWatch _watch = new(StallLimit);
    private readonly object _lock = new();
    private double _micLevelDb = -100;
    private double _speakerLevelDb = -100;
    private int _disposed;

    public SoundDevice(int micDevice, int speakerDevice)
    {
        _speakerQueue = new BufferedWaveProvider(Format)
        {
            BufferDuration = TimeSpan.FromSeconds(1),
            DiscardOnBufferOverflow = true,
        };
        _speaker = new WaveOutEvent { DeviceNumber = speakerDevice, DesiredLatency = 120, NumberOfBuffers = 3 };
        _mic = new WaveInEvent { DeviceNumber = micDevice, WaveFormat = Format, BufferMilliseconds = 20, NumberOfBuffers = 4 };
        try
        {
            // 抜けた機器は、NAudio が音を渡せなくなったところで、止まったと知らせてくる。
            _speaker.PlaybackStopped += (_, e) => _watch.Stopped("スピーカー", e.Exception);
            _mic.RecordingStopped += (_, e) => _watch.Stopped("マイク", e.Exception);
            _speaker.Init(new WatchedProvider(_speakerQueue, _watch));
            _speaker.Play();
            _mic.DataAvailable += OnMic;
            _mic.StartRecording();
            _watch.Start();
        }
        catch
        {
            Close(_mic);
            Close(_speaker);
            throw;
        }
    }

    /// <summary>機器が止まっているなら、そのわけ（抜けたなど）。動いているなら null。</summary>
    public string? Problem => _watch.Problem;

    /// <summary>機器を閉じる。抜けた機器は、止めるときに例外を出すことがあるので、かまわず最後まで閉じる。</summary>
    internal static void Close(IDisposable device)
    {
        try
        {
            if (device is IWavePlayer player) player.Stop();
            else if (device is IWaveIn recorder) recorder.StopRecording();
        }
        catch (Exception)
        {
        }
        try
        {
            device.Dispose();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>スピーカーが音を取りに来たことを、見張りに伝える。</summary>
    private sealed class WatchedProvider(IWaveProvider inner, DeviceWatch watch) : IWaveProvider
    {
        public WaveFormat WaveFormat => inner.WaveFormat;

        public int Read(byte[] buffer, int offset, int count)
        {
            watch.SpeakerBeat();
            return inner.Read(buffer, offset, count);
        }
    }

    /// <summary>今のマイクの音の大きさ（dBFS。0 が最大。-100 は無音）。</summary>
    public double MicLevelDb
    {
        get { lock (_lock) { return _micLevelDb; } }
    }

    /// <summary>今スピーカーに出している音の大きさ（dBFS）。</summary>
    public double SpeakerLevelDb
    {
        get { lock (_lock) { return _speakerLevelDb; } }
    }

    /// <summary>マイクの一覧（番号と名前）。先頭は既定の機器。</summary>
    public static IReadOnlyList<(int Number, string Name)> Microphones()
    {
        var list = new List<(int, string)> { (DefaultDevice, "既定のマイク") };
        for (var i = 0; i < WaveInEvent.DeviceCount; i++)
        {
            list.Add((i, UniqueName(list, WaveInEvent.GetCapabilities(i).ProductName)));
        }
        return list;
    }

    /// <summary>スピーカーの一覧（番号と名前）。先頭は既定の機器。</summary>
    public static IReadOnlyList<(int Number, string Name)> Speakers()
    {
        var list = new List<(int, string)> { (DefaultDevice, "既定のスピーカー") };
        // NAudio の .NET Standard 版には WaveOut が無いので、winmm の関数で数えて名前を引く。
        var count = WaveInterop.waveOutGetNumDevs();
        for (var i = 0; i < count; i++)
        {
            var caps = new WaveOutCapabilities();
            MmException.Try(WaveInterop.waveOutGetDevCaps((IntPtr)i, out caps, Marshal.SizeOf(caps)), "waveOutGetDevCaps");
            list.Add((i, UniqueName(list, caps.ProductName)));
        }
        return list;
    }

    /// <summary>同じ名前の機器が 2 つあれば、2 つ目からは番号を付ける（番号は抜き差しでずれるので、選んだ機器は名前で覚える）。</summary>
    private static string UniqueName(List<(int, string Name)> list, string name)
    {
        var unique = name;
        for (var n = 2; list.Any(d => d.Name == unique); n++)
        {
            unique = $"{name} ({n})";
        }
        return unique;
    }

    private void OnMic(object? sender, WaveInEventArgs e)
    {
        _watch.MicBeat();
        var sum = _micBuffer.Write(e.Buffer, e.BytesRecorded);
        lock (_lock)
        {
            _micLevelDb = Db(sum, e.BytesRecorded / 2);
        }
    }

    public bool ReadFrame(short[] frame) => _micBuffer.ReadFrame(frame);

    /// <summary>ためているマイクの音を捨てる（マイクを別の通話へつなぎ替えるときなど）。</summary>
    public void DiscardMic() => _micBuffer.Clear();

    public void Play(short[] samples)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }
        var bytes = new byte[samples.Length * 2];
        double sum = 0;
        for (var i = 0; i < samples.Length; i++)
        {
            bytes[2 * i] = (byte)samples[i];
            bytes[2 * i + 1] = (byte)(samples[i] >> 8);
            sum += (double)samples[i] * samples[i];
        }
        lock (_lock)
        {
            _speakerLevelDb = Db(sum, samples.Length);
        }
        if (_speakerQueue.BufferedDuration > MaxSpeakerDelay)
        {
            _speakerQueue.ClearBuffer();
        }
        _speakerQueue.AddSamples(bytes, 0, bytes.Length);
    }

    private static double Db(double sumOfSquares, int count)
    {
        if (count == 0)
        {
            return -100;
        }
        var rms = Math.Sqrt(sumOfSquares / count);
        return rms < 1 ? -100 : Math.Max(-100, 20 * Math.Log10(rms / short.MaxValue));
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        _mic.DataAvailable -= OnMic;
        Close(_mic);
        Close(_speaker);
    }
}

/// <summary>何も送らず、受けた音も捨てる出入り口。マイクとスピーカーを使う通話のほかの通話に付ける（識別トーンを送らないように）。</summary>
public sealed class SilentPort : IAudioPort
{
    public static readonly SilentPort Instance = new();

    private SilentPort() { }

    public bool ReadFrame(short[] frame) => false;

    public void Play(short[] samples) { }
}
