using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>テスト音声を送る出入り口（ClipPort）と、声に似た試験用の音（TestClips）。</summary>
public class ClipPortTests : EngineTestBase
{
    public ClipPortTests(ITestOutputHelper output) : base(output) { }

    /// <summary>受けた音を数えるだけの出入り口。</summary>
    private sealed class CountingPort : IAudioPort
    {
        public int Played;
        public bool ReadFrame(short[] frame) => false;
        public void Play(short[] samples) => Interlocked.Add(ref Played, samples.Length);
    }

    [Fact]
    public void 音を流し終えると無音をはさみ_初めからくり返す()
    {
        // 無音 0.5 ミリ秒 = 4 サンプル（.NET Framework の FromMilliseconds はミリ秒に丸めるので、Ticks で作る）。
        var port = new ClipPort(new short[] { 1, 2, 3 }, TimeSpan.FromTicks(5000));
        var frame = new short[10];
        Assert.True(port.ReadFrame(frame));
        Assert.Equal(new short[] { 1, 2, 3, 0, 0, 0, 0, 1, 2, 3 }, frame);
        Assert.Equal(1, port.Rounds);

        Assert.True(port.ReadFrame(frame));
        Assert.Equal(new short[] { 0, 0, 0, 0, 1, 2, 3, 0, 0, 0 }, frame);
        Assert.Equal(2, port.Rounds);
    }

    [Fact]
    public void 無音なしでもくり返せる()
    {
        var port = new ClipPort(new short[] { 5, 6 }, TimeSpan.Zero);
        var frame = new short[5];
        port.ReadFrame(frame);
        Assert.Equal(new short[] { 5, 6, 5, 6, 5 }, frame);
    }

    [Fact]
    public void 受けた音は_中の出入り口に渡し_無ければ捨てる()
    {
        var inner = new CountingPort();
        var port = new ClipPort(new short[] { 1 }, TimeSpan.Zero, inner);
        Assert.Same(inner, port.Inner);
        port.Play(new short[160]);
        Assert.Equal(160, inner.Played);

        var alone = new ClipPort(new short[] { 1 }, TimeSpan.Zero);
        Assert.Null(alone.Inner);
        alone.Play(new short[160]);   // 例外を出さない。
    }

    [Fact]
    public void 空の音や_負の無音は_受け付けない()
    {
        Assert.Throws<ArgumentException>(() => new ClipPort(Array.Empty<short>(), TimeSpan.Zero));
        Assert.Throws<ArgumentException>(() => new ClipPort(null!, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ClipPort(new short[] { 1 }, TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public void 声に似た音は_大きさが変わり_息つぎがあり_識別トーンに聞こえない()
    {
        var clip = TestClips.SpeechLike(TimeSpan.FromSeconds(4));
        Assert.Equal(4 * Tones.SampleRate, clip.Length);
        Assert.Equal(clip, TestClips.SpeechLike(TimeSpan.FromSeconds(4)));
        Assert.NotEqual(clip, TestClips.SpeechLike(TimeSpan.FromSeconds(4), seed: 2));

        var levels = new List<double>();
        var tones = 0;
        for (var start = 0; start + Tones.FrameSamples <= clip.Length; start += Tones.FrameSamples)
        {
            var frame = clip.AsSpan(start, Tones.FrameSamples);
            if (Tones.Detect(frame, out var rms) is not null)
            {
                tones++;
            }
            levels.Add(rms < 1 ? -100 : 20 * Math.Log10(rms / 32768.0));
        }
        // 無音（息つぎ）があり、-30 dB より大きいところもあり、大きさに 15 dB 以上の幅がある。
        Assert.Contains(levels, l => l == -100);
        Assert.Contains(levels, l => l > -30);
        var voiced = levels.Where(l => l > -100).ToList();
        Assert.True(voiced.Max() - voiced.Min() > 15, $"大きさの幅: {voiced.Min():0}〜{voiced.Max():0} dB");
        Assert.True(tones < levels.Count / 10, $"識別トーンに聞こえたかたまり: {tones}/{levels.Count}");
        // 大きすぎない（割れない）。
        Assert.True(clip.Max(s => Math.Abs((int)s)) < 32767 / 2);
    }

    [Fact]
    public async Task 通話にテスト音声を付けると_相手に届き_波形の大きさが動く()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var port = new ClipPort(TestClips.SpeechLike(TimeSpan.FromSeconds(2)), TimeSpan.FromMilliseconds(300));
        a.Lines[0].AudioPort = port;
        await ConnectAsync(a, b);

        var deadline = DateTime.UtcNow + Wait;
        while (port.Rounds < 1)
        {
            Assert.True(DateTime.UtcNow < deadline, "テスト音声を 1 回流し終えない");
            await Task.Delay(50);
        }
        // b が受けた音の大きさは、一定でなく動く（識別トーンのような一本の帯にならない）。
        var received = b.Lines[0].ReceivedWave.Snapshot(200).Select(p => p.Rms).ToList();
        Assert.Contains(received, r => r > 1000);
        Assert.Contains(received, r => r < 50);
        Assert.Null(b.Audio!.HeardToneHz);
        Assert.Equal(0, a.Audio!.SendingToneHz);
    }
}
