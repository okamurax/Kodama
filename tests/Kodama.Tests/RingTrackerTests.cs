using Kodama.Core;

namespace Kodama.Tests;

/// <summary>着信の鳴らし方を決める（RingTracker）。</summary>
public class RingTrackerTests
{
    private static readonly object Line201 = new();
    private static readonly object Line202 = new();
    private static readonly object Line201b = new();

    private static TimeSpan Ms(int ms) => TimeSpan.FromTicks(ms * TimeSpan.TicksPerMillisecond);

    [Fact]
    public void 鳴っていなければ鳴らさず_話していなければ着信音()
    {
        var tracker = new RingTracker();
        Assert.Equal(RingMode.Silent, tracker.Decide(new object[0], talking: false, Ms(0)));
        Assert.Equal(RingMode.Ring, tracker.Decide(new[] { Line201 }, talking: false, Ms(200)));
        Assert.Equal(RingMode.Ring, tracker.Decide(new[] { Line201, Line202 }, talking: false, Ms(400)));
        Assert.Equal(RingMode.Silent, tracker.Decide(new object[0], talking: false, Ms(600)));
    }

    [Fact]
    public void 一斉着信で1台が出たとき_ほかの台の残りの呼び出しでは知らせの音を鳴らさない()
    {
        var tracker = new RingTracker();
        Assert.Equal(RingMode.Ring, tracker.Decide(new[] { Line201, Line202 }, talking: false, Ms(0)));
        // 201 で出た。202 の呼び出しは、PBX が取り消すまで少し残る。
        Assert.Equal(RingMode.Silent, tracker.Decide(new[] { Line202 }, talking: true, Ms(200)));
        Assert.Equal(RingMode.Silent, tracker.Decide(new[] { Line202 }, talking: true, Ms(400)));
        Assert.Equal(RingMode.Silent, tracker.Decide(new object[0], talking: true, Ms(600)));
    }

    [Fact]
    public void 話している最中に鳴り始めた着信は_すぐ知らせの音()
    {
        var tracker = new RingTracker();
        Assert.Equal(RingMode.Silent, tracker.Decide(new object[0], talking: true, Ms(0)));
        Assert.Equal(RingMode.CallWaiting, tracker.Decide(new[] { Line201b }, talking: true, Ms(200)));
        // 通話が終わっても鳴っていれば、着信音に戻る。
        Assert.Equal(RingMode.Ring, tracker.Decide(new[] { Line201b }, talking: false, Ms(400)));
    }

    [Fact]
    public void 出る前から鳴っていた別の着信も_しばらく鳴り続ければ知らせの音()
    {
        var tracker = new RingTracker();
        tracker.Decide(new[] { Line201, Line202 }, talking: false, Ms(0));
        Assert.Equal(RingMode.Silent, tracker.Decide(new[] { Line202 }, talking: true, Ms(1000)));
        Assert.Equal(RingMode.Silent, tracker.Decide(new[] { Line202 }, talking: true, Ms(2999)));
        Assert.Equal(RingMode.CallWaiting, tracker.Decide(new[] { Line202 }, talking: true, Ms(3000)));
    }

    [Fact]
    public void 一度止んでから同じ枠でまた鳴れば_新しい着信として扱う()
    {
        var tracker = new RingTracker();
        tracker.Decide(new[] { Line202 }, talking: false, Ms(0));
        Assert.Equal(RingMode.Silent, tracker.Decide(new[] { Line202 }, talking: true, Ms(200)));
        Assert.Equal(RingMode.Silent, tracker.Decide(new object[0], talking: true, Ms(400)));
        // 話している最中に、同じ枠で別の着信が鳴り始めた。
        Assert.Equal(RingMode.CallWaiting, tracker.Decide(new[] { Line202 }, talking: true, Ms(600)));
    }
}
