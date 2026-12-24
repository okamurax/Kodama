using System.Net;
using Kodama.Core;

namespace Kodama.Tests;

public class BindWatchTests
{
    private static readonly IPAddress Lan = IPAddress.Parse("192.0.2.10");
    private static readonly IPAddress Other = IPAddress.Parse("192.0.2.20");

    [Fact]
    public void アドレスが変わらなければ_何もしない()
    {
        var watch = new BindWatch(Lan, Lan);
        for (var i = 0; i < 3; i++)
        {
            Assert.False(watch.Update([Lan, Other]));
            Assert.False(watch.IsLost);
            Assert.False(watch.ShouldReturn);
        }
    }

    [Fact]
    public void 消えたら_1_回だけ知らせ_ほかのアドレスには勝手に移らない()
    {
        var watch = new BindWatch(Lan, Lan);
        Assert.False(watch.Update([Lan]));
        Assert.True(watch.Update([Other]));
        Assert.True(watch.IsLost);
        Assert.False(watch.ShouldReturn);
        Assert.False(watch.Update([Other]));
        Assert.False(watch.Update([]));
        Assert.True(watch.IsLost);
        Assert.False(watch.ShouldReturn);
    }

    [Fact]
    public void 消えたアドレスが戻ったら_足し直すまで知らせ続ける()
    {
        var watch = new BindWatch(Lan, Lan);
        watch.Update([]);
        Assert.False(watch.Update([Lan]));
        Assert.False(watch.IsLost);
        Assert.True(watch.ShouldReturn);
        // 通話中などですぐに足し直せなくても、忘れない。
        watch.Update([Lan]);
        Assert.True(watch.ShouldReturn);
        // 足し直す前にまた消えたら、もう一度知らせる。
        Assert.True(watch.Update([]));
        Assert.False(watch.ShouldReturn);
    }

    [Fact]
    public void 起動したときに無かったアドレスが_あとから付いたら_足し直す()
    {
        var watch = new BindWatch(Lan, IPAddress.Loopback);
        Assert.False(watch.Update([Other]));
        Assert.False(watch.IsLost);
        Assert.False(watch.ShouldReturn);
        Assert.False(watch.Update([Other, Lan]));
        Assert.True(watch.ShouldReturn);
    }

    [Fact]
    public void この_PC_の中だけで待ち受けているなら_ネットワークが切れても関係ない()
    {
        var watch = new BindWatch(IPAddress.Loopback, IPAddress.Loopback);
        Assert.False(watch.Update([]));
        Assert.False(watch.IsLost);
        Assert.False(watch.ShouldReturn);
    }
}
