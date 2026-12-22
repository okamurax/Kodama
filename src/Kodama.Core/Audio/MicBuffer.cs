using System.Diagnostics;

namespace Kodama.Core.Audio;

/// <summary>
/// マイクの音をためておき、通話が 20 ミリ秒ずつ読みに来たら渡す（KodamaPhone の SoundDevice が使う）。
/// たまりすぎたら古いほうを捨てる（遅れが積み重ならないように）。
///
/// 通話がしばらく読みに来なかったら（保留している・通話が始まる前・マイクをほかの通話へつなぎ替えた）、
/// その間にたまった音は古いので捨てて、今の音から送り直す（2026-12-21 のレビュー。前は、保留している間に話した最後の 200 ミリ秒が、
/// 保留を解除した直後に相手へ届いていた）。
/// </summary>
public sealed class MicBuffer
{
    /// <summary>ためておく上限（サンプル数。200 ミリ秒）。越えたら古い音を捨てる。</summary>
    public const int Capacity = Tones.SampleRate / 5;

    /// <summary>送り始めるのに要る、ためた音の長さ（サンプル数。40 ミリ秒）。届く間隔のゆらぎで途切れないように。</summary>
    public const int PrimeSamples = Tones.FrameSamples * 2;

    /// <summary>
    /// これより長く読みに来なかったら、たまっている音は古いとみなして捨てる（ミリ秒）。
    /// 通話はふつう 20 ミリ秒ごとに読む。Windows のタイマーの粗さ（約 16 ミリ秒）で 2〜3 回分あくことはあるので、それよりは長くする。
    /// </summary>
    public const int StaleMs = 100;

    private readonly short[] _buffer = new short[Capacity];
    private readonly object _lock = new();
    private readonly Func<long> _clockMs;
    private int _start;
    private int _count;
    private bool _primed;
    private long _lastReadMs;
    private bool _everRead;

    /// <param name="clockMs">今の時刻（ミリ秒。試験で時計を進めるため）。省けば Stopwatch。</param>
    public MicBuffer(Func<long>? clockMs = null)
    {
        if (clockMs is null)
        {
            var watch = Stopwatch.StartNew();
            clockMs = () => watch.ElapsedMilliseconds;
        }
        _clockMs = clockMs;
    }

    /// <summary>ためている音の長さ（サンプル数）。</summary>
    public int Count
    {
        get { lock (_lock) { return _count; } }
    }

    /// <summary>マイクから届いた音（16 ビット・リトルエンディアンのバイト列）を足す。足した音の二乗の和を返す（音の大きさを出すため）。</summary>
    public double Write(byte[] pcm, int byteCount)
    {
        var samples = byteCount / 2;
        double sum = 0;
        lock (_lock)
        {
            for (var i = 0; i < samples; i++)
            {
                var sample = (short)(pcm[2 * i] | (pcm[2 * i + 1] << 8));
                sum += (double)sample * sample;
                if (_count == _buffer.Length)
                {
                    // あふれた。いちばん古い音を捨てる。
                    _start = (_start + 1) % _buffer.Length;
                    _count--;
                }
                _buffer[(_start + _count) % _buffer.Length] = sample;
                _count++;
            }
        }
        return sum;
    }

    /// <summary>
    /// 1 かたまり（frame の長さ）読む。まだ足りなければ false（そのかたまりは無音を送る）。
    /// しばらく読みに来なかったあと（<see cref="StaleMs"/> より長く）の最初の読み出しでは、たまっていた古い音を捨てる。
    /// </summary>
    public bool ReadFrame(short[] frame)
    {
        lock (_lock)
        {
            var now = _clockMs();
            if (!_everRead || now - _lastReadMs > StaleMs)
            {
                ClearCore();
            }
            _everRead = true;
            _lastReadMs = now;

            if (!_primed && _count >= PrimeSamples)
            {
                _primed = true;
            }
            if (!_primed || _count < frame.Length)
            {
                // 足りない。次にたまるまで待つ。
                _primed = false;
                return false;
            }
            for (var i = 0; i < frame.Length; i++)
            {
                frame[i] = _buffer[_start];
                _start = (_start + 1) % _buffer.Length;
            }
            _count -= frame.Length;
            return true;
        }
    }

    /// <summary>ためている音を捨てる。</summary>
    public void Clear()
    {
        lock (_lock) { ClearCore(); }
    }

    private void ClearCore()
    {
        _start = 0;
        _count = 0;
        _primed = false;
    }
}
