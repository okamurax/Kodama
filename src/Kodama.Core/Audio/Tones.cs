namespace Kodama.Core.Audio;

/// <summary>
/// 識別トーン。電話機ごとに違う高さの音を送り、受けた側でどの高さかを当てることで、
/// 「誰の音が届いているか」を確かめる。
/// </summary>
public static class Tones
{
    /// <summary>音のサンプリング周波数（G.711）。</summary>
    public const int SampleRate = 8000;

    /// <summary>RTP 1 個ぶんの長さ（ミリ秒）。</summary>
    public const int FrameMs = 20;

    /// <summary>RTP 1 個ぶんのサンプルの数。</summary>
    public const int FrameSamples = SampleRate * FrameMs / 1000;

    /// <summary>送るトーンの大きさ（16 ビットの振幅。およそ -12 dBFS）。</summary>
    public const short Amplitude = 8000;

    /// <summary>
    /// 識別トーンに使える高さ（Hz）。互いに 200 Hz 離してあり、20 ミリ秒の音から見分けられる。
    /// </summary>
    public static IReadOnlyList<int> Table { get; } =
        [500, 700, 900, 1100, 1300, 1500, 1700, 1900, 2100, 2300, 2500, 2700, 2900, 3100];

    public static bool IsValid(int hz) => Table.Contains(hz);

    /// <summary>
    /// 保留音の高さ（Hz）。通話を保留にしている電話機は、識別トーンの代わりにこれを送る。
    /// 電話機の識別トーンには使えない。
    /// </summary>
    public const int HoldHz = 3300;

    /// <summary>当てられる高さ（識別トーンと保留音）。</summary>
    public static IReadOnlyList<int> Detectable { get; } = [.. Table, HoldHz];

    public static bool IsDetectable(int hz) => Detectable.Contains(hz);

    /// <summary>
    /// これより小さい音（16 ビットの実効値）は、無音として扱う（およそ -50 dBFS）。
    /// </summary>
    public const double SilenceRms = 100;

    /// <summary>トーンと見なす、音全体に占めるその高さの割合。</summary>
    public const double DominanceThreshold = 0.6;

    /// <summary>
    /// 音のひとかたまり（ふつうは 20 ミリ秒）が、表のどの高さのトーンかを当てる。
    /// 無音・雑音・表に無い高さ・2 つの音が混ざったものは null。
    /// </summary>
    public static int? Detect(ReadOnlySpan<short> samples) => Detect(samples, out _);

    /// <summary>当てるのと一緒に、音の大きさ（16 ビットの実効値）も返す。</summary>
    public static int? Detect(ReadOnlySpan<short> samples, out double rms)
    {
        rms = 0;
        var n = samples.Length;
        if (n == 0)
        {
            return null;
        }

        double sumSquares = 0;
        foreach (var s in samples)
        {
            sumSquares += (double)s * s;
        }
        rms = Math.Sqrt(sumSquares / n);
        if (rms < SilenceRms)
        {
            return null;
        }

        int? best = null;
        double bestShare = 0;
        foreach (var hz in Detectable)
        {
            // Goertzel: その高さの成分の強さ。純音なら share は 1 に近い。
            var coefficient = 2 * Math.Cos(2 * Math.PI * hz / SampleRate);
            double s1 = 0, s2 = 0;
            foreach (var x in samples)
            {
                var s0 = x + coefficient * s1 - s2;
                s2 = s1;
                s1 = s0;
            }
            var power = s1 * s1 + s2 * s2 - coefficient * s1 * s2;
            var share = 2 * power / (n * sumSquares);
            if (share > bestShare)
            {
                bestShare = share;
                best = hz;
            }
        }
        return bestShare >= DominanceThreshold ? best : null;
    }

    /// <summary>
    /// トーンを続けて作る。Next を呼ぶたびに、前の続きの音が出る（つなぎ目で途切れない）。
    /// </summary>
    public sealed class Generator
    {
        private readonly double _step;
        private double _phase;

        public int Hz { get; }

        public Generator(int hz)
        {
            if (hz <= 0 || hz >= SampleRate / 2)
            {
                throw new ArgumentOutOfRangeException(nameof(hz), hz, $"高さは 1〜{SampleRate / 2 - 1} Hz です。");
            }
            Hz = hz;
            _step = 2 * Math.PI * hz / SampleRate;
        }

        public short[] Next(int count = FrameSamples)
        {
            if (count < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(count), count, "0 以上にしてください。");
            }
            var samples = new short[count];
            for (var i = 0; i < count; i++)
            {
                samples[i] = (short)Math.Round(Amplitude * Math.Sin(_phase));
                _phase += _step;
                if (_phase >= 2 * Math.PI)
                {
                    _phase -= 2 * Math.PI;
                }
            }
            return samples;
        }
    }
}
