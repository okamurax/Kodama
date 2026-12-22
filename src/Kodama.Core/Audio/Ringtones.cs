namespace Kodama.Core.Audio;

/// <summary>着信音の種類。</summary>
public enum RingtoneKind
{
    /// <summary>鳴らさない。</summary>
    Off,

    /// <summary>電子音「プルルル」（2 つの高さを速く行き来する音。1 秒鳴って 2 秒休む）。</summary>
    Trill,

    /// <summary>電子音「プルル、プルル」（短く 2 回ずつ）。</summary>
    DoubleTrill,

    /// <summary>チャイム「ピン、ポーン」。</summary>
    Chime,

    /// <summary>ベル（昔の電話機のベルに似た、金属を速く叩く音）。</summary>
    Bell,
}

/// <summary>
/// 着信音を作る（16 kHz・16 ビット・モノラル）。どれも 1 回分（鳴る部分と、その後の休み）で、くり返して使う。
/// 大きさは、いちばん大きいところで -6 dBFS ほど。音量は、鳴らす側で掛ける。
/// </summary>
public static class Ringtones
{
    /// <summary>着信音のサンプリング周波数。通話（8 kHz）より高くして、高い音もきれいに出す。</summary>
    public const int SampleRate = 16000;

    /// <summary>1 回分の長さ（どの着信音も 3 秒）。</summary>
    public static readonly TimeSpan Cycle = TimeSpan.FromSeconds(3);

    /// <summary>いちばん大きいところの振幅（-6 dBFS）。</summary>
    private const double Peak = 16384;

    private static readonly int CycleSamples = SampleRate * 3;

    /// <summary>画面に出す名前。</summary>
    public static string NameOf(RingtoneKind kind) => kind switch
    {
        RingtoneKind.Off => "鳴らさない",
        RingtoneKind.Trill => "電子音（プルルル）",
        RingtoneKind.DoubleTrill => "電子音（プルル、プルル）",
        RingtoneKind.Chime => "チャイム",
        RingtoneKind.Bell => "ベル",
        _ => kind.ToString(),
    };

    /// <summary>着信音の 1 回分。Off なら空。</summary>
    public static short[] Make(RingtoneKind kind) => kind switch
    {
        RingtoneKind.Off => Array.Empty<short>(),
        RingtoneKind.Trill => Trill((0.0, 1.0)),
        RingtoneKind.DoubleTrill => Trill((0.0, 0.4), (0.6, 0.4)),
        RingtoneKind.Chime => Chime(),
        RingtoneKind.Bell => Bell(),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "知らない着信音です。"),
    };

    /// <summary>
    /// 通話中に次の着信が来たことを知らせる音（「ピピッ」を 3 秒ごと）。話している声のじゃまにならないよう、短く小さめ。
    /// </summary>
    public static short[] CallWaiting()
    {
        var samples = new short[CycleSamples];
        foreach (var start in new[] { 0.0, 0.2 })
        {
            Burst(samples, start, 0.1, _ => 1000, Peak / 2);
        }
        return samples;
    }

    /// <summary>
    /// 電子音: 950 Hz と 1200 Hz を 1/32 秒ずつ行き来する（16 回/秒）。位相をつないで切り替えるので、ぷつぷつ言わない。
    /// </summary>
    private static short[] Trill(params (double Start, double Length)[] bursts)
    {
        var samples = new short[CycleSamples];
        foreach (var (start, length) in bursts)
        {
            Burst(samples, start, length, t => (int)(t * 32) % 2 == 0 ? 950 : 1200, Peak);
        }
        return samples;
    }

    /// <summary>
    /// start 秒から length 秒、高さが時間で変わる音を書く。頭は 5 ミリ秒、終わりは 20 ミリ秒かけて大きさを変える（ぷつっと言わないように）。
    /// </summary>
    private static void Burst(short[] samples, double start, double length, Func<double, double> hz, double amplitude)
    {
        var first = (int)(start * SampleRate);
        var count = (int)(length * SampleRate);
        double phase = 0;
        for (var i = 0; i < count && first + i < samples.Length; i++)
        {
            var t = (double)i / SampleRate;
            var envelope = Math.Min(1, Math.Min(t / 0.005, (length - t) / 0.02));
            phase += 2 * Math.PI * hz(t) / SampleRate;
            samples[first + i] = (short)Math.Round(amplitude * envelope * Math.Sin(phase));
        }
    }

    /// <summary>チャイム: 2 つの音（ミとド）を少しずらして鳴らす。どちらも倍音を持ち、だんだん小さくなる。</summary>
    private static short[] Chime()
    {
        var mix = new double[CycleSamples];
        foreach (var (start, hz) in new[] { (0.0, 1318.5), (0.55, 1046.5) })
        {
            var first = (int)(start * SampleRate);
            for (var i = 0; first + i < mix.Length && i < SampleRate * 2; i++)
            {
                var t = (double)i / SampleRate;
                var envelope = Math.Min(1, t / 0.005) * Math.Exp(-t / 0.35);
                var w = 2 * Math.PI * hz * t;
                mix[first + i] += envelope * (Math.Sin(w) + 0.3 * Math.Sin(2 * w) + 0.1 * Math.Sin(3 * w)) / 1.4;
            }
        }
        return Normalize(mix);
    }

    /// <summary>
    /// ベル: 1 秒のあいだ、ベルを 1 秒に 20 回叩く。叩くたびに響きが大きくなり、すぐに小さくなる。
    /// ベルらしい音色にするため、倍音の高さは整数倍からずらしている。
    /// </summary>
    private static short[] Bell()
    {
        var mix = new double[CycleSamples];
        var modes = new[] { (Hz: 1400.0, Gain: 1.0, Decay: 0.12), (Hz: 2800.0 * 1.05, Gain: 0.5, Decay: 0.08), (Hz: 1400 * 2.76, Gain: 0.3, Decay: 0.05) };
        var strikeEvery = SampleRate / 20;
        var ringing = SampleRate;              // 叩くのは最初の 1 秒だけ
        foreach (var (hz, gain, decay) in modes)
        {
            var level = 0.0;
            var fall = Math.Exp(-1.0 / (decay * SampleRate));
            for (var i = 0; i < mix.Length; i++)
            {
                if (i < ringing && i % strikeEvery == 0)
                {
                    level = Math.Min(1, level + 0.6);
                }
                level *= fall;
                mix[i] += gain * level * Math.Sin(2 * Math.PI * hz * i / SampleRate);
            }
        }
        return Normalize(mix);
    }

    /// <summary>いちばん大きいところを Peak にそろえて、16 ビットにする。</summary>
    private static short[] Normalize(double[] mix)
    {
        var max = mix.Max(Math.Abs);
        var scale = max > 0 ? Peak / max : 0;
        return mix.Select(v => (short)Math.Round(v * scale)).ToArray();
    }
}
