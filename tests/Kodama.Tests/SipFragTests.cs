using Kodama.Core;

namespace Kodama.Tests;

/// <summary>転送の進みの知らせ（NOTIFY の中身）の読み取り。</summary>
public class SipFragTests
{
    [Theory]
    [InlineData("SIP/2.0 200 OK", 200)]
    [InlineData("SIP/2.0 200 OK\r\n", 200)]
    [InlineData("SIP/2.0 100 Trying\r\n", 100)]
    [InlineData("SIP/2.0 180 Ringing", 180)]
    [InlineData("SIP/2.0 486 Busy Here\r\n", 486)]
    [InlineData("SIP/2.0 603 Decline", 603)]
    [InlineData("SIP/2.0 699 x", 699)]
    [InlineData("SIP/2.0 200", 200)]
    [InlineData("sip/2.0 503 Service Unavailable", 503)]
    [InlineData("  SIP/2.0 202 Accepted  ", 202)]
    [InlineData("\r\n\r\nSIP/2.0 404 Not Found\r\nTo: x", 404)]
    [InlineData("SIP/2.0  200 OK", 200)]
    public void 応答の番号を読む(string text, int expected)
    {
        Assert.Equal(expected, SipFrag.StatusOf(text));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("\r\n")]
    [InlineData("200 OK")]
    [InlineData("SIP/2.0")]
    [InlineData("SIP/2.0 ")]
    [InlineData("SIP/2.0 20")]
    [InlineData("SIP/2.0 2000 OK")]
    [InlineData("SIP/2.0 2x0 OK")]
    [InlineData("SIP/2.0 099 x")]
    [InlineData("SIP/2.0 700 x")]
    [InlineData("SIP/2.0 -20 x")]
    [InlineData("SIP/2.0 ２００ OK")]
    [InlineData("SIP/3.0 200 OK")]
    [InlineData("HTTP/1.1 200 OK")]
    [InlineData("INVITE sip:a@b SIP/2.0")]
    public void 読めないものは_null(string? text)
    {
        Assert.Null(SipFrag.StatusOf(text));
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 6, MemberType = typeof(FuzzTests))]
    public void でたらめな文字列でも_落ちずに_番号か_null_を返す(int seed)
    {
        var rng = new Random(seed);
        string[] pieces = ["SIP/2.0 ", "SIP/2.0", "200", "486", " OK", "\r\n", "\n", " ", "9", "\0", "sip/2.0 ", "１"];
        for (var i = 0; i < 5000; i++)
        {
            var text = new System.Text.StringBuilder();
            var count = rng.Next(0, 12);
            for (var k = 0; k < count; k++)
            {
                if (rng.Next(3) == 0) { text.Append((char)rng.Next(0, 0x3000)); }
                else { text.Append(pieces[rng.Next(pieces.Length)]); }
            }
            var code = SipFrag.StatusOf(text.ToString());
            Assert.True(code is null or (>= 100 and <= 699));
        }
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 3, MemberType = typeof(FuzzTests))]
    public void どの番号も_書いたとおりに読む(int seed)
    {
        var rng = new Random(seed);
        for (var code = 100; code <= 699; code++)
        {
            var reason = rng.Next(3) == 0 ? "" : " " + new string((char)rng.Next('A', 'z'), rng.Next(1, 20));
            Assert.Equal(code, SipFrag.StatusOf($"SIP/2.0 {code}{reason}\r\n"));
        }
    }
}
