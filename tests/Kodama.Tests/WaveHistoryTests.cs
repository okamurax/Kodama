using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>波形メーターのための、直近の音の波形（WaveHistory）。</summary>
public class WaveHistoryTests : EngineTestBase
{
    public WaveHistoryTests(ITestOutputHelper output) : base(output) { }

    /// <summary>テストで進める時計（ミリ秒）。</summary>
    private sealed class FakeClock
    {
        public double Ms = 1000;
        public TimeSpan Now() => TimeSpan.FromMilliseconds(Ms);
    }

    /// <summary>20 ミリ秒ぶん。前半は -100〜200、後半は -3000〜4000 の間を動く。</summary>
    private static short[] Frame()
    {
        var frame = new short[Tones.FrameSamples];
        for (var i = 0; i < frame.Length; i++)
        {
            var first = i < WaveHistory.BucketSamples;
            frame[i] = (short)(i % 2 == 0 ? (first ? 200 : 4000) : (first ? -100 : -3000));
        }
        return frame;
    }

    [Fact]
    public void 足した音は_10_ミリ秒ずつの高低になり_最後が今()
    {
        var clock = new FakeClock();
        var wave = new WaveHistory(clock.Now);
        wave.Add(Frame());

        var peaks = wave.Snapshot(5);
        Assert.Equal(5, peaks.Length);
        Assert.Equal(new WavePeak(-100, 200, 158), peaks[3]);
        Assert.Equal(new WavePeak(-3000, 4000, 3536), peaks[4]);
        Assert.Equal(default, peaks[0]);
    }

    [Fact]
    public void 少しくらいゆらいで届いても_続けて並ぶ()
    {
        var clock = new FakeClock();
        var wave = new WaveHistory(clock.Now);
        foreach (var ms in new[] { 0, 25, 38, 61, 80, 103 })
        {
            clock.Ms = 1000 + ms;
            wave.Add(Frame());
        }

        // 6 かたまり = 12 本。間に 0 が挟まらない。
        var peaks = wave.Snapshot(12);
        Assert.All(peaks, p => Assert.NotEqual(default, p));
    }

    [Fact]
    public void 音が来なければ_流れて平らになる()
    {
        var clock = new FakeClock();
        var wave = new WaveHistory(clock.Now);
        wave.Add(Frame());
        clock.Ms += 50;
        // ゆらぎの分（80 ミリ秒）までは、届くのを待つので、まだ見えている。
        Assert.Contains(wave.Snapshot(10), p => p != default);

        clock.Ms += 1000;
        Assert.All(wave.Snapshot(50), p => Assert.Equal(default, p));
    }

    [Fact]
    public void 間があいて届いた音は_今の位置に置き_間は_0()
    {
        var clock = new FakeClock();
        var wave = new WaveHistory(clock.Now);
        wave.Add(Frame());
        clock.Ms += 500;
        wave.Add(Frame());

        var peaks = wave.Snapshot(60);
        Assert.Equal(new WavePeak(-3000, 4000, 3536), peaks[59]);
        Assert.Equal(new WavePeak(-100, 200, 158), peaks[58]);
        Assert.All(peaks.Skip(10).Take(48), p => Assert.Equal(default, p));
        Assert.Equal(new WavePeak(-3000, 4000, 3536), peaks[9]);
        Assert.Equal(new WavePeak(-100, 200, 158), peaks[8]);
    }

    [Fact]
    public void 先へ進みすぎた音は_今の位置まで戻して上書きする()
    {
        var clock = new FakeClock();
        var wave = new WaveHistory(clock.Now);
        // 時計が止まったまま 20 かたまり（400 ミリ秒ぶん）来ても、今からゆらぎの分（8 本）を越えて先へは伸びない。
        for (var i = 0; i < 20; i++)
        {
            wave.Add(Frame());
        }
        clock.Ms += WaveHistory.BucketMs * 9;
        var peaks = wave.Snapshot(40);
        Assert.Contains(peaks, p => p != default);
        // 足したのは 40 本ぶんだが、残っているのは今の前後の 10 本だけ（古いほうは上書きされた）。
        Assert.Equal(10, peaks.Count(p => p != default));
    }

    [Fact]
    public void 本数は_0_から_上限まで()
    {
        var wave = new WaveHistory();
        Assert.Empty(wave.Snapshot(0));
        Assert.Empty(wave.Snapshot(-5));
        Assert.Equal(WaveHistory.Capacity, wave.Snapshot(100000).Length);
        Assert.All(wave.Snapshot(30), p => Assert.Equal(default, p));
        wave.Add(Array.Empty<short>());
        Assert.All(wave.Snapshot(30), p => Assert.Equal(default, p));
    }

    [Fact]
    public async Task 通話すると_送った音と受けた音の波形が残り_切ると平らになる()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);

        // 識別トーンの振幅は Tones.Amplitude。受けた側は G.711 を通るので少しずれる。
        static int Loudest(WaveHistory wave) => wave.Snapshot(50).Max(p => p.Peak);
        Assert.InRange(Loudest(a.Lines[0].SentWave), Tones.Amplitude - 200, Tones.Amplitude);
        Assert.InRange(Loudest(b.Lines[0].ReceivedWave), Tones.Amplitude - 400, Tones.Amplitude + 400);
        Assert.InRange(Loudest(a.Lines[0].ReceivedWave), Tones.Amplitude - 400, Tones.Amplitude + 400);
        // 大きさ（RMS）は、正弦波なので振幅の 1/√2 ほど。
        Assert.InRange(a.Lines[0].SentWave.Snapshot(20).Max(p => p.Rms), Tones.Amplitude * 0.65, Tones.Amplitude * 0.75);
        // 使っていない通話は平ら。
        Assert.Equal(0, Loudest(a.Lines[1].SentWave));

        await a.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        await Task.Delay(700);
        Assert.Equal(0, Loudest(a.Lines[0].SentWave));
        Assert.Equal(0, Loudest(b.Lines[0].ReceivedWave));
    }
}
