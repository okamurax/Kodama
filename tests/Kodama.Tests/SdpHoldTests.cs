using Kodama.Core;

namespace Kodama.Tests;

/// <summary>SDP の音声の向きの読み取り（相手が保留にしているかの判断のもと）。</summary>
public class SdpHoldTests
{
    private static string Sdp(string? session, params (string Media, string? Direction)[] media)
    {
        var lines = new List<string> { "v=0", "o=- 1 0 IN IP4 192.0.2.1", "s=-", "c=IN IP4 192.0.2.1", "t=0 0" };
        if (session != null) { lines.Add("a=" + session); }
        foreach (var (m, direction) in media)
        {
            lines.Add($"m={m} 40000 RTP/AVP 0");
            lines.Add("a=rtpmap:0 PCMU/8000");
            if (direction != null) { lines.Add("a=" + direction); }
        }
        return string.Join("\r\n", lines) + "\r\n";
    }

    [Theory]
    [InlineData("sendrecv", SdpDirection.SendRecv)]
    [InlineData("sendonly", SdpDirection.SendOnly)]
    [InlineData("recvonly", SdpDirection.RecvOnly)]
    [InlineData("inactive", SdpDirection.Inactive)]
    [InlineData(null, SdpDirection.SendRecv)]
    public void 音声の向きの行を読む(string? direction, SdpDirection expected)
    {
        Assert.Equal(expected, SdpHold.DirectionOf(Sdp(null, ("audio", direction))));
        // 行の終わりが LF だけでも読む。
        Assert.Equal(expected, SdpHold.DirectionOf(Sdp(null, ("audio", direction)).Replace("\r\n", "\n")));
    }

    [Fact]
    public void 音声に向きの行が無ければ_全体の向きを使う()
    {
        Assert.Equal(SdpDirection.SendOnly, SdpHold.DirectionOf(Sdp("sendonly", ("audio", null))));
        Assert.Equal(SdpDirection.Inactive, SdpHold.DirectionOf(Sdp("inactive", ("audio", null))));
    }

    [Fact]
    public void 音声の向きは_全体の向きより優先する()
    {
        Assert.Equal(SdpDirection.SendRecv, SdpHold.DirectionOf(Sdp("sendonly", ("audio", "sendrecv"))));
        Assert.Equal(SdpDirection.SendOnly, SdpHold.DirectionOf(Sdp("sendrecv", ("audio", "sendonly"))));
    }

    [Fact]
    public void ほかの種類の向きは_音声の向きにしない()
    {
        Assert.Equal(SdpDirection.SendRecv, SdpHold.DirectionOf(Sdp(null, ("video", "sendonly"), ("audio", null))));
        Assert.Equal(SdpDirection.SendOnly, SdpHold.DirectionOf(Sdp(null, ("video", "inactive"), ("audio", "sendonly"))));
        Assert.Equal(SdpDirection.RecvOnly, SdpHold.DirectionOf(Sdp(null, ("audio", "recvonly"), ("video", "inactive"))));
        // 音声が無ければ、全体の向き（無ければ SendRecv）。
        Assert.Equal(SdpDirection.SendRecv, SdpHold.DirectionOf(Sdp(null, ("video", "sendonly"))));
        Assert.Equal(SdpDirection.Inactive, SdpHold.DirectionOf(Sdp("inactive", ("video", "sendonly"))));
    }

    [Fact]
    public void 音声が二つあれば_最初のものを使う()
    {
        Assert.Equal(SdpDirection.SendOnly, SdpHold.DirectionOf(Sdp(null, ("audio", "sendonly"), ("audio", "sendrecv"))));
        Assert.Equal(SdpDirection.SendRecv, SdpHold.DirectionOf(Sdp(null, ("audio", null), ("audio", "sendonly"))));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\r\n\r\n")]
    [InlineData("これは SDP ではない")]
    [InlineData("a=sendonlyx")]
    [InlineData("xa=sendonly")]
    [InlineData("a=SENDONLY")]
    [InlineData("a=send only")]
    [InlineData("m=audio")]
    public void 読めないものは_SendRecv(string? sdp)
    {
        Assert.Equal(SdpDirection.SendRecv, SdpHold.DirectionOf(sdp));
    }

    [Fact]
    public void 行の前後の空白は気にしない()
    {
        Assert.Equal(SdpDirection.SendOnly, SdpHold.DirectionOf("m=audio 1 RTP/AVP 0\r\n  a=sendonly  \r\n"));
    }

    [Theory]
    [InlineData(SdpDirection.SendRecv, false)]
    [InlineData(SdpDirection.RecvOnly, false)]
    [InlineData(SdpDirection.SendOnly, true)]
    [InlineData(SdpDirection.Inactive, true)]
    public void 保留は_送るだけ_か_送りも受けもしない(SdpDirection direction, bool holding)
    {
        Assert.Equal(holding, SdpHold.IsHolding(direction));
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 6, MemberType = typeof(FuzzTests))]
    public void でたらめな文字列でも_落ちずに_どれかの向きを返す(int seed)
    {
        var rng = new Random(seed);
        string[] pieces =
        [
            "a=sendonly", "a=recvonly", "a=inactive", "a=sendrecv", "m=audio 1 RTP/AVP 0", "m=video 2 RTP/AVP 96",
            "m=", "a=", "\r\n", "\n", "\r", " ", "\0", "v=0", "a=sendonly\0", "\t", "＝",
        ];
        for (var i = 0; i < 3000; i++)
        {
            var text = new System.Text.StringBuilder();
            var count = rng.Next(0, 30);
            for (var k = 0; k < count; k++)
            {
                if (rng.Next(4) == 0)
                {
                    text.Append((char)rng.Next(0, 0x3000));
                }
                else
                {
                    text.Append(pieces[rng.Next(pieces.Length)]);
                    if (rng.Next(2) == 0) { text.Append("\r\n"); }
                }
            }
            var direction = SdpHold.DirectionOf(text.ToString());
            Assert.True(Enum.IsDefined(typeof(SdpDirection), direction));
        }
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 4, MemberType = typeof(FuzzTests))]
    public void でたらめに組んだ_SDP_でも_決めたとおりの向きを読む(int seed)
    {
        var rng = new Random(seed);
        string?[] directions = [null, "sendrecv", "sendonly", "recvonly", "inactive"];
        for (var i = 0; i < 2000; i++)
        {
            var session = directions[rng.Next(directions.Length)];
            var media = Enumerable.Range(0, rng.Next(0, 4))
                .Select(_ => (rng.Next(3) == 0 ? "video" : "audio", directions[rng.Next(directions.Length)]))
                .ToArray();

            var firstAudio = media.Where(m => m.Item1 == "audio").Select(m => (string?[])[m.Item2]).FirstOrDefault();
            var expectedText = (firstAudio != null ? firstAudio[0] : null) ?? session ?? "sendrecv";
            var expected = expectedText switch
            {
                "sendonly" => SdpDirection.SendOnly,
                "recvonly" => SdpDirection.RecvOnly,
                "inactive" => SdpDirection.Inactive,
                _ => SdpDirection.SendRecv,
            };
            Assert.Equal(expected, SdpHold.DirectionOf(Sdp(session, media)));
        }
    }
}
