using System.Diagnostics;

namespace Kodama.Core.Audio;

/// <summary>
/// 波形の 1 本ぶん（<see cref="WaveHistory.BucketMs"/> の間の、いちばん低い値・いちばん高い値と、音の大きさ（実効値。RMS））。
/// </summary>
public readonly record struct WavePeak(short Min, short Max, short Rms)
{
    /// <summary>振幅のいちばん大きいところ（0〜32768）。</summary>
    public int Peak => Math.Max(-(int)Min, Max);
}

/// <summary>
/// 直近の音の波形（画面の波形メーター用）。音を <see cref="BucketMs"/> ずつに分け、その間のいちばん低い値と高い値、音の大きさを覚える。
/// 時計に合わせて進むので、音が来なければ、その間は 0（平らな線）になる。
/// 音はほかのスレッドから足してよい（どのメソッドも同時に呼んでよい）。
/// </summary>
public sealed class WaveHistory
{
    /// <summary>1 本ぶんの長さ（ミリ秒）。</summary>
    public const int BucketMs = 10;

    /// <summary>1 本ぶんのサンプル数。</summary>
    public const int BucketSamples = Tones.SampleRate * BucketMs / 1000;

    /// <summary>覚えておく本数（10 ミリ秒 × 1024 ≒ 10 秒）。</summary>
    public const int Capacity = 1024;

    /// <summary>
    /// 音の届き方のゆらぎを、これだけ（本数）まで許す。これより遅れて来た音は、間を 0 にして今の位置に置く。
    /// これより先へ進んだ音は、今の位置まで戻して上書きする（相手の時計が少し速いとき）。
    /// </summary>
    private const int Slack = 8;

    private static readonly Stopwatch SharedClock = Stopwatch.StartNew();

    private readonly Func<TimeSpan> _clock;
    private readonly object _lock = new();
    private readonly WavePeak[] _peaks = new WavePeak[Capacity];
    private readonly long[] _at = new long[Capacity];

    /// <summary>次に書く位置（本の番号。時計の 0 から数える）。</summary>
    private long _head;

    public WaveHistory() : this(() => SharedClock.Elapsed) { }

    /// <summary>時計を決めて作る（テスト用）。</summary>
    public WaveHistory(Func<TimeSpan> clock)
    {
        _clock = clock;
        for (var i = 0; i < Capacity; i++)
        {
            _at[i] = -1;
        }
    }

    private long Now => (long)(_clock().TotalMilliseconds / BucketMs);

    /// <summary>音を足す（ふつうは 20 ミリ秒ぶん）。</summary>
    public void Add(short[] samples)
    {
        if (samples.Length == 0)
        {
            return;
        }
        var count = (samples.Length + BucketSamples - 1) / BucketSamples;
        lock (_lock)
        {
            var now = Now;
            // この音は、今の位置で終わるはず。始まりがゆらぎを越えて遅れていれば、今の位置まで飛ぶ（間は 0）。
            // 進みすぎていれば戻す。
            var start = now + 1 - count;
            if (_head < start - Slack || _head > start + Slack)
            {
                _head = start;
            }
            for (var b = 0; b < count; b++)
            {
                short min = short.MaxValue, max = short.MinValue;
                double sum = 0;
                var from = b * BucketSamples;
                var end = Math.Min(samples.Length, from + BucketSamples);
                for (var i = from; i < end; i++)
                {
                    var s = samples[i];
                    if (s < min) min = s;
                    if (s > max) max = s;
                    sum += (double)s * s;
                }
                var rms = (short)Math.Min(short.MaxValue, Math.Round(Math.Sqrt(sum / (end - from))));
                var slot = (int)(_head % Capacity);
                _peaks[slot] = new WavePeak(min, max, rms);
                _at[slot] = _head;
                _head++;
            }
        }
    }

    /// <summary>
    /// 直近 count 本の波形（古い順。最後が今）。音が来ていない間は 0。
    /// count は <see cref="Capacity"/> まで。
    /// </summary>
    public WavePeak[] Snapshot(int count)
    {
        count = Math.Max(0, Math.Min(count, Capacity));
        var result = new WavePeak[count];
        lock (_lock)
        {
            // 今の位置からゆらぎの分だけ遅れたところを最後にする（届くのを待つ）。届いた音が先にあれば、そこまで見せる。
            var last = Math.Max(_head - 1, Now - Slack);
            for (var i = 0; i < count; i++)
            {
                var index = last - count + 1 + i;
                if (index < 0)
                {
                    continue;
                }
                var slot = (int)(index % Capacity);
                if (_at[slot] == index)
                {
                    result[i] = _peaks[slot];
                }
            }
        }
        return result;
    }
}
