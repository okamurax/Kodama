using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>呼出音と話中音（CallTones）、それをいつ鳴らすか（CallToneTracker）、通話の終わり方（Line.LastEndCause）。</summary>
public class CallToneTests : EngineTestBase
{
    public CallToneTests(ITestOutputHelper output) : base(output) { }

    private const int Rate = CallTones.SampleRate;

    // ---- 音 ----

    [Fact]
    public void 呼出音は_400Hzを16Hzで揺らして1秒鳴り_2秒休む()
    {
        var clip = CallTones.Ringback();
        Assert.Equal(3 * Rate, clip.Length);
        Assert.InRange(clip.Max(s => Math.Abs((int)s)), 7000, 8193);
        Assert.True(RmsDb(clip, 0.1, 0.9) > -24);
        Assert.True(RmsDb(clip, 1.01, 3.0) < -80);
        // 400 Hz と、揺らしてできる 384 Hz・416 Hz がある。ほかの高さはほとんど無い。
        var main = Power(clip, 0.0, 1.0, 400);
        Assert.True(Power(clip, 0.0, 1.0, 384) > main / 20);
        Assert.True(Power(clip, 0.0, 1.0, 416) > main / 20);
        Assert.True(main > Power(clip, 0.0, 1.0, 600) * 1000);
        // 16 Hz で揺れる: 1/64 秒ごとに大きいところと小さいところが入れ替わる。
        Assert.True(RmsDb(clip, 1.0 / 64 - 0.005, 1.0 / 64 + 0.005) > RmsDb(clip, 3.0 / 64 - 0.005, 3.0 / 64 + 0.005) + 10);
    }

    [Fact]
    public void 話中音は_400Hzを0点5秒鳴らして0点5秒休むのを3回()
    {
        var clip = CallTones.Busy();
        Assert.Equal(3 * Rate, clip.Length);
        for (var i = 0; i < 3; i++)
        {
            Assert.True(RmsDb(clip, i + 0.05, i + 0.45) > -16, $"{i} 回目が鳴っていない");
            Assert.True(RmsDb(clip, i + 0.51, i + 0.99) < -80, $"{i} 回目のあとが休んでいない");
        }
        Assert.True(Power(clip, 0.0, 0.5, 400) > Power(clip, 0.0, 0.5, 800) * 1000);
        Assert.InRange(Math.Abs((int)clip[0]), 0, 100);
    }

    [Fact]
    public void 切断音は_660Hzから440Hzに下がる短い2音()
    {
        var clip = CallTones.Hangup();
        Assert.Equal((int)(Rate * 0.35), clip.Length);
        Assert.True(Power(clip, 0.0, 0.12, 660) > Power(clip, 0.0, 0.12, 440) * 100);
        Assert.True(Power(clip, 0.17, 0.33, 440) > Power(clip, 0.17, 0.33, 660) * 100);
        Assert.True(RmsDb(clip, 0.125, 0.165) < -80);
        Assert.InRange(Math.Abs((int)clip[clip.Length - 1]), 0, 100);
    }

    // ---- いつ鳴らすか ----

    private static readonly object L1 = new();
    private static readonly object L2 = new();

    private static TimeSpan Ms(int ms) => TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond);

    private static CallToneLine[] One(CallState state, int ends = 0, CallEndCause cause = CallEndCause.None) =>
        new[] { new CallToneLine(L1, state, ends, cause) };

    [Fact]
    public void 発信して相手が鳴っている間は呼出音()
    {
        var t = new CallToneTracker();
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Idle), L1, false, Ms(0)));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Dialing), L1, false, Ms(200)));
        Assert.Equal(CallTone.Ringback, t.Decide(One(CallState.RingingOut), L1, false, Ms(400)));
        Assert.Equal(CallTone.Ringback, t.Decide(One(CallState.RingingOut), L1, false, Ms(5000)));
        // 相手が出たら止める。
        Assert.Equal(CallTone.None, t.Decide(One(CallState.InCall), L1, true, Ms(5200)));
    }

    [Fact]
    public void 相手側が音を流してきたら_その発信の間は呼出音を止める()
    {
        var t = new CallToneTracker();
        t.Decide(One(CallState.Dialing), L1, false, Ms(0));
        Assert.Equal(CallTone.Ringback, t.Decide(One(CallState.RingingOut), L1, false, Ms(200)));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.RingingOut), L1, true, Ms(400)));
        // 流れてくる音が途切れても（案内の切れ目など）、呼出音には戻さない。
        Assert.Equal(CallTone.None, t.Decide(One(CallState.RingingOut), L1, false, Ms(600)));
        // 次の発信では、また鳴らす。
        t.Decide(One(CallState.Idle, 1, CallEndCause.Local), L1, false, Ms(800));
        t.Decide(One(CallState.Dialing, 1, CallEndCause.Local), L1, false, Ms(1000));
        Assert.Equal(CallTone.Ringback, t.Decide(One(CallState.RingingOut, 1, CallEndCause.Local), L1, false, Ms(1200)));
    }

    [Fact]
    public void 声の通話でなければ呼出音は鳴らさない()
    {
        var t = new CallToneTracker();
        Assert.Equal(CallTone.None, t.Decide(One(CallState.RingingOut), null, false, Ms(0)));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.RingingOut), L2, false, Ms(200)));
    }

    [Theory]
    [InlineData(CallEndCause.Remote)]
    [InlineData(CallEndCause.Failed)]
    public void 相手が切ったか_つながらなかったら_3秒だけ話中音(CallEndCause cause)
    {
        var t = new CallToneTracker();
        t.Decide(One(CallState.InCall), L1, false, Ms(0));
        Assert.Equal(CallTone.Busy, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(200)));
        Assert.Equal(CallTone.Busy, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(3100)));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(3200)));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(9000)));
    }

    [Theory]
    [InlineData(CallEndCause.Local)]
    [InlineData(CallEndCause.Transferred)]
    public void 自分で切ったか転送したら_話中音ではなく短い切断音(CallEndCause cause)
    {
        var t = new CallToneTracker();
        t.Decide(One(CallState.InCall), L1, false, Ms(0));
        Assert.Equal(CallTone.Hangup, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(200)));
        Assert.Equal(CallTone.Hangup, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(500)));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Idle, 1, cause), L1, false, Ms(600)));
    }

    [Fact]
    public void 発信を取り消しても切断音()
    {
        var t = new CallToneTracker();
        Assert.Equal(CallTone.Ringback, t.Decide(One(CallState.RingingOut), L1, false, Ms(0)));
        Assert.Equal(CallTone.Hangup, t.Decide(One(CallState.Idle, 1, CallEndCause.Local), L1, false, Ms(200)));
    }

    [Fact]
    public void 着信を断っても_何も鳴らさない()
    {
        var t = new CallToneTracker();
        t.Decide(One(CallState.RingingIn), L1, false, Ms(0));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Idle, 1, CallEndCause.Local), L1, false, Ms(200)));
    }

    [Fact]
    public void つながらなかった発信は_呼出音から話中音に変わる()
    {
        var t = new CallToneTracker();
        Assert.Equal(CallTone.Ringback, t.Decide(One(CallState.RingingOut), L1, false, Ms(0)));
        Assert.Equal(CallTone.Busy, t.Decide(One(CallState.Idle, 1, CallEndCause.Failed), L1, false, Ms(200)));
    }

    [Fact]
    public void 着信のまま終わったら_話中音は鳴らさない()
    {
        var t = new CallToneTracker();
        t.Decide(One(CallState.RingingIn), L1, false, Ms(0));
        Assert.Equal(CallTone.None, t.Decide(One(CallState.Idle, 1, CallEndCause.Remote), L1, false, Ms(200)));
    }

    [Fact]
    public void 声の通話でない枠が終わっても_話中音は鳴らさない()
    {
        var t = new CallToneTracker();
        var lines = new[] { new CallToneLine(L1, CallState.InCall, 0, CallEndCause.None), new CallToneLine(L2, CallState.Holding, 0, CallEndCause.None) };
        t.Decide(lines, L1, false, Ms(0));
        lines = new[] { new CallToneLine(L1, CallState.InCall, 0, CallEndCause.None), new CallToneLine(L2, CallState.Idle, 1, CallEndCause.Remote) };
        Assert.Equal(CallTone.None, t.Decide(lines, L1, false, Ms(200)));
    }

    [Fact]
    public void 話中音の途中で新しく着信や発信があれば_話中音をやめる()
    {
        var t = new CallToneTracker();
        t.Decide(One(CallState.InCall), L1, false, Ms(0));
        Assert.Equal(CallTone.Busy, t.Decide(One(CallState.Idle, 1, CallEndCause.Remote), L1, false, Ms(200)));
        var lines = new[] { new CallToneLine(L1, CallState.Idle, 1, CallEndCause.Remote), new CallToneLine(L2, CallState.RingingIn, 0, CallEndCause.None) };
        Assert.Equal(CallTone.None, t.Decide(lines, L1, false, Ms(400)));
    }

    // ---- 通話の終わり方 ----

    [Fact]
    public async Task 終わり方の種類と回数が残る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        Assert.Equal(CallEndCause.None, a.Lines[0].LastEndCause);
        Assert.Equal(0, a.Lines[0].EndCount);

        // b が切る: a は相手が切った、b は自分で切った。
        a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        await a.WaitForStateAsync(CallState.InCall, Wait);
        await b.HangupAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(CallEndCause.Remote, a.Lines[0].LastEndCause);
        Assert.Equal(CallEndCause.Local, b.Lines[0].LastEndCause);
        Assert.Equal(1, a.Lines[0].EndCount);
        Assert.Equal(1, b.Lines[0].EndCount);

        // b が着信を断る: a はつながらなかった（486）、b は自分で断った。
        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.HangupAsync();
        Assert.False(await dial.WaitAsync(Wait));
        await a.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(CallEndCause.Failed, a.Lines[0].LastEndCause);
        Assert.Equal(CallEndCause.Local, b.Lines[0].LastEndCause);
        Assert.Equal(2, a.Lines[0].EndCount);

        // a が鳴っている間に取り消す: a は自分で、b は相手が（出る前に）切った。
        a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.WaitForStateAsync(CallState.RingingOut, Wait);
        await a.HangupAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(CallEndCause.Local, a.Lines[0].LastEndCause);
        Assert.Equal(CallEndCause.Remote, b.Lines[0].LastEndCause);
        Assert.Equal(3, a.Lines[0].EndCount);
        Assert.Equal(3, b.Lines[0].EndCount);
    }

    private static double RmsDb(short[] clip, double from, double to)
    {
        int a = (int)(from * Rate), b = (int)(to * Rate);
        double sum = 0;
        for (var i = a; i < b; i++)
        {
            sum += (double)clip[i] * clip[i];
        }
        var rms = Math.Sqrt(sum / (b - a));
        return rms < 1e-9 ? -100 : 20 * Math.Log10(rms / short.MaxValue);
    }

    private static double Power(short[] clip, double from, double to, double hz)
    {
        int a = (int)(from * Rate), b = (int)(to * Rate);
        var coefficient = 2 * Math.Cos(2 * Math.PI * hz / Rate);
        double s1 = 0, s2 = 0;
        for (var i = a; i < b; i++)
        {
            var s0 = clip[i] + coefficient * s1 - s2;
            s2 = s1;
            s1 = s0;
        }
        return (s1 * s1 + s2 * s2 - coefficient * s1 * s2) / ((double)(b - a) * (b - a));
    }
}
