using System.Buffers.Binary;

namespace Kodama.Core.Audio;

/// <summary>
/// 音を WAV のファイル（16 ビット・モノラル）に書く。閉じるときに長さを書き込むが、
/// 途中で止まっても読めるよう、書くたびに長さを直す。どのスレッドから呼んでもよい。
/// </summary>
public sealed class WavWriter : IDisposable
{
    private const int HeaderLength = 44;

    /// <summary>1 つのファイルに書くサンプルの数の上限（8 kHz でおよそ 6 時間）。越えた分は捨てる。</summary>
    public const long MaxSamples = 8000L * 60 * 60 * 6;

    private readonly object _lock = new();
    private readonly Stream _stream;
    private readonly int _sampleRate;
    private long _samples;
    private bool _disposed;

    public string? Path { get; }

    /// <summary>書いたサンプルの数。</summary>
    public long Samples { get { lock (_lock) { return _samples; } } }

    public WavWriter(string path, int sampleRate = Tones.SampleRate)
        : this(new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read), sampleRate)
    {
        Path = path;
    }

    public WavWriter(Stream stream, int sampleRate = Tones.SampleRate)
    {
        if (stream is null)
        {
            throw new ArgumentNullException(nameof(stream));
        }
        if (sampleRate <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleRate), sampleRate, "サンプリング周波数は 1 以上です。");
        }
        if (!stream.CanWrite || !stream.CanSeek)
        {
            throw new ArgumentException("書けて、位置を動かせる Stream が要ります。", nameof(stream));
        }
        _stream = stream;
        _sampleRate = sampleRate;
        WriteHeader();
    }

    public void Write(ReadOnlySpan<short> samples)
    {
        lock (_lock)
        {
            if (_disposed || samples.Length == 0)
            {
                return;
            }
            var room = MaxSamples - _samples;
            if (room <= 0)
            {
                return;
            }
            if (samples.Length > room)
            {
                samples = samples[..(int)room];
            }

            var bytes = new byte[samples.Length * 2];
            for (var i = 0; i < samples.Length; i++)
            {
                BinaryPrimitives.WriteInt16LittleEndian(bytes.AsSpan(i * 2), samples[i]);
            }
            _stream.Seek(0, SeekOrigin.End);
            _stream.Write(bytes, 0, bytes.Length);
            _samples += samples.Length;
            WriteHeader();
        }
    }

    private void WriteHeader()
    {
        var dataBytes = (uint)(_samples * 2);
        var header = new byte[HeaderLength];
        var h = header.AsSpan();
        "RIFF"u8.CopyTo(h);
        BinaryPrimitives.WriteUInt32LittleEndian(h[4..], 36 + dataBytes);
        "WAVE"u8.CopyTo(h[8..]);
        "fmt "u8.CopyTo(h[12..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[16..], 16);                    // fmt の長さ
        BinaryPrimitives.WriteUInt16LittleEndian(h[20..], 1);                     // PCM
        BinaryPrimitives.WriteUInt16LittleEndian(h[22..], 1);                     // モノラル
        BinaryPrimitives.WriteUInt32LittleEndian(h[24..], (uint)_sampleRate);
        BinaryPrimitives.WriteUInt32LittleEndian(h[28..], (uint)_sampleRate * 2); // 1 秒のバイト数
        BinaryPrimitives.WriteUInt16LittleEndian(h[32..], 2);                     // 1 サンプルのバイト数
        BinaryPrimitives.WriteUInt16LittleEndian(h[34..], 16);                    // ビット数
        "data"u8.CopyTo(h[36..]);
        BinaryPrimitives.WriteUInt32LittleEndian(h[40..], dataBytes);

        _stream.Seek(0, SeekOrigin.Begin);
        _stream.Write(header, 0, header.Length);
        _stream.Flush();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            _disposed = true;
            _stream.Dispose();
        }
    }
}
