using System.Net;
using System.Net.Sockets;
using System.Text;
using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>
/// ファズテスト: でたらめな入力・でたらめな操作の列・壊れた SIP のパケットを与えても、
/// 落ちない・固まらない・そのあとも普通に通話できることを確かめる。
/// 乱数の種は決めてあるので、失敗は同じ種で再現できる。
/// </summary>
public class FuzzTests : EngineTestBase
{
    public FuzzTests(ITestOutputHelper output) : base(output) { }

    public static IEnumerable<object[]> Seeds(int count) =>
        Enumerable.Range(1, count).Select(i => new object[] { i * 7919 });

    // ---- でたらめな操作の列 ----

    [Theory]
    [MemberData(nameof(Seeds), 12)]
    public async Task でたらめな操作の列のあとも_通話できる(int seed)
    {
        var rng = new Random(seed);
        var exts = new[] { Engine.AddExtension("101"), Engine.AddExtension("102"), Engine.AddExtension("103") };
        var dials = new List<Task<bool>>();
        var log = new List<string>();

        try
        {
            for (var step = 0; step < 60; step++)
            {
                var ext = exts[rng.Next(exts.Length)];
                var op = rng.Next(100);
                try
                {
                    if (op < 30)
                    {
                        var dest = rng.Next(10) switch
                        {
                            0 => "999",                              // 知らない番号
                            1 => ext.Number,                         // 自分
                            2 => RandomText(rng, rng.Next(0, 12)),   // でたらめ
                            _ => exts[rng.Next(exts.Length)].Number,
                        };
                        log.Add($"{step}: {ext.Number} Dial({Show(dest)})");
                        dials.Add(ext.Dial(dest));
                    }
                    else if (op < 52)
                    {
                        log.Add($"{step}: {ext.Number} Answer");
                        await ext.AnswerAsync().WaitAsync(Wait);
                    }
                    else if (op < 70)
                    {
                        log.Add($"{step}: {ext.Number} Hangup");
                        await ext.HangupAsync().WaitAsync(Wait);
                    }
                    else if (op < 78)
                    {
                        log.Add($"{step}: {ext.Number} Hold");
                        await ext.HoldAsync().WaitAsync(Wait);
                    }
                    else if (op < 85)
                    {
                        log.Add($"{step}: {ext.Number} Resume");
                        await ext.ResumeAsync().WaitAsync(Wait);
                    }
                    else if (op < 89)
                    {
                        var to = rng.Next(5) == 0 ? RandomText(rng, rng.Next(0, 6)) : exts[rng.Next(exts.Length)].Number;
                        log.Add($"{step}: {ext.Number} Transfer({Show(to)})");
                        await ext.TransferAsync(to, TimeSpan.FromSeconds(3)).WaitAsync(Wait);
                    }
                    else if (op < 94)
                    {
                        var digits = rng.Next(4) == 0 ? RandomText(rng, rng.Next(0, 4)) : "0123456789*#ABCD"[rng.Next(16)].ToString();
                        log.Add($"{step}: {ext.Number} SendDtmf({Show(digits)})");
                        await ext.SendDtmfAsync(digits).WaitAsync(Wait);
                    }
                    else
                    {
                        await Task.Delay(rng.Next(0, 25));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    // 今の状態ではできない操作・読めない発信先。断られるのが正しい。
                }
            }

            await SettleAsync(exts);
            // 発信の Task は、どれも終わる（終わらないものが残らない）。
            await Task.WhenAll(dials).WaitAsync(Wait);
            await SettleAsync(exts);

            foreach (var e in exts)
            {
                Assert.Equal(ExtensionState.Idle, e.State);
            }
            await ConnectAsync(exts[0], exts[1]);
            await ConnectAsync(exts[2], Engine.AddExtension("104"));
        }
        catch
        {
            Output.WriteLine($"種 {seed} の操作の列:");
            foreach (var l in log)
            {
                Output.WriteLine("  " + l);
            }
            throw;
        }
    }

    [Theory]
    [MemberData(nameof(Seeds), 4)]
    public async Task 四方から同時にでたらめに操作しても_固まらない(int seed)
    {
        var exts = Enumerable.Range(0, 4).Select(i => Engine.AddExtension((101 + i).ToString())).ToArray();
        var dials = new System.Collections.Concurrent.ConcurrentBag<Task<bool>>();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(worker => Task.Run(async () =>
        {
            var rng = new Random(seed + worker);
            for (var step = 0; step < 40; step++)
            {
                var ext = exts[rng.Next(exts.Length)];
                try
                {
                    switch (rng.Next(8))
                    {
                        case 7: await ext.TransferAsync(exts[rng.Next(exts.Length)].Number, TimeSpan.FromSeconds(3)); break;
                        case 0: case 1: dials.Add(ext.Dial(exts[rng.Next(exts.Length)].Number)); break;
                        case 2: case 3: await ext.AnswerAsync(); break;
                        case 4: await ext.HoldAsync(); break;
                        case 5: await ext.ResumeAsync(); break;
                        case 6: await ext.SendDtmfAsync("5"); break;
                        default: await ext.HangupAsync(); break;
                    }
                }
                catch (InvalidOperationException)
                {
                }
                if (rng.Next(4) == 0)
                {
                    await Task.Delay(rng.Next(0, 10));
                }
            }
        }))).WaitAsync(TimeSpan.FromSeconds(60));

        await SettleAsync(exts);
        await Task.WhenAll(dials).WaitAsync(Wait);
        await SettleAsync(exts);
        await ConnectAsync(exts[0], exts[1]);
        await ConnectAsync(exts[2], exts[3]);
    }

    // ---- でたらめな文字列 ----

    [Theory]
    [MemberData(nameof(Seeds), 3)]
    public void でたらめな内線番号は_断るか_そのまま足せる(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < 400; i++)
        {
            var number = RandomText(rng, rng.Next(0, 40));
            var before = Engine.Extensions.Count;
            try
            {
                var ext = Engine.AddExtension(number);
                Assert.True(Extension.IsValidNumber(number), Show(number));
                Assert.Equal(number, ext.Number);
                Assert.Equal(before + 1, Engine.Extensions.Count);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                Assert.Equal(before, Engine.Extensions.Count);
                if (ex is ArgumentException)
                {
                    Assert.False(Extension.IsValidNumber(number), Show(number));
                }
            }
        }
    }

    [Theory]
    [MemberData(nameof(Seeds), 3)]
    public void SIP_の_URI_でないでたらめな発信先は_何も送らずに断る(int seed)
    {
        var rng = new Random(seed);
        var a = Engine.AddExtension("101");
        for (var i = 0; i < 2000; i++)
        {
            var dest = RandomText(rng, rng.Next(0, 300)).Replace("@", "");
            if (dest.TrimStart().StartsWith("sip", StringComparison.OrdinalIgnoreCase))
            {
                dest = "x" + dest;
            }
            var ex = Assert.ThrowsAny<Exception>(() => { _ = a.Dial(dest); });
            Assert.True(ex is ArgumentException or InvalidOperationException, $"{Show(dest)} → {ex.GetType().Name}");
            Assert.Equal(ExtensionState.Idle, a.State);
        }
        Assert.Empty(Engine.SipTrace);
    }

    [Theory]
    [MemberData(nameof(Seeds), 3)]
    public async Task でたらめな_SIP_の_URI_への発信は_断るか_取り消せる(int seed)
    {
        var rng = new Random(seed);
        var a = Engine.AddExtension("101");
        string[] hosts = ["127.0.0.1", "127.0.0.1:9", "127.0.0.1:0", "127.0.0.1:65535", "127.0.0.1:65536",
            "127.0.0.1:-5", "127.0.0.1:1e3", "[::1]", "[::1]:9", "[::1", "::1", "", ":", "127.0.0.1:", "127.0.0.1::9",
            "127.0.0.1:9:9", "127.0.0.256", "127.1", "0.0.0.0:9", "localhost:9"];
        string[] schemes = ["sip:", "SIP:", "sips:", "", "sip::", "sip:sip:"];

        for (var i = 0; i < 150; i++)
        {
            var user = RandomText(rng, rng.Next(0, 20)).Replace("\0", "");
            var tail = rng.Next(4) == 0 ? ";" + RandomText(rng, rng.Next(0, 10)) : "";
            var dest = schemes[rng.Next(schemes.Length)] + user + "@" + hosts[rng.Next(hosts.Length)] + tail;

            Task<bool> dial;
            try
            {
                dial = a.Dial(dest);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                Assert.Equal(ExtensionState.Idle, a.State);
                continue;
            }

            // 読めた発信先。相手はいないので、取り消せば終わる。
            await a.HangupAsync();
            try
            {
                Assert.False(await dial.WaitAsync(Wait), Show(dest));
            }
            catch (TimeoutException)
            {
                Assert.Fail($"発信が終わらない: {Show(dest)}");
            }
            Assert.Equal(ExtensionState.Idle, a.State);
        }

        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);
    }

    // ---- 壊れた SIP のパケット ----

    [Theory]
    [MemberData(nameof(Seeds), 6)]
    public async Task 壊れたパケットを浴びても_落ちずに_通話できる(int seed)
    {
        var rng = new Random(seed);
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");

        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var from = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var target = new IPEndPoint(IPAddress.Loopback, b.Port);

        for (var i = 0; i < 300; i++)
        {
            var packet = FuzzPacket(rng, b.Port, from);
            await socket.SendAsync(packet, packet.Length, target);
            if (i % 50 == 49)
            {
                await Task.Delay(20);
            }
        }

        await SettleAsync(a, b);
        await ConnectAsync(a, b);
        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
    }

    [Theory]
    [MemberData(nameof(Seeds), 3)]
    public async Task 通話中に壊れたパケットを浴びても_通話は続き_切れる(int seed)
    {
        var rng = new Random(seed);
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);

        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var from = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        for (var i = 0; i < 200; i++)
        {
            var target = rng.Next(2) == 0 ? a : b;
            var packet = FuzzPacket(rng, target.Port, from);
            await socket.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, target.Port));
        }
        await Task.Delay(200);

        // よそから来た（ダイアログの外の）パケットでは、通話は切れない。
        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.Equal(ExtensionState.InCall, b.State);

        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        await SettleAsync(a, b);
        await ConnectAsync(a, b);
    }

    [Fact]
    public async Task 端の大きさのパケットを受けても_落ちない()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var from = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var target = new IPEndPoint(IPAddress.Loopback, b.Port);
        var invite = Encoding.UTF8.GetBytes(ValidInvite(new Random(1), b.Port, from));

        byte[][] packets =
        [
            [],                                               // 空
            [0],
            [(byte)'\r', (byte)'\n'],                         // キープアライブ
            [(byte)'\r', (byte)'\n', (byte)'\r', (byte)'\n'],
            Enumerable.Repeat((byte)'A', 65507).ToArray(),    // UDP で送れる最大
            Enumerable.Repeat((byte)0, 65507).ToArray(),
            Enumerable.Repeat((byte)0xFF, 1500).ToArray(),
            Enumerable.Repeat((byte)'\n', 4000).ToArray(),
            Encoding.ASCII.GetBytes("INVITE"),
            Encoding.ASCII.GetBytes("INVITE sip:102@127.0.0.1 SIP/2.0\r\n\r\n"),
            Encoding.ASCII.GetBytes("SIP/2.0 200 OK\r\n\r\n"),
            Encoding.ASCII.GetBytes("SIP/2.0 999999999999999999999 X\r\n\r\n"),
            Encoding.ASCII.GetBytes("INVITE sip:102@127.0.0.1 SIP/2.0\r\nContent-Length: 2147483648\r\n\r\n"),
            Encoding.ASCII.GetBytes("INVITE sip:102@127.0.0.1 SIP/2.0\r\nContent-Length: -1\r\n\r\n"),
            Encoding.ASCII.GetBytes("INVITE sip:102@127.0.0.1 SIP/2.0\r\nCSeq: 99999999999999999999 INVITE\r\n\r\n"),
            Encoding.ASCII.GetBytes("INVITE sip:102@127.0.0.1 SIP/2.0\r\nVia: " + new string('v', 60000) + "\r\n\r\n"),
            invite.Take(invite.Length / 2).ToArray(),
            invite.Take(1).ToArray(),
            [.. invite, .. invite],                           // 2 通がつながったもの
        ];
        foreach (var p in packets)
        {
            await socket.SendAsync(p, p.Length, target);
        }
        for (var cut = 0; cut < invite.Length; cut += 7)       // どこで切れても
        {
            await socket.SendAsync(invite, cut, target);
        }

        await SettleAsync(a, b);
        await ConnectAsync(a, b);
    }

    [Fact]
    public async Task 正しい_INVITE_を外から送ると_鳴り_断れる()
    {
        // ファズの元にしている INVITE が、本当に受け付けられる形であることの確認。
        var b = Engine.AddExtension("102");
        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var from = ((IPEndPoint)socket.Client.LocalEndPoint!).Port;
        var invite = Encoding.UTF8.GetBytes(ValidInvite(new Random(1), b.Port, from));
        await socket.SendAsync(invite, invite.Length, new IPEndPoint(IPAddress.Loopback, b.Port));

        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        Assert.Contains("fuzz", b.RemoteParty);

        var replies = new List<string>();
        using var cts = new CancellationTokenSource(Wait);
        await b.HangupAsync();
        while (!replies.Any(r => r.StartsWith("SIP/2.0 486")))
        {
            var r = await socket.ReceiveAsync(cts.Token);
            replies.Add(Encoding.UTF8.GetString(r.Buffer));
        }
        Assert.Contains(replies, r => r.StartsWith("SIP/2.0 180"));
        Assert.Equal(ExtensionState.Idle, b.State);
    }

    // ---- 作る道具 ----

    private static string ValidInvite(Random rng, int toPort, int fromPort)
    {
        var sdp = "v=0\r\n" +
                  $"o=- {rng.Next()} 0 IN IP4 127.0.0.1\r\n" +
                  "s=fuzz\r\n" +
                  "c=IN IP4 127.0.0.1\r\n" +
                  "t=0 0\r\n" +
                  $"m=audio {40000 + rng.Next(1000) * 2} RTP/AVP 0 8 101\r\n" +
                  "a=rtpmap:0 PCMU/8000\r\n" +
                  "a=rtpmap:8 PCMA/8000\r\n" +
                  "a=rtpmap:101 telephone-event/8000\r\n" +
                  "a=sendrecv\r\n";
        return $"INVITE sip:102@127.0.0.1:{toPort} SIP/2.0\r\n" +
               $"Via: SIP/2.0/UDP 127.0.0.1:{fromPort};branch=z9hG4bK{rng.Next():x8}{rng.Next():x8}\r\n" +
               $"To: <sip:102@127.0.0.1:{toPort}>\r\n" +
               $"From: <sip:fuzz@127.0.0.1:{fromPort}>;tag={rng.Next():x8}\r\n" +
               $"Call-ID: {rng.Next():x8}{rng.Next():x8}\r\n" +
               "CSeq: 1 INVITE\r\n" +
               $"Contact: <sip:fuzz@127.0.0.1:{fromPort}>\r\n" +
               "Max-Forwards: 70\r\n" +
               "Content-Type: application/sdp\r\n" +
               $"Content-Length: {sdp.Length}\r\n" +
               "\r\n" + sdp;
    }

    private static readonly string[] Methods =
        ["INVITE", "ACK", "BYE", "CANCEL", "OPTIONS", "REGISTER", "REFER", "NOTIFY", "SUBSCRIBE", "INFO", "PRACK", "UPDATE", "MESSAGE", "FOO"];

    /// <summary>正しい INVITE を元に、いろいろな壊し方をしたパケットを 1 つ作る。</summary>
    private static byte[] FuzzPacket(Random rng, int toPort, int fromPort)
    {
        var text = ValidInvite(rng, toPort, fromPort);
        switch (rng.Next(12))
        {
            case 0: // まったくのでたらめ
            {
                var junk = new byte[rng.Next(0, 2000)];
                rng.NextBytes(junk);
                return junk;
            }
            case 1: // 途中で切れている
                return Encoding.UTF8.GetBytes(text).Take(rng.Next(0, text.Length)).ToArray();
            case 2: // バイトをいくつか化けさせる
            {
                var bytes = Encoding.UTF8.GetBytes(text);
                for (var n = rng.Next(1, 12); n > 0; n--)
                {
                    bytes[rng.Next(bytes.Length)] = (byte)rng.Next(256);
                }
                return bytes;
            }
            case 3: // 行を抜く
            {
                var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None).ToList();
                for (var n = rng.Next(1, 4); n > 0 && lines.Count > 1; n--)
                {
                    lines.RemoveAt(rng.Next(lines.Count));
                }
                return Encoding.UTF8.GetBytes(string.Join("\r\n", lines));
            }
            case 4: // 行を重ねる・入れ替える
            {
                var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None).ToList();
                for (var n = rng.Next(1, 6); n > 0; n--)
                {
                    lines.Insert(rng.Next(lines.Count), lines[rng.Next(lines.Count)]);
                }
                return Encoding.UTF8.GetBytes(string.Join("\r\n", lines));
            }
            case 5: // メソッドを替える（知らないダイアログへの BYE や REFER など）
            {
                var method = Methods[rng.Next(Methods.Length)];
                return Encoding.UTF8.GetBytes(text.Replace("INVITE", method));
            }
            case 6: // 長さの宣言がうそ
            {
                string[] lengths = ["0", "-1", "1", "99999", "2147483647", "4294967296", "abc", "", " 12 ", "1e3"];
                var at = text.IndexOf("Content-Length:", StringComparison.Ordinal);
                var end = text.IndexOf("\r\n", at, StringComparison.Ordinal);
                return Encoding.UTF8.GetBytes(text[..at] + "Content-Length: " + lengths[rng.Next(lengths.Length)] + text[end..]);
            }
            case 7: // ヘッダーの値をでたらめにする
            {
                var lines = text.Split(new[] { "\r\n" }, StringSplitOptions.None);
                var i = rng.Next(1, 10);
                var colon = lines[i].IndexOf(':');
                if (colon > 0)
                {
                    lines[i] = lines[i][..(colon + 1)] + " " + RandomText(rng, rng.Next(0, 200));
                }
                return Encoding.UTF8.GetBytes(string.Join("\r\n", lines));
            }
            case 8: // とても長いヘッダー
            {
                var big = new string((char)('a' + rng.Next(26)), rng.Next(1000, 30000));
                return Encoding.UTF8.GetBytes(text.Replace("Max-Forwards: 70", "X-Big: " + big));
            }
            case 9: // 応答に見せかける
            {
                string[] status = ["100 Trying", "180 Ringing", "200 OK", "486 Busy Here", "699 X", "000 ", "-1 X", "200"];
                var firstEnd = text.IndexOf("\r\n", StringComparison.Ordinal);
                return Encoding.UTF8.GetBytes("SIP/2.0 " + status[rng.Next(status.Length)] + text[firstEnd..]);
            }
            case 10: // SDP を壊す
            {
                var at = text.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4;
                var body = RandomText(rng, rng.Next(0, 300));
                var head = text[..at].Replace("Content-Length: " + (text.Length - at), "Content-Length: " + Encoding.UTF8.GetByteCount(body));
                return Encoding.UTF8.GetBytes(head + body);
            }
            default: // 正しいまま（鳴る）
                return Encoding.UTF8.GetBytes(text);
        }
    }

    private static string RandomText(Random rng, int length)
    {
        const string Pool = "0123456789abcXYZ*#._+-@:;/<>\"'%=?&,()[]{}\\| \t\r\n\0\u007f\u00e9\u3042\u5185\u7dda\uff11\ud83d\ude00";
        var sb = new StringBuilder(length);
        while (sb.Length < length)
        {
            if (rng.Next(8) == 0)
            {
                sb.Append((char)rng.Next(0, 0xD800));   // 何でもあり（サロゲートを除く）
            }
            else
            {
                var i = rng.Next(Pool.Length);
                if (char.IsHighSurrogate(Pool[i]))
                {
                    sb.Append(Pool[i]).Append(Pool[i + 1]);
                }
                else if (!char.IsLowSurrogate(Pool[i]))
                {
                    sb.Append(Pool[i]);
                }
            }
        }
        return sb.ToString();
    }

    private static string Show(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (var c in s.Length > 80 ? s[..80] : s)
        {
            sb.Append(c < 0x20 || c == 0x7f ? $"\\u{(int)c:x4}" : c.ToString());
        }
        return sb.Append(s.Length > 80 ? $"…\"（{s.Length} 字）" : "\"").ToString();
    }
}
