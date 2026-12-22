using Kodama.Core.Audio;

namespace Kodama.Tests;

/// <summary>着信音（Ringtones）。音の長さ・大きさ・休み・高さを確かめる。</summary>
public class RingtoneTests
{
    private const int Rate = Ringtones.SampleRate;

    public static IEnumerable<object[]> Sounding() =>
        Enum.GetValues(typeof(RingtoneKind)).Cast<RingtoneKind>().Where(k => k != RingtoneKind.Off).Select(k => new object[] { k });

    [Theory]
    [MemberData(nameof(Sounding))]
    public void どの着信音も3秒で_いちばん大きいところはマイナス6dBFSほど(RingtoneKind kind)
    {
        var clip = Ringtones.Make(kind);
        Assert.Equal(3 * Rate, clip.Length);
        var peak = clip.Max(s => Math.Abs((int)s));
        Assert.InRange(peak, 15000, 16385);
    }

    [Theory]
    [MemberData(nameof(Sounding))]
    public void どの着信音も_終わりの0点5秒はほぼ無音で_頭はぷつっと言わない(RingtoneKind kind)
    {
        var clip = Ringtones.Make(kind);
        Assert.True(RmsDb(clip, 2.5, 3.0) < -50, $"{kind} の終わりが鳴っている: {RmsDb(clip, 2.5, 3.0):0.0} dBFS");
        // くり返したとき、つなぎ目で大きく跳ばない（頭は 0 の近くから始まる）。
        Assert.InRange(Math.Abs((int)clip[0]), 0, 100);
        Assert.InRange(Math.Abs((int)clip[clip.Length - 1]), 0, 100);
    }

    [Theory]
    [MemberData(nameof(Sounding))]
    public void 同じ種類なら_いつも同じ音になる(RingtoneKind kind) =>
        Assert.Equal(Ringtones.Make(kind), Ringtones.Make(kind));

    [Fact]
    public void 鳴らさないは空()
    {
        Assert.Empty(Ringtones.Make(RingtoneKind.Off));
    }

    [Fact]
    public void プルルルは_950Hzと1200Hzを行き来して1秒鳴り_2秒休む()
    {
        var clip = Ringtones.Make(RingtoneKind.Trill);
        Assert.True(RmsDb(clip, 0.1, 0.9) > -12);
        Assert.True(RmsDb(clip, 1.1, 3.0) < -80);
        var low = Power(clip, 0.1, 0.9, 950);
        var high = Power(clip, 0.1, 0.9, 1200);
        var other = Power(clip, 0.1, 0.9, 600);
        Assert.True(low > other * 100 && high > other * 100, $"950 Hz {low:E2} / 1200 Hz {high:E2} / 600 Hz {other:E2}");
        // 1/32 秒ずつ切り替わる: 初めの 1/32 秒は 950 Hz、次の 1/32 秒は 1200 Hz。
        Assert.True(Power(clip, 0.005, 1.0 / 32, 950) > Power(clip, 0.005, 1.0 / 32, 1200) * 10);
        Assert.True(Power(clip, 1.0 / 32, 2.0 / 32, 1200) > Power(clip, 1.0 / 32, 2.0 / 32, 950) * 10);
    }

    [Fact]
    public void プルル_プルルは_0点4秒ずつ2回で_間に休みがある()
    {
        var clip = Ringtones.Make(RingtoneKind.DoubleTrill);
        Assert.True(RmsDb(clip, 0.05, 0.35) > -12);
        Assert.True(RmsDb(clip, 0.42, 0.58) < -80);
        Assert.True(RmsDb(clip, 0.65, 0.95) > -12);
        Assert.True(RmsDb(clip, 1.02, 3.0) < -80);
    }

    [Fact]
    public void チャイムは_ミが鳴ってからドが鳴る()
    {
        var clip = Ringtones.Make(RingtoneKind.Chime);
        // 初めはミ（1318.5 Hz）が強く、ドが鳴った後はド（1046.5 Hz）のほうが強い。
        Assert.True(Power(clip, 0.0, 0.3, 1318.5) > Power(clip, 0.0, 0.3, 1046.5) * 10);
        Assert.True(Power(clip, 0.6, 0.9, 1046.5) > Power(clip, 0.6, 0.9, 1318.5));
    }

    [Fact]
    public void ベルは_1秒鳴って_そのあと静かになる()
    {
        var clip = Ringtones.Make(RingtoneKind.Bell);
        Assert.True(RmsDb(clip, 0.1, 0.9) > -20);
        Assert.True(RmsDb(clip, 1.6, 3.0) < -50);
        Assert.True(Power(clip, 0.1, 0.9, 1400) > Power(clip, 0.1, 0.9, 700) * 100);
    }

    [Fact]
    public void 通話中の知らせは_小さめのピピッで_3秒ごと()
    {
        var clip = Ringtones.CallWaiting();
        Assert.Equal(3 * Rate, clip.Length);
        Assert.InRange(clip.Max(s => Math.Abs((int)s)), 7500, 8193);
        Assert.True(RmsDb(clip, 0.02, 0.08) > -20);
        Assert.True(RmsDb(clip, 0.11, 0.19) < -80);
        Assert.True(RmsDb(clip, 0.22, 0.28) > -20);
        Assert.True(RmsDb(clip, 0.31, 3.0) < -80);
    }

    [Fact]
    public void 名前はどれも違う()
    {
        var names = Enum.GetValues(typeof(RingtoneKind)).Cast<RingtoneKind>().Select(Ringtones.NameOf).ToList();
        Assert.Equal(names.Count, names.Distinct().Count());
        Assert.Equal("鳴らさない", Ringtones.NameOf(RingtoneKind.Off));
    }

    /// <summary>from 秒から to 秒までの大きさ（dBFS）。無音は -100。</summary>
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

    /// <summary>from 秒から to 秒までに含まれる、hz の高さの音の強さ（Goertzel 法）。</summary>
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
