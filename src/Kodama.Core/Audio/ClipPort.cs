namespace Kodama.Core.Audio;

/// <summary>
/// 決めた音（テスト音声など）を、くり返し送る音の出入り口。1 回流すごとに、少し無音をはさむ。
/// 受けた音は、inner（マイクとスピーカーなど）があればそこへ渡す（相手の声を聞きながら試せる）。
/// </summary>
public sealed class ClipPort : IAudioPort
{
    private readonly short[] _clip;
    private readonly int _gapSamples;
    private readonly object _lock = new();
    private int _position;
    private long _rounds;

    /// <param name="clip">送る音（8 kHz・16 ビット・モノラル）。空はだめ。</param>
    /// <param name="gap">1 回流すごとにはさむ無音の長さ。</param>
    /// <param name="inner">受けた音を渡す先。null なら捨てる。</param>
    public ClipPort(short[] clip, TimeSpan gap, IAudioPort? inner = null)
    {
        if (clip is null || clip.Length == 0)
        {
            throw new ArgumentException("送る音が空です。", nameof(clip));
        }
        if (gap < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(gap), "無音の長さは 0 以上にしてください。");
        }
        _clip = clip;
        _gapSamples = (int)Math.Min(int.MaxValue / 2, Math.Round(gap.TotalSeconds * Tones.SampleRate));
        Inner = inner;
    }

    /// <summary>受けた音を渡す先。</summary>
    public IAudioPort? Inner { get; }

    /// <summary>最後まで流し終えた回数。</summary>
    public long Rounds => Interlocked.Read(ref _rounds);

    public bool ReadFrame(short[] frame)
    {
        lock (_lock)
        {
            var length = _clip.Length + _gapSamples;
            for (var i = 0; i < frame.Length; i++)
            {
                frame[i] = _position < _clip.Length ? _clip[_position] : (short)0;
                _position++;
                if (_position >= length)
                {
                    _position = 0;
                    Interlocked.Increment(ref _rounds);
                }
            }
        }
        return true;
    }

    public void Play(short[] samples) => Inner?.Play(samples);
}
