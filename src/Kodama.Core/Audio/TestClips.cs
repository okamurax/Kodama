namespace Kodama.Core.Audio;

/// <summary>試験用の音（8 kHz・16 ビット・モノラル）。</summary>
public static class TestClips
{
    /// <summary>
    /// 声に似た音（音声合成が使えないときの代わり）。声の高さ（120〜220 Hz）と倍音を持つ「音節」を、
    /// 大きさと長さを変えながら並べ、ところどころに息つぎの無音をはさむ。どの識別トーンにも聞こえない。
    /// 同じ seed なら同じ音になる。
    /// </summary>
    public static short[] SpeechLike(TimeSpan length, int seed = 1)
    {
        var total = (int)Math.Max(Tones.FrameSamples, length.TotalSeconds * Tones.SampleRate);
        var samples = new short[total];
        var random = new Random(seed);
        var position = 0;
        while (position < total)
        {
            // 息つぎ（音節 4〜6 個に 1 回、0.2〜0.4 秒）。
            if (random.Next(5) == 0)
            {
                position += (int)(Tones.SampleRate * (0.2 + random.NextDouble() * 0.2));
                continue;
            }
            var syllable = (int)(Tones.SampleRate * (0.12 + random.NextDouble() * 0.16));
            var pitch = 120 + random.NextDouble() * 100;
            var glide = (random.NextDouble() - 0.5) * 40;               // 音節の中で、高さが少し動く。
            var amplitude = 32767 * Math.Pow(10, (-24 + random.NextDouble() * 16) / 20); // -24〜-8 dBFS
            double phase = 0;
            for (var i = 0; i < syllable && position + i < total; i++)
            {
                var t = (double)i / syllable;
                // 立ち上がりは速く、終わりはゆっくり。
                var envelope = Math.Min(1, t * 8) * Math.Pow(1 - t, 0.7);
                phase += 2 * Math.PI * (pitch + glide * t) / Tones.SampleRate;
                // 基本の高さと、小さくなっていく倍音（声らしい音色）。
                var value = Math.Sin(phase) + 0.6 * Math.Sin(2 * phase) + 0.35 * Math.Sin(3 * phase) + 0.2 * Math.Sin(5 * phase);
                samples[position + i] = (short)Math.Round(amplitude * envelope * value / 2.15);
            }
            position += syllable + (int)(Tones.SampleRate * random.NextDouble() * 0.04);
        }
        return samples;
    }
}
