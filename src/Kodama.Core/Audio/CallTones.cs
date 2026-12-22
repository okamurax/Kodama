namespace Kodama.Core.Audio;

/// <summary>
/// 通話の進み具合を知らせる音（16 kHz・16 ビット・モノラル）。日本の電話網の音に合わせる。
/// アナログの電話では交換機が流していた音だが、SIP では電話機が自分で作って鳴らす。
/// 大きさは -12 dBFS ほど（着信音より小さく、耳元で聞いてもうるさくない）。
/// </summary>
public static class CallTones
{
    public const int SampleRate = Ringtones.SampleRate;

    /// <summary>いちばん大きいところの振幅（-12 dBFS）。</summary>
    private const double Peak = 8192;

    /// <summary>
    /// 呼出音「プルルル」の 1 回分（3 秒。くり返して使う）。400 Hz を 16 Hz で揺らした音を 1 秒鳴らし、2 秒休む。
    /// </summary>
    public static short[] Ringback()
    {
        var samples = new short[SampleRate * 3];
        Write(samples, 0, 1.0, t => Math.Sin(2 * Math.PI * 400 * t) * (1 + 0.9 * Math.Sin(2 * Math.PI * 16 * t)) / 1.9);
        return samples;
    }

    /// <summary>話中音「ツー、ツー」（400 Hz を 0.5 秒鳴らし、0.5 秒休む。それを 3 回で 3 秒）。くり返さずに使う。</summary>
    public static short[] Busy()
    {
        var samples = new short[SampleRate * 3];
        for (var i = 0; i < 3; i++)
        {
            Write(samples, i, 0.5, t => Math.Sin(2 * Math.PI * 400 * t));
        }
        return samples;
    }

    /// <summary>
    /// 切断音「ピポッ」（自分で切ったとき）。660 Hz を 0.12 秒、少しあけて 440 Hz を 0.16 秒。下がる 2 音で「終わった」と分かる。
    /// 日本の電話網に決まった音は無い（受話器を置けば何も聞こえない）ので、ソフトフォンでよくある短い音にする。
    /// </summary>
    public static short[] Hangup()
    {
        var samples = new short[(int)(SampleRate * 0.35)];
        Write(samples, 0, 0.12, t => Math.Sin(2 * Math.PI * 660 * t));
        Write(samples, 0.17, 0.16, t => Math.Sin(2 * Math.PI * 440 * t));
        return samples;
    }

    /// <summary>start 秒から length 秒、音を書く。頭と終わりは 5 ミリ秒かけて大きさを変える（ぷつっと言わないように）。</summary>
    private static void Write(short[] samples, double start, double length, Func<double, double> wave)
    {
        var first = (int)(start * SampleRate);
        var count = (int)(length * SampleRate);
        for (var i = 0; i < count && first + i < samples.Length; i++)
        {
            var t = (double)i / SampleRate;
            var envelope = Math.Min(1, Math.Min(t, length - t) / 0.005);
            samples[first + i] = (short)Math.Round(Peak * envelope * wave(t));
        }
    }
}
