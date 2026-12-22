using System.Net;
using System.Net.Sockets;
using System.Text;
using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>
/// OPTIONS（SIP サーバーが電話機の生き死にを確かめる。Asterisk の qualify）に答えること。
/// 答えないと、Asterisk は電話機を Unavailable とみなし、着信を送らない。
/// </summary>
public class OptionsTests : EngineTestBase
{
    public OptionsTests(ITestOutputHelper output) : base(output) { }

    private static string Options(int phonePort, int fromPort, string callId) =>
        $"OPTIONS sip:101@127.0.0.1:{phonePort} SIP/2.0\r\n" +
        $"Via: SIP/2.0/UDP 127.0.0.1:{fromPort};branch=z9hG4bK{callId};rport\r\n" +
        "Max-Forwards: 70\r\n" +
        $"From: <sip:asterisk@127.0.0.1:{fromPort}>;tag=qualify1\r\n" +
        $"To: <sip:101@127.0.0.1:{phonePort}>\r\n" +
        $"Call-ID: {callId}\r\n" +
        "CSeq: 1 OPTIONS\r\n" +
        "Accept: application/sdp\r\n" +
        "Content-Length: 0\r\n\r\n";

    private static async Task<string> ReceiveAsync(UdpClient socket)
    {
        using var cancel = new CancellationTokenSource(Wait);
        var result = await socket.ReceiveAsync(cancel.Token);
        return Encoding.UTF8.GetString(result.Buffer);
    }

    [Fact]
    public async Task OPTIONS_には_200_OK_と_受け付ける要求の種類を返す()
    {
        var a = Engine.AddPhone("101");
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var from = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var packet = Encoding.ASCII.GetBytes(Options(a.Port, from, "opt-1"));
        await socket.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, a.Port));

        var answer = await ReceiveAsync(socket);
        Output.WriteLine(answer);
        Assert.StartsWith("SIP/2.0 200", answer);
        Assert.Contains("Call-ID: opt-1", answer);
        Assert.Contains("CSeq: 1 OPTIONS", answer);
        Assert.Matches(@"(?im)^Allow: .*INVITE.*BYE.*OPTIONS.*REFER", answer);
        Assert.Equal(CallState.Idle, a.State);
    }

    [Fact]
    public async Task 通話中でも_OPTIONS_に答え_通話は続く()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        await ConnectAsync(a, b);

        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var from = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var packet = Encoding.ASCII.GetBytes(Options(a.Port, from, "opt-2"));
        await socket.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, a.Port));

        Assert.StartsWith("SIP/2.0 200", await ReceiveAsync(socket));
        Assert.Equal(CallState.InCall, a.State);
        Assert.Equal(CallState.InCall, b.State);
    }
}
