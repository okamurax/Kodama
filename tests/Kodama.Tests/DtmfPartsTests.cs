using Kodama.Core;
using Kodama.Core.Audio;

namespace Kodama.Tests;

/// <summary>DTMF の部品（知らせの列から 1 つ 1 つを数える・上限つきで覚える）。通話なしで確かめる。</summary>
public class DtmfPartsTests
{
    private static TimeSpan Ms(double ms) => TimeSpan.FromMilliseconds(ms);

    /// <summary>ふつうの DTMF 1 つぶんの知らせを流し、数えた数を返す。</summary>
    private static int Feed(DtmfTracker tracker, byte id, uint timestamp, ref double at, int progress = 6, int ends = 3)
    {
        var count = 0;
        for (var i = 0; i < progress; i++)
        {
            if (tracker.OnEvent(id, false, timestamp, Ms(at))) { count++; }
            at += 20;
        }
        for (var i = 0; i < ends; i++)
        {
            if (tracker.OnEvent(id, true, timestamp, Ms(at))) { count++; }
            at += 20;
        }
        return count;
    }

    [Fact]
    public void 一つの_DTMF_は_知らせが何個来ても_一つと数える()
    {
        var tracker = new DtmfTracker();
        var at = 0.0;
        Assert.Equal(1, Feed(tracker, 5, 1000, ref at));
    }

    [Fact]
    public void 最初の知らせで数える()
    {
        var tracker = new DtmfTracker();
        Assert.True(tracker.OnEvent(1, false, 1000, Ms(0)));
        Assert.False(tracker.OnEvent(1, false, 1000, Ms(20)));
        Assert.False(tracker.OnEvent(1, true, 1000, Ms(40)));
        Assert.False(tracker.OnEvent(1, true, 1000, Ms(60)));
    }

    [Fact]
    public void 同じ字が続いても_別々に数える()
    {
        var tracker = new DtmfTracker();
        var at = 0.0;
        var count = 0;
        for (uint i = 0; i < 10; i++)
        {
            count += Feed(tracker, 1, 1000 + (i * 1600), ref at);
            at += 60;
        }
        Assert.Equal(10, count);
    }

    [Fact]
    public void タイムスタンプが同じでも_終わりのあとの始まりは_次の_DTMF()
    {
        // 送り手によっては、続く DTMF のタイムスタンプが進まない。間が空いていれば別のもの。
        var tracker = new DtmfTracker();
        var at = 0.0;
        Assert.Equal(1, Feed(tracker, 1, 1000, ref at));
        at += DtmfTracker.EndRepeat.TotalMilliseconds;
        Assert.Equal(1, Feed(tracker, 1, 1000, ref at));
    }

    [Fact]
    public void 途中でタイムスタンプが変わっても_一つと数える()
    {
        var tracker = new DtmfTracker();
        Assert.True(tracker.OnEvent(7, false, 1000, Ms(0)));
        Assert.False(tracker.OnEvent(7, false, 1160, Ms(20)));
        Assert.False(tracker.OnEvent(7, false, 1320, Ms(40)));
        Assert.False(tracker.OnEvent(7, true, 1320, Ms(60)));
        Assert.False(tracker.OnEvent(7, true, 1320, Ms(80)));
    }

    [Fact]
    public void 終わりが届かなくても_次の_DTMF_を数える()
    {
        var tracker = new DtmfTracker();
        var at = 0.0;
        Assert.Equal(1, Feed(tracker, 3, 1000, ref at, ends: 0));
        // 違う字なら、すぐでも別のもの。
        Assert.Equal(1, Feed(tracker, 4, 5000, ref at));
        // 同じ字は、間が空けば別のもの。
        Assert.Equal(1, Feed(tracker, 9, 9000, ref at, ends: 0));
        at += DtmfTracker.Gap.TotalMilliseconds;
        Assert.Equal(1, Feed(tracker, 9, 20000, ref at));
    }

    [Fact]
    public void 始まりが届かなくても_終わりだけで数える()
    {
        var tracker = new DtmfTracker();
        var at = 0.0;
        Assert.Equal(1, Feed(tracker, 2, 1000, ref at, progress: 0));
        at += 200;
        Assert.Equal(1, Feed(tracker, 2, 3000, ref at, progress: 0));
        at += 200;
        Assert.Equal(1, Feed(tracker, 8, 5000, ref at, progress: 0, ends: 1));
    }

    [Fact]
    public void 終わりのあとに遅れて届いた知らせは_数えない()
    {
        var tracker = new DtmfTracker();
        Assert.True(tracker.OnEvent(6, false, 1000, Ms(0)));
        Assert.False(tracker.OnEvent(6, true, 1000, Ms(20)));
        Assert.False(tracker.OnEvent(6, false, 1000, Ms(21)));
        Assert.False(tracker.OnEvent(6, true, 1000, Ms(40)));
    }

    [Fact]
    public void 途中で字が変わったら_別の_DTMF()
    {
        var tracker = new DtmfTracker();
        Assert.True(tracker.OnEvent(1, false, 1000, Ms(0)));
        Assert.True(tracker.OnEvent(2, false, 1000, Ms(20)));
        Assert.False(tracker.OnEvent(2, true, 1000, Ms(40)));
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 6, MemberType = typeof(FuzzTests))]
    public void でたらめな数と長さの_DTMF_の列を_数え間違えない(int seed)
    {
        var rng = new Random(seed);
        for (var round = 0; round < 200; round++)
        {
            var tracker = new DtmfTracker();
            var at = rng.NextDouble() * 1e6;
            var timestamp = (uint)rng.Next();
            var tones = rng.Next(1, 30);
            var count = 0;
            for (var i = 0; i < tones; i++)
            {
                count += Feed(tracker, (byte)rng.Next(16), timestamp, ref at, progress: rng.Next(1, 12), ends: rng.Next(1, 4));
                at += rng.Next(40, 400);
                timestamp += (uint)rng.Next(160, 4000);
            }
            Assert.Equal(tones, count);
        }
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 6, MemberType = typeof(FuzzTests))]
    public void でたらめな知らせの列でも_落ちず_知らせの数より多くは数えない(int seed)
    {
        var rng = new Random(seed);
        var tracker = new DtmfTracker();
        var at = 0.0;
        var count = 0;
        const int Packets = 20_000;
        for (var i = 0; i < Packets; i++)
        {
            // 時刻は戻ることもある（順番が入れ替わって届いた、など）。
            at += rng.Next(5) == 0 ? -rng.Next(0, 500) : rng.Next(0, 500);
            var timestamp = rng.Next(3) == 0 ? (uint)rng.Next() : (uint)rng.Next(4);
            if (tracker.OnEvent((byte)rng.Next(256), rng.Next(2) == 0, timestamp, Ms(at))) { count++; }
        }
        Assert.InRange(count, 1, Packets);
    }

    // ---- 覚え書き ----

    [Fact]
    public void 字の並びは_RTP_イベントの番号の順()
    {
        var buffer = new DtmfBuffer(100);
        for (byte key = 0; key < 16; key++)
        {
            Assert.True(buffer.Append(key));
        }
        Assert.Equal("0123456789*#ABCD", buffer.ToString());
    }

    [Theory]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(255)]
    public void 字でない番号は_足さない(byte key)
    {
        var buffer = new DtmfBuffer(100);
        Assert.True(buffer.Append(1));
        Assert.False(buffer.Append(key));
        Assert.Equal("1", buffer.ToString());
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(Extension.MaxReceivedDtmf)]
    public void 上限を越えたら_古いものから捨てる(int max)
    {
        var buffer = new DtmfBuffer(max);
        var all = new System.Text.StringBuilder();
        for (var i = 0; i < max + 37; i++)
        {
            var key = (byte)(i * 7 % 16);
            buffer.Append(key);
            all.Append(DtmfBuffer.Keys[key]);
            var expected = all.Length <= max ? all.ToString() : all.ToString(all.Length - max, max);
            Assert.Equal(expected, buffer.ToString());
        }
        Assert.Equal(max, buffer.ToString().Length);

        buffer.Clear();
        Assert.Equal("", buffer.ToString());
        buffer.Append(11);
        Assert.Equal("#", buffer.ToString());
    }
}
