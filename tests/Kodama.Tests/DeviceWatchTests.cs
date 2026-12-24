using Kodama.Core.Audio;

namespace Kodama.Tests;

public class DeviceWatchTests
{
    private TimeSpan _now;
    private readonly DeviceWatch _watch;

    public DeviceWatchTests() => _watch = new DeviceWatch(TimeSpan.FromSeconds(3), () => _now);

    private void Pass(double seconds) => _now += TimeSpan.FromSeconds(seconds);

    [Fact]
    public void 音のやり取りが続いていれば_止まったとみなさない()
    {
        Assert.Null(_watch.Problem);
        _watch.Start();
        for (var i = 0; i < 10; i++)
        {
            Pass(2);
            Assert.Null(_watch.Problem);
            _watch.MicBeat();
            _watch.SpeakerBeat();
        }
    }

    [Theory]
    [InlineData(true, "スピーカー")]
    [InlineData(false, "マイク")]
    public void 片方だけ途絶えても_気づく(bool micAlive, string expected)
    {
        _watch.Start();
        for (var i = 0; i < 4; i++)
        {
            Pass(1);
            if (micAlive) _watch.MicBeat();
            else _watch.SpeakerBeat();
        }
        Assert.StartsWith(expected, _watch.Problem);
    }

    [Fact]
    public void 開いてから一度も音が来なくても_気づく()
    {
        _watch.Start();
        Pass(4);
        Assert.NotNull(_watch.Problem);
    }

    [Fact]
    public void 止まったと知らせてきたら_すぐ気づき_最初のわけを覚える()
    {
        _watch.Start();
        _watch.Stopped("マイク", new InvalidOperationException("NoDriver"));
        _watch.Stopped("スピーカー", null);
        _watch.MicBeat();
        Assert.Equal("マイクが止まった（NoDriver）", _watch.Problem);
    }
}
