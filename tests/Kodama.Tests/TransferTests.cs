using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>ブラインド転送（転送先が出るのを待たずに、通話の相手を渡す）。</summary>
public class TransferTests(ITestOutputHelper output) : EngineTestBase(output)
{
    private const string Done = "転送が済んだ（相手が通話を引き取った）";

    /// <summary>a と b が通話中、c は待ち受け。</summary>
    private async Task<(Phone A, Phone B, Phone C)> ThreeAsync()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
        return (a, b, c);
    }

    private static async Task TalkingAsync(Phone x, Phone y)
    {
        await x.WaitForStateAsync(CallState.InCall, Wait);
        await y.WaitForStateAsync(CallState.InCall, Wait);
        await x.WaitToHearAsync(y, Wait);
        await y.WaitToHearAsync(x, Wait);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 転送すると_相手は転送先とつながり_自分は待ち受けに戻る(bool callerTransfers)
    {
        var (a, b, c) = await ThreeAsync();
        // 転送を頼む側（かけた側でも、受けた側でもよい）と、転送される側。
        var (from, moved) = callerTransfers ? (a, b) : (b, a);

        var transfer = from.TransferAsync("103");
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        // 転送先には、転送された電話機からの着信として届く。
        Assert.Equal(moved.Uri, c.RemoteParty);
        await c.AnswerAsync();

        Assert.True(await transfer.WaitAsync(Wait));
        await from.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(Done, from.LastEndReason);
        await TalkingAsync(moved, c);
        Assert.Equal(c.Uri, moved.RemoteParty);

        // 転送のあとの通話は、普通に切れる。
        await c.HangupAsync();
        await moved.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", moved.LastEndReason);
        Assert.Equal(CallState.Idle, from.State);
    }

    [Fact]
    public async Task 転送先が断ると_元の相手との通話に戻る()
    {
        var (a, b, c) = await ThreeAsync();

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        // 転送先が鳴っている間、転送を頼んだ側は、保留にされて待っている。
        await b.WaitForStateAsync(CallState.Held, Wait);
        await c.HangupAsync();

        await TalkingAsync(a, b);
        Assert.Equal(b.Uri, a.RemoteParty);
        Assert.Equal(CallState.Idle, c.State);
        Assert.Contains(Engine.Events, e => e.Phone == "102" && e.Text.StartsWith("転送先につながらなかった"));

        // そのあと相手が切ったら、転送が済んだことにはしない。
        await a.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", b.LastEndReason);
    }

    [Fact]
    public async Task 転送先が話し中なら_元の相手との通話に戻り_もう一度転送できる()
    {
        var (a, b, c) = await ThreeAsync();
        var d = Engine.AddPhone("104");
        var e = Engine.AddPhone("105");
        await ConnectAsync(c, d);

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await Task.Delay(500);
        await TalkingAsync(a, b);

        // 空いている電話機へ、もう一度。
        Assert.True(await b.TransferAsync("105").WaitAsync(Wait));
        await e.WaitForStateAsync(CallState.RingingIn, Wait);
        await e.AnswerAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(Done, b.LastEndReason);
        await TalkingAsync(a, e);
        Assert.Equal(CallState.InCall, c.State);
        Assert.Equal(CallState.InCall, d.State);
    }

    [Fact]
    public async Task 相手自身へ転送しようとすると_相手が断り_通話は続く()
    {
        var (a, b, _) = await ThreeAsync();

        Assert.False(await b.TransferAsync("101").WaitAsync(Wait));

        await Task.Delay(300);
        await TalkingAsync(a, b);
        await a.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", b.LastEndReason);
    }

    [Fact]
    public async Task 保留にしてから転送できる()
    {
        var (a, b, c) = await ThreeAsync();
        await b.HoldAsync();
        await a.WaitForStateAsync(CallState.Held, Wait);
        await a.WaitForToneAsync(Tones.HoldHz, Wait);

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();

        await b.WaitForStateAsync(CallState.Idle, Wait);
        // 転送先との通話は、保留ではない。
        await TalkingAsync(a, c);
    }

    [Fact]
    public async Task 転送のあとの通話でも_保留と_DTMF_が使える()
    {
        var (a, b, c) = await ThreeAsync();
        await a.SendDtmfAsync("9");
        await b.WaitForDtmfAsync("9", Wait);
        await b.SendDtmfAsync("8");
        await a.WaitForDtmfAsync("8", Wait);

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        await TalkingAsync(a, c);

        // 前の相手から受けた DTMF は、持ち越さない。
        Assert.Equal("", a.ReceivedDtmf);
        await a.SendDtmfAsync("12");
        Assert.Equal("12", await c.WaitForDtmfAsync("12", Wait));
        await c.SendDtmfAsync("#");
        Assert.Equal("#", await a.WaitForDtmfAsync("#", Wait));

        await a.HoldAsync();
        await c.WaitForStateAsync(CallState.Held, Wait);
        await c.WaitForToneAsync(Tones.HoldHz, Wait);
        await a.ResumeAsync();
        await TalkingAsync(a, c);

        await c.HoldAsync();
        await a.WaitForStateAsync(CallState.Held, Wait);
        await c.ResumeAsync();
        await TalkingAsync(a, c);
    }

    [Fact]
    public async Task 転送された通話を_さらに転送できる()
    {
        var (a, b, c) = await ThreeAsync();
        var d = Engine.AddPhone("104");

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        await TalkingAsync(a, c);

        // 転送された側が、次の転送を頼む。
        Assert.True(await a.TransferAsync("104").WaitAsync(Wait));
        await d.WaitForStateAsync(CallState.RingingIn, Wait);
        await d.AnswerAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await TalkingAsync(c, d);

        // 転送先だった側も、転送を頼める。
        Assert.True(await c.TransferAsync("102").WaitAsync(Wait));
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        await c.WaitForStateAsync(CallState.Idle, Wait);
        await TalkingAsync(d, b);
    }

    /// <summary>転送で相手が替わったあとの通話でも、次の転送先が話し中なら、保留のまま残らずに元の通話へ戻る。</summary>
    [Fact]
    public async Task 転送された通話の_次の転送先が話し中なら_元の相手との通話に戻る()
    {
        var (a, b, c) = await ThreeAsync();
        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        await TalkingAsync(a, c);
        await b.WaitForStateAsync(CallState.Idle, Wait);
        var d = Engine.AddPhone("104");
        await ConnectAsync(b, d);

        Assert.True(await a.TransferAsync("104").WaitAsync(Wait));
        var deadline = DateTime.UtcNow + Wait;
        while (!Engine.Events.Any(e => e.Phone == "103" && e.Text.StartsWith("転送先につながらなかった")) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(20);
        }
        await Task.Delay(300);

        await TalkingAsync(a, c);
        // もう一度、空いている先へ転送できる。
        await d.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.True(await a.TransferAsync("104").WaitAsync(Wait));
        await d.WaitForStateAsync(CallState.RingingIn, Wait);
        await d.AnswerAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await TalkingAsync(c, d);
    }

    [Fact]
    public async Task 転送先が鳴っている間に_頼んだ側が切っても_転送先が出ればつながる()
    {
        var (a, b, c) = await ThreeAsync();

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.HangupAsync();
        Assert.Equal(CallState.Idle, b.State);
        await Task.Delay(200);
        await c.AnswerAsync();

        await TalkingAsync(a, c);
        Assert.Equal(CallState.Idle, b.State);
    }

    [Fact]
    public async Task 転送先が鳴っている間に_頼んだ側が切り_転送先も断ると_待ち受けに戻る()
    {
        var (a, b, c) = await ThreeAsync();

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.HangupAsync();
        await Task.Delay(200);
        await c.HangupAsync();

        await a.WaitForStateAsync(CallState.Idle, Wait);
        await SettleAsync(a, b, c);
        // そのあとも普通に通話できる。
        await ConnectAsync(a, b);
        await TalkingAsync(a, b);
    }

    [Fact]
    public async Task 転送先が鳴っている間に_転送される側が切ると_みな待ち受けに戻る()
    {
        var (a, b, c) = await ThreeAsync();

        Assert.True(await b.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.HangupAsync();

        await b.WaitForStateAsync(CallState.Idle, Wait);
        await c.WaitForStateAsync(CallState.Idle, Wait);
        // 転送は成り立っていない。
        Assert.Equal("相手が切った", b.LastEndReason);
        Assert.Equal("着信: 相手が出る前に切った", c.LastEndReason);
        await SettleAsync(a, b, c);
        await ConnectAsync(c, a);
        await TalkingAsync(c, a);
    }

    [Fact]
    public async Task つながっていなければ_転送できない()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        Engine.AddPhone("103");
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.TransferAsync("103"));

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.TransferAsync("103"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.TransferAsync("103"));
        await a.HangupAsync();
        Assert.False(await dial.WaitAsync(Wait));
    }

    [Theory]
    [InlineData("999", typeof(InvalidOperationException))]             // 知らない番号
    [InlineData("102", typeof(InvalidOperationException))]             // 自分
    [InlineData("", typeof(ArgumentException))]
    [InlineData(" ", typeof(ArgumentException))]
    [InlineData("1 0 3", typeof(ArgumentException))]
    [InlineData("sips:103@127.0.0.1", typeof(ArgumentException))]
    [InlineData("sip:103@127.0.0.1:0", typeof(ArgumentException))]
    [InlineData("sip:103@127.0.0.1:65536", typeof(ArgumentException))]
    public async Task おかしな転送先は_頼む前に断り_通話は続く(string destination, Type expected)
    {
        var (a, b, _) = await ThreeAsync();
        var sip = Engine.SipTrace.Count;

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => b.TransferAsync(destination));
        Assert.IsType(expected, ex, exactMatch: false);

        Assert.DoesNotContain(Engine.SipTrace.Skip(sip), t => t.Summary.StartsWith("REFER"));
        Assert.Equal(CallState.InCall, a.State);
        Assert.Equal(CallState.InCall, b.State);
        await b.WaitToHearAsync(a, Wait);
    }

    [Fact]
    public async Task 転送の引数の端()
    {
        var (a, b, _) = await ThreeAsync();
        await Assert.ThrowsAnyAsync<ArgumentException>(() => b.TransferAsync(null!));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => b.TransferAsync("103", TimeSpan.FromSeconds(-1)));
        await Assert.ThrowsAsync<ArgumentException>(() => b.TransferAsync(new string('1', PhoneEngine.MaxDestinationLength + 1)));
        Assert.Equal(CallState.InCall, a.State);
        Assert.Equal(CallState.InCall, b.State);

        await b.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => b.TransferAsync("103"));
    }

    [Fact]
    public async Task エンジンの外の_SIP_の_URI_へも転送できる()
    {
        var (a, b, _) = await ThreeAsync();
        await using var other = new PhoneEngine();
        var x = other.AddPhone("900");

        Assert.True(await b.TransferAsync(x.Uri).WaitAsync(Wait));
        await x.WaitForStateAsync(CallState.RingingIn, Wait);
        await x.AnswerAsync();

        await b.WaitForStateAsync(CallState.Idle, Wait);
        await TalkingAsync(a, x);
    }

    [Fact]
    public async Task 知らない通話の続きの_INVITE_は_新しい着信にしない()
    {
        // 通話を切ったあとで、相手から、その通話の保留・解除（通話の続きの INVITE）が遅れて届いても、鳴らない。
        var a = Engine.AddPhone("101");
        using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var sdp = "v=0\r\no=- 1 0 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 40000 RTP/AVP 0\r\na=sendrecv\r\n";
        var invite =
            $"INVITE sip:101@127.0.0.1:{a.Port} SIP/2.0\r\n" +
            $"Via: SIP/2.0/UDP 127.0.0.1:{port};branch=z9hG4bKgone1\r\n" +
            $"From: <sip:900@127.0.0.1:{port}>;tag=from1\r\n" +
            $"To: <sip:101@127.0.0.1:{a.Port}>;tag=gone\r\n" +
            "Call-ID: gone-call-1\r\nCSeq: 2 INVITE\r\n" +
            $"Contact: <sip:900@127.0.0.1:{port}>\r\nMax-Forwards: 70\r\n" +
            $"Content-Type: application/sdp\r\nContent-Length: {sdp.Length}\r\n\r\n{sdp}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(invite);
        await udp.SendAsync(bytes, bytes.Length, new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, a.Port));

        var replies = new List<string>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            while (true)
            {
                var got = await udp.ReceiveAsync(stop.Token);
                replies.Add(System.Text.Encoding.UTF8.GetString(got.Buffer).Split('\r')[0]);
            }
        }
        catch (OperationCanceledException)
        {
        }

        Assert.Contains(replies, r => r.StartsWith("SIP/2.0 481"));
        Assert.DoesNotContain(replies, r => r.StartsWith("SIP/2.0 180") || r.StartsWith("SIP/2.0 200"));
        Assert.Equal(CallState.Idle, a.State);
        Assert.Null(a.RemoteParty);
    }
}
