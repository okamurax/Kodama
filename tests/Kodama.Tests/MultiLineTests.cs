using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>通話を 2 つ以上持てる電話機（2 つ目の着信・発信）と、取次ぎ転送。</summary>
public class MultiLineTests(ITestOutputHelper output) : EngineTestBase(output)
{
    private const string Done = "転送が済んだ（相手が通話を引き取った）";

    /// <summary>どの通話も待ち受けに戻し、しばらくそのままでいることを確かめる。</summary>
    private static async Task SettleLinesAsync(params Phone[] phones)
    {
        var deadline = DateTime.UtcNow + Wait;
        var quietSince = DateTime.UtcNow;
        while (true)
        {
            var busy = false;
            foreach (var line in phones.SelectMany(e => e.Lines))
            {
                if (line.State != CallState.Idle)
                {
                    busy = true;
                    await line.HangupAsync();
                }
            }
            if (busy)
            {
                quietSince = DateTime.UtcNow;
            }
            else if (DateTime.UtcNow - quietSince > TimeSpan.FromMilliseconds(300))
            {
                return;
            }
            Assert.True(DateTime.UtcNow < deadline, "通話が待ち受けに戻らない: " + string.Join(", ",
                phones.SelectMany(e => e.Lines).Select(l => $"{l.Number}/{l.Index + 1}={l.State}")));
            await Task.Delay(20);
        }
    }

    private static async Task TalkingAsync(Line x, Line y)
    {
        await x.WaitForStateAsync(CallState.InCall, Wait);
        await y.WaitForStateAsync(CallState.InCall, Wait);
        await x.WaitToHearAsync(y.Owner, Wait);
        await y.WaitToHearAsync(x.Owner, Wait);
    }

    /// <summary>
    /// a（通話 2 つ）の通話 1 が b と通話して保留にし、通話 2 で c と通話している
    /// （取次ぎ転送の手前の形）。
    /// </summary>
    private async Task<(Phone A, Phone B, Phone C)> ConsultAsync()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        await ConnectAsync(a, b);
        await a.Lines[0].HoldAsync();
        await b.WaitForStateAsync(CallState.Held, Wait);

        var dial = a.Lines[1].Dial("103");
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await TalkingAsync(a.Lines[1], c.Lines[0]);
        await b.WaitForToneAsync(Tones.HoldHz, Wait);
        return (a, b, c);
    }

    // ---- 通話の数 ----

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(Phone.MaxLines)]
    public void 通話は_1_つから_8_つまで(int lines)
    {
        var a = Engine.AddPhone("101", lines: lines);
        Assert.Equal(lines, a.Lines.Count);
        Assert.Equal(Enumerable.Range(0, lines), a.Lines.Select(l => l.Index));
        Assert.All(a.Lines, l => Assert.Same(a, l.Owner));
        Assert.All(a.Lines, l => Assert.Equal(CallState.Idle, l.State));
        Assert.Same(a.Lines[0], a.FreeLine);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(Phone.MaxLines + 1)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public void 通話の数がおかしければ_足さない(int lines)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Engine.AddPhone("101", lines: lines));
        Assert.Empty(Engine.Phones);
        // 断ったあとも、同じ番号で足せる（ポートを握ったままにしていない）。
        Assert.Single(Engine.AddPhone("101").Lines);
    }

    [Fact]
    public void 既定は_通話_1_つ()
    {
        Assert.Single(Engine.AddPhone("101").Lines);
    }

    // ---- 2 本目の着信・発信 ----

    [Fact]
    public async Task 通話中の着信は_空いている通話の枠で鳴り_保留にして出られる()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        await ConnectAsync(a, b);
        Assert.Same(a.Lines[1], a.FreeLine);

        var dial = c.Dial("101");
        await a.Lines[1].WaitForStateAsync(CallState.RingingIn, Wait);
        Assert.Equal(CallState.InCall, a.Lines[0].State);
        Assert.Equal(c.Uri, a.Lines[1].RemoteParty);
        Assert.Equal(b.Uri, a.Lines[0].RemoteParty);
        Assert.Null(a.FreeLine);

        await a.Lines[0].HoldAsync();
        await a.Lines[1].AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await TalkingAsync(a.Lines[1], c.Lines[0]);
        await b.WaitForStateAsync(CallState.Held, Wait);
        await b.WaitForToneAsync(Tones.HoldHz, Wait);

        // 2 本目を切って、1 本目に戻る。
        await a.Lines[1].HangupAsync();
        await c.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(CallState.Holding, a.Lines[0].State);
        await a.Lines[0].ResumeAsync();
        await TalkingAsync(a.Lines[0], b.Lines[0]);
        Assert.Contains(Engine.Events, e => e.Phone == "101" && e.Text.StartsWith("通話 2: 着信: "));
    }

    [Fact]
    public async Task 保留にしなくても_二つの通話を同時にできる()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        await ConnectAsync(a, b);

        var dial = a.Lines[1].Dial("103");
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await TalkingAsync(a.Lines[0], b.Lines[0]);
        await TalkingAsync(a.Lines[1], c.Lines[0]);
        // 通話ごとに、別々の相手の音が届いている。
        Assert.Equal(b.ToneHz, a.Lines[0].Audio!.HeardToneHz);
        Assert.Equal(c.ToneHz, a.Lines[1].Audio!.HeardToneHz);

        // DTMF も、通話ごと。
        await a.Lines[1].SendDtmfAsync("31");
        await c.WaitForDtmfAsync("31", Wait);
        await b.SendDtmfAsync("7");
        await a.Lines[0].WaitForDtmfAsync("7", Wait);
        Assert.Equal("", b.ReceivedDtmf);
        Assert.Equal("", a.Lines[1].ReceivedDtmf);

        // 片方を切っても、もう片方は続く。
        await b.HangupAsync();
        await a.Lines[0].WaitForStateAsync(CallState.Idle, Wait);
        await Task.Delay(300);
        await TalkingAsync(a.Lines[1], c.Lines[0]);
    }

    [Fact]
    public async Task どの通話も使っていれば_話し中で断る()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        var d = Engine.AddPhone("104");
        await ConnectAsync(a, b);
        var second = c.Dial("101");
        await a.Lines[1].WaitForStateAsync(CallState.RingingIn, Wait);

        // 2 本目は鳴っているだけでも、ふさがっている。
        Assert.False(await d.Dial("101").WaitAsync(Wait));
        Assert.Contains("486", d.LastEndReason);

        await a.Lines[1].AnswerAsync();
        Assert.True(await second.WaitAsync(Wait));
        Assert.False(await d.Dial("101").WaitAsync(Wait));
        Assert.Contains("486", d.LastEndReason);

        // 1 本空けば、そこで鳴る。
        await a.Lines[0].HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        var third = d.Dial("101");
        await a.Lines[0].WaitForStateAsync(CallState.RingingIn, Wait);
        await a.Lines[0].AnswerAsync();
        Assert.True(await third.WaitAsync(Wait));
        await TalkingAsync(a.Lines[0], d.Lines[0]);
        await TalkingAsync(a.Lines[1], c.Lines[0]);
    }

    [Fact]
    public async Task 同時に来た二つの着信は_別々の通話で鳴る()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        for (var i = 0; i < 10; i++)
        {
            var fromB = b.Dial("101");
            var fromC = c.Dial("101");
            // どちらも鳴るか、行き違いで片方が話し中で断られるか。同じ通話の枠で二つ鳴ることは無い。
            await Task.WhenAny(Task.WhenAll(fromB, fromC), Task.Delay(400));
            var ringing = a.Lines.Where(l => l.State == CallState.RingingIn).ToArray();
            Assert.InRange(ringing.Length, 1, 2);
            Assert.Equal(ringing.Length, ringing.Select(l => l.RemoteParty).Distinct().Count());
            foreach (var line in ringing)
            {
                await line.AnswerAsync();
            }
            var results = await Task.WhenAll(fromB, fromC).WaitAsync(Wait);
            Assert.Equal(ringing.Length, results.Count(ok => ok));
            await SettleLinesAsync(a, b, c);
        }
    }

    [Fact]
    public async Task 片付けると_どの通話の相手も切られる()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        await ConnectAsync(a, b);
        var dial = a.Lines[1].Dial("103");
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await a.DisposeAsync();

        await b.WaitForStateAsync(CallState.Idle, Wait);
        await c.WaitForStateAsync(CallState.Idle, Wait);
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.Lines[1].Dial("102"));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.Lines[1].HoldAsync());
    }

    [Fact]
    public async Task 電話機の近道は_通話_1_のこと()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var seen = new List<string>();
        a.StateChanged += (_, from, to) => { lock (seen) { seen.Add($"{from}>{to}"); } };

        // 通話 2 で通話しても、電話機の近道（通話 1）は待ち受けのまま。
        var dial = a.Lines[1].Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        Assert.Equal(CallState.Idle, a.State);
        Assert.Null(a.RemoteParty);
        Assert.Null(a.Audio);
        Assert.Equal(CallState.InCall, a.Lines[1].State);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.HoldAsync());
        lock (seen) { Assert.Empty(seen); }
        Assert.Same(a.Lines[0], a.FreeLine);
    }

    // ---- 取次ぎ転送 ----

    [Fact]
    public async Task 取次ぎ転送すると_相手同士がつながり_自分の通話は両方空く()
    {
        var (a, b, c) = await ConsultAsync();

        Assert.True(await a.Lines[0].AttendedTransferAsync(a.Lines[1]).WaitAsync(Wait));

        await a.Lines[0].WaitForStateAsync(CallState.Idle, Wait);
        await a.Lines[1].WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal(Done, a.Lines[0].LastEndReason);
        Assert.Equal(Done, a.Lines[1].LastEndReason);
        await TalkingAsync(b.Lines[0], c.Lines[0]);
        Assert.Equal(b.Uri, c.RemoteParty);

        // つながった通話は、普通に使えて、普通に切れる。
        await b.SendDtmfAsync("5");
        await c.WaitForDtmfAsync("5", Wait);
        await c.HoldAsync();
        await b.WaitForStateAsync(CallState.Held, Wait);
        await c.ResumeAsync();
        await TalkingAsync(b.Lines[0], c.Lines[0]);
        await c.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", b.LastEndReason);

        // 転送した電話機も、また使える。
        await ConnectAsync(a, c);
        await TalkingAsync(a.Lines[0], c.Lines[0]);
    }

    [Fact]
    public async Task 取次ぎ転送は_どちらの通話から頼んでもよい()
    {
        var (a, b, c) = await ConsultAsync();

        // 話している通話（通話 2）の相手 c を、保留にしている通話（通話 1）の相手 b へ渡す。
        Assert.True(await a.Lines[1].AttendedTransferAsync(a.Lines[0]).WaitAsync(Wait));

        await a.Lines[0].WaitForStateAsync(CallState.Idle, Wait);
        await a.Lines[1].WaitForStateAsync(CallState.Idle, Wait);
        await TalkingAsync(b.Lines[0], c.Lines[0]);
    }

    [Fact]
    public async Task 取次ぎ転送の相手がおかしければ_頼む前に断り_通話は続く()
    {
        var (a, b, c) = await ConsultAsync();
        var other = Engine.AddPhone("104", lines: 3);
        var sip = Engine.SipTrace.Count;

        await Assert.ThrowsAsync<ArgumentNullException>(() => a.Lines[0].AttendedTransferAsync(null!));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Lines[0].AttendedTransferAsync(a.Lines[0]));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Lines[0].AttendedTransferAsync(other.Lines[0]));
        await Assert.ThrowsAsync<ArgumentException>(() => a.Lines[0].AttendedTransferAsync(b.Lines[0]));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => a.Lines[0].AttendedTransferAsync(a.Lines[1], TimeSpan.FromSeconds(-1)));
        // つながっていない通話とは、できない。
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.Lines[0].AttendedTransferAsync(other.Lines[1]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => other.Lines[2].AttendedTransferAsync(other.Lines[1]));

        Assert.DoesNotContain(Engine.SipTrace.Skip(sip), t => t.Summary.StartsWith("REFER"));
        Assert.Equal(CallState.Holding, a.Lines[0].State);
        Assert.Equal(CallState.InCall, a.Lines[1].State);
        await TalkingAsync(a.Lines[1], c.Lines[0]);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task 片方の通話だけがつながっているときは_取次ぎ転送できない(int connectedLine)
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var dial = a.Lines[connectedLine].Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Lines[0].AttendedTransferAsync(a.Lines[1]));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Lines[1].AttendedTransferAsync(a.Lines[0]));
        await TalkingAsync(a.Lines[connectedLine], b.Lines[0]);
    }

    [Fact]
    public async Task 取次ぎ転送を頼んだあと_成り立つ前に相手が切ったら_転送が済んだことにしない()
    {
        var (a, b, c) = await ConsultAsync();
        // c は、b からの「通話を引き継ぐ INVITE」が届く前にいなくなる。
        await c.HangupAsync();
        await a.Lines[1].WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", a.Lines[1].LastEndReason);

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.Lines[0].AttendedTransferAsync(a.Lines[1]));
        await a.Lines[0].ResumeAsync();
        await TalkingAsync(a.Lines[0], b.Lines[0]);
        await b.HangupAsync();
        await a.Lines[0].WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", a.Lines[0].LastEndReason);
    }

    [Fact]
    public async Task こちらに無い通話を引き継ぐ_INVITE_は_断る()
    {
        var a = Engine.AddPhone("101", lines: 2);
        using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var sdp = "v=0\r\no=- 1 0 IN IP4 127.0.0.1\r\ns=-\r\nc=IN IP4 127.0.0.1\r\nt=0 0\r\nm=audio 40000 RTP/AVP 0\r\na=sendrecv\r\n";
        var invite =
            $"INVITE sip:101@127.0.0.1:{a.Port} SIP/2.0\r\n" +
            $"Via: SIP/2.0/UDP 127.0.0.1:{port};branch=z9hG4bKrep1\r\n" +
            $"From: <sip:900@127.0.0.1:{port}>;tag=from1\r\n" +
            $"To: <sip:101@127.0.0.1:{a.Port}>\r\n" +
            "Call-ID: replacing-call-1\r\nCSeq: 1 INVITE\r\n" +
            "Replaces: no-such-call;to-tag=x;from-tag=y\r\n" +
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
        Assert.All(a.Lines, l => Assert.Equal(CallState.Idle, l.State));
    }

    // ---- ファズ ----

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 8, MemberType = typeof(FuzzTests))]
    public async Task 通話をまたいだ_でたらめな操作の列のあとも_通話できる(int seed)
    {
        var rng = new Random(seed);
        var exts = new[]
        {
            Engine.AddPhone("101", lines: 2), Engine.AddPhone("102", lines: 2), Engine.AddPhone("103", lines: 3),
        };
        var lines = exts.SelectMany(e => e.Lines).ToArray();
        var dials = new List<Task<bool>>();
        var log = new List<string>();

        try
        {
            for (var step = 0; step < 70; step++)
            {
                var line = lines[rng.Next(lines.Length)];
                var name = $"{line.Number}/{line.Index + 1}";
                var op = rng.Next(100);
                try
                {
                    if (op < 28)
                    {
                        var dest = exts[rng.Next(exts.Length)].Number;
                        log.Add($"{step}: {name} Dial({dest})");
                        dials.Add(line.Dial(dest));
                    }
                    else if (op < 48)
                    {
                        log.Add($"{step}: {name} Answer");
                        await line.AnswerAsync().WaitAsync(Wait);
                    }
                    else if (op < 62)
                    {
                        log.Add($"{step}: {name} Hangup");
                        await line.HangupAsync().WaitAsync(Wait);
                    }
                    else if (op < 70)
                    {
                        log.Add($"{step}: {name} Hold");
                        await line.HoldAsync().WaitAsync(Wait);
                    }
                    else if (op < 77)
                    {
                        log.Add($"{step}: {name} Resume");
                        await line.ResumeAsync().WaitAsync(Wait);
                    }
                    else if (op < 83)
                    {
                        var to = exts[rng.Next(exts.Length)].Number;
                        log.Add($"{step}: {name} Transfer({to})");
                        await line.TransferAsync(to, TimeSpan.FromSeconds(3)).WaitAsync(Wait);
                    }
                    else if (op < 91)
                    {
                        var other = line.Owner.Lines[rng.Next(line.Owner.Lines.Count)];
                        log.Add($"{step}: {name} AttendedTransfer(通話 {other.Index + 1})");
                        await line.AttendedTransferAsync(other, TimeSpan.FromSeconds(3)).WaitAsync(Wait);
                    }
                    else if (op < 95)
                    {
                        log.Add($"{step}: {name} SendDtmf");
                        await line.SendDtmfAsync("1").WaitAsync(Wait);
                    }
                    else
                    {
                        await Task.Delay(rng.Next(0, 40));
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    // 今の状態ではできない操作。断られるのが正しい。
                }
            }

            await SettleLinesAsync(exts);
            await Task.WhenAll(dials).WaitAsync(Wait);
            await SettleLinesAsync(exts);

            Assert.All(lines, l => Assert.Equal(CallState.Idle, l.State));
            // どの通話でも、普通に通話できる。
            await ConnectAsync(exts[0], exts[1]);
            var second = exts[0].Lines[1].Dial("103");
            await exts[2].Lines[0].WaitForStateAsync(CallState.RingingIn, Wait);
            await exts[2].Lines[0].AnswerAsync();
            Assert.True(await second.WaitAsync(Wait));
            await TalkingAsync(exts[0].Lines[0], exts[1].Lines[0]);
            await TalkingAsync(exts[0].Lines[1], exts[2].Lines[0]);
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
}
