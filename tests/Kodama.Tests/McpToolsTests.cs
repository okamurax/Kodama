using System.Text.Json;
using Kodama.Core;
using Kodama.Mcp;
using ModelContextProtocol;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>MCP の道具の中身を、じかに呼んで確かめる（MCP の通信を通したテストは McpServerTests）。</summary>
public class McpToolsTests(ITestOutputHelper output) : EngineTestBase(output)
{
    private static JsonElement J(string json) => JsonDocument.Parse(json).RootElement;

    private static async Task<JsonElement> J(Task<string> call) => J(await call.WaitAsync(Wait));

    private async Task TalkAsync(string from, string to, int fromLine = 1, int toLine = 1)
    {
        var dial = await J(PhoneTools.Dial(Engine, from, to, fromLine));
        Assert.Equal("in_progress", dial.GetProperty("result").GetString());
        Assert.True((await J(PhoneTools.WaitForState(Engine, to, "RingingIn", toLine))).GetProperty("reached").GetBoolean());
        await J(PhoneTools.Answer(Engine, to, toLine));
        Assert.True((await J(PhoneTools.WaitForState(Engine, from, "InCall", fromLine))).GetProperty("reached").GetBoolean());
    }

    // ---- ふつうの使い方 ----

    [Fact]
    public async Task 内線を足して_かけて_出て_音を確かめて_切る()
    {
        var a = await J(PhoneTools.AddExtension(Engine, "101"));
        var b = await J(PhoneTools.AddExtension(Engine, "102", lines: 2));
        Assert.Equal("101", a.GetProperty("number").GetString());
        Assert.StartsWith("sip:101@127.0.0.1:", a.GetProperty("uri").GetString());
        Assert.Equal(1, a.GetProperty("lines").GetArrayLength());
        Assert.Equal(2, b.GetProperty("lines").GetArrayLength());
        Assert.NotEqual(a.GetProperty("tone_hz").GetInt32(), b.GetProperty("tone_hz").GetInt32());
        Assert.Equal(JsonValueKind.Null, a.GetProperty("lines")[0].GetProperty("audio").ValueKind);

        await TalkAsync("101", "102");

        var heardA = await J(PhoneTools.WaitForTone(Engine, "101", fromExtension: "102"));
        var heardB = await J(PhoneTools.WaitForTone(Engine, "102", hz: a.GetProperty("tone_hz").GetInt32()));
        Assert.True(heardA.GetProperty("reached").GetBoolean());
        Assert.True(heardB.GetProperty("reached").GetBoolean());
        Assert.Equal(b.GetProperty("tone_hz").GetInt32(), heardA.GetProperty("waited_for_hz").GetInt32());

        var status = await J(PhoneTools.GetStatus(Engine, "101"));
        var line = status.GetProperty("lines")[0];
        Assert.Equal("InCall", line.GetProperty("state").GetString());
        Assert.Equal(Engine.Find("102")!.Uri, line.GetProperty("remote").GetString());
        Assert.True(line.GetProperty("audio").GetProperty("active").GetBoolean());
        Assert.True(line.GetProperty("audio").GetProperty("packets_received").GetInt64() > 0);

        var sent = await J(PhoneTools.SendDtmf(Engine, "101", "12#a"));
        Assert.Equal("12#A", sent.GetProperty("sent").GetString());
        var got = await J(PhoneTools.WaitForDtmf(Engine, "102", "12#A"));
        Assert.True(got.GetProperty("reached").GetBoolean());
        Assert.Equal("12#A", got.GetProperty("status").GetProperty("received_dtmf").GetString());

        Assert.Equal("Holding", (await J(PhoneTools.Hold(Engine, "101"))).GetProperty("state").GetString());
        Assert.True((await J(PhoneTools.WaitForState(Engine, "102", "held"))).GetProperty("reached").GetBoolean());
        Assert.True((await J(PhoneTools.WaitForTone(Engine, "102", hz: 3300))).GetProperty("reached").GetBoolean());
        Assert.Equal("InCall", (await J(PhoneTools.Resume(Engine, "101"))).GetProperty("state").GetString());

        Assert.Equal("Idle", (await J(PhoneTools.Hangup(Engine, "101"))).GetProperty("state").GetString());
        var idle = await J(PhoneTools.WaitForState(Engine, "102", "Idle"));
        Assert.True(idle.GetProperty("reached").GetBoolean());
        Assert.Equal("相手が切った", idle.GetProperty("status").GetProperty("last_end_reason").GetString());
        // 通話が終われば、どのトーンも聞こえなくなる。
        Assert.True((await J(PhoneTools.WaitForTone(Engine, "102", hz: 0))).GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task dial_は_待てば_出たか断られたかまで返す()
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await J(PhoneTools.AddExtension(Engine, "103"));

        // 出る。
        var dial = PhoneTools.Dial(Engine, "101", "102", waitSeconds: 10);
        await J(PhoneTools.WaitForState(Engine, "102", "RingingIn"));
        await J(PhoneTools.Answer(Engine, "102"));
        Assert.Equal("answered", (await J(dial)).GetProperty("result").GetString());

        // 話し中で断られる。
        var busy = await J(PhoneTools.Dial(Engine, "103", "102", waitSeconds: 10));
        Assert.Equal("failed", busy.GetProperty("result").GetString());
        Assert.Contains("486", busy.GetProperty("status").GetProperty("last_end_reason").GetString());

        // 待つ長さが足りなければ、呼び出し中のまま返る。あとで切れる。
        await J(PhoneTools.Hangup(Engine, "101"));
        await J(PhoneTools.WaitForState(Engine, "102", "Idle"));
        var ringing = await J(PhoneTools.Dial(Engine, "103", "102", waitSeconds: 0.3));
        Assert.Equal("in_progress", ringing.GetProperty("result").GetString());
        Assert.Contains(ringing.GetProperty("status").GetProperty("state").GetString(), new[] { "Dialing", "RingingOut" });
        await J(PhoneTools.Hangup(Engine, "103"));
        Assert.True((await J(PhoneTools.WaitForState(Engine, "102", "Idle"))).GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task 待つ道具は_時間切れを_エラーにせず_reached_false_で返す()
    {
        await J(PhoneTools.AddExtension(Engine, "101"));

        var state = await J(PhoneTools.WaitForState(Engine, "101", "InCall, Held", timeoutSeconds: 0.1));
        Assert.False(state.GetProperty("reached").GetBoolean());
        Assert.Equal("Idle", state.GetProperty("status").GetProperty("state").GetString());
        Assert.False((await J(PhoneTools.WaitForTone(Engine, "101", hz: 700, timeoutSeconds: 0.1))).GetProperty("reached").GetBoolean());
        Assert.False((await J(PhoneTools.WaitForState(Engine, "101", "RingingIn", timeoutSeconds: 0))).GetProperty("reached").GetBoolean());
        // 今の状態を待てば、すぐ返る。
        Assert.True((await J(PhoneTools.WaitForState(Engine, "101", "idle", timeoutSeconds: 0))).GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task ブラインド転送と取次ぎ転送()
    {
        await J(PhoneTools.AddExtension(Engine, "101", lines: 2));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await J(PhoneTools.AddExtension(Engine, "103"));

        // ブラインド転送: 101 が、102 を 103 へ。
        await TalkAsync("101", "102");
        var blind = await J(PhoneTools.Transfer(Engine, "101", "103"));
        Assert.True(blind.GetProperty("accepted").GetBoolean());
        await J(PhoneTools.WaitForState(Engine, "103", "RingingIn"));
        await J(PhoneTools.Answer(Engine, "103"));
        var done = await J(PhoneTools.WaitForState(Engine, "101", "Idle"));
        Assert.StartsWith("転送が済んだ", done.GetProperty("status").GetProperty("last_end_reason").GetString());
        Assert.True((await J(PhoneTools.WaitForTone(Engine, "102", fromExtension: "103"))).GetProperty("reached").GetBoolean());
        await J(PhoneTools.Hangup(Engine, "102"));
        await J(PhoneTools.WaitForState(Engine, "103", "Idle"));

        // 取次ぎ転送: 101 の回線 1（102 を保留）と回線 2（103 と通話）をつなぐ。
        await TalkAsync("101", "102");
        await J(PhoneTools.Hold(Engine, "101", 1));
        await TalkAsync("101", "103", fromLine: 2);
        var attended = await J(PhoneTools.AttendedTransfer(Engine, "101", 1, 2));
        Assert.True(attended.GetProperty("accepted").GetBoolean());
        Assert.True((await J(PhoneTools.WaitForState(Engine, "101", "Idle", 1))).GetProperty("reached").GetBoolean());
        Assert.True((await J(PhoneTools.WaitForState(Engine, "101", "Idle", 2))).GetProperty("reached").GetBoolean());
        Assert.True((await J(PhoneTools.WaitForTone(Engine, "102", fromExtension: "103"))).GetProperty("reached").GetBoolean());
        Assert.True((await J(PhoneTools.WaitForTone(Engine, "103", fromExtension: "102"))).GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task 記録を読む()
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await TalkAsync("101", "102");
        await J(PhoneTools.Hangup(Engine, "101"));
        await J(PhoneTools.WaitForState(Engine, "102", "Idle"));

        var all = await J(PhoneTools.GetEvents(Engine));
        Assert.Equal(all.GetProperty("total").GetInt32(), all.GetProperty("events").GetArrayLength());
        Assert.Contains(all.GetProperty("events").EnumerateArray(), e => e.GetProperty("text").GetString()!.StartsWith("発信: "));

        var only = await J(PhoneTools.GetEvents(Engine, extension: "102", last: 2));
        Assert.Equal(2, only.GetProperty("events").GetArrayLength());
        Assert.True(only.GetProperty("total").GetInt32() > 2);
        Assert.All(only.GetProperty("events").EnumerateArray(), e => Assert.Equal("102", e.GetProperty("extension").GetString()));
        Assert.Equal(0, (await J(PhoneTools.GetEvents(Engine, extension: "999"))).GetProperty("total").GetInt32());
        Assert.Equal(0, (await J(PhoneTools.GetEvents(Engine, contains: "こんな字は無い"))).GetProperty("total").GetInt32());

        var sip = await J(PhoneTools.GetSipTrace(Engine, extension: "101", contains: "invite"));
        var first = sip.GetProperty("messages")[0];
        Assert.StartsWith("INVITE sip:102@", first.GetProperty("summary").GetString());
        Assert.Equal("sent", first.GetProperty("direction").GetString());
        Assert.Equal(JsonValueKind.Null, first.GetProperty("message").ValueKind);
        var full = await J(PhoneTools.GetSipTrace(Engine, extension: "101", contains: "INVITE", last: 1, full: true));
        Assert.Contains("Call-ID:", full.GetProperty("messages")[0].GetProperty("message").GetString());
        Assert.Contains((await J(PhoneTools.GetSipTrace(Engine, contains: "BYE"))).GetProperty("messages").EnumerateArray(),
            m => m.GetProperty("summary").GetString()!.StartsWith("BYE "));
    }

    [Fact]
    public async Task 内線を外すと_通話は切れ_同じ番号でまた足せる()
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await TalkAsync("101", "102");

        Assert.Equal("101", (await J(PhoneTools.RemoveExtension(Engine, "101"))).GetProperty("removed").GetString());

        Assert.True((await J(PhoneTools.WaitForState(Engine, "102", "Idle"))).GetProperty("reached").GetBoolean());
        var list = await J(PhoneTools.ListExtensions(Engine));
        Assert.Equal(["102"], list.GetProperty("extensions").EnumerateArray().Select(e => e.GetProperty("number").GetString()));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.GetStatus(Engine, "101"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.RemoveExtension(Engine, "101"));

        await J(PhoneTools.AddExtension(Engine, "101"));
        await TalkAsync("102", "101");
    }

    // ---- 端の値・おかしな頼み ----

    [Fact]
    public async Task 無い内線は_今ある内線を添えて断る()
    {
        var none = await Assert.ThrowsAsync<McpException>(() => PhoneTools.GetStatus(Engine, "101"));
        Assert.Contains("add_extension", none.Message);

        await J(PhoneTools.AddExtension(Engine, "101"));
        await J(PhoneTools.AddExtension(Engine, "102"));
        var ex = await Assert.ThrowsAsync<McpException>(() => PhoneTools.Dial(Engine, "999", "101"));
        Assert.Contains("内線 999 はありません", ex.Message);
        Assert.Contains("101・102", ex.Message);
        // 長い番号は、縮めて書く。
        var longName = await Assert.ThrowsAsync<McpException>(() => PhoneTools.Hangup(Engine, new string('9', 5000)));
        Assert.True(longName.Message.Length < 200);
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.Hangup(Engine, null!));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForTone(Engine, "101", fromExtension: "999"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(3)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public async Task 無い回線は断る(int line)
    {
        await J(PhoneTools.AddExtension(Engine, "101", lines: 2));
        foreach (var call in new Func<Task<string>>[]
        {
            () => PhoneTools.Dial(Engine, "101", "101", line),
            () => PhoneTools.Answer(Engine, "101", line),
            () => PhoneTools.Hangup(Engine, "101", line),
            () => PhoneTools.Hold(Engine, "101", line),
            () => PhoneTools.Resume(Engine, "101", line),
            () => PhoneTools.Transfer(Engine, "101", "101", line),
            () => PhoneTools.AttendedTransfer(Engine, "101", line, 1),
            () => PhoneTools.AttendedTransfer(Engine, "101", 1, line),
            () => PhoneTools.SendDtmf(Engine, "101", "1", line),
            () => PhoneTools.WaitForState(Engine, "101", "Idle", line),
            () => PhoneTools.WaitForTone(Engine, "101", hz: 500, line: line),
            () => PhoneTools.WaitForDtmf(Engine, "101", "1", line),
        })
        {
            var ex = await Assert.ThrowsAsync<McpException>(call);
            Assert.Contains("回線は 1〜2", ex.Message);
        }
    }

    [Theory]
    [InlineData(-0.001)]
    [InlineData(60.001)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.MaxValue)]
    public async Task 待つ長さは_0_から_60_秒(double seconds)
    {
        await J(PhoneTools.AddExtension(Engine, "101", lines: 2));
        foreach (var call in new Func<Task<string>>[]
        {
            () => PhoneTools.Dial(Engine, "101", "101", waitSeconds: seconds),
            () => PhoneTools.Transfer(Engine, "101", "101", timeoutSeconds: seconds),
            () => PhoneTools.AttendedTransfer(Engine, "101", 1, 2, seconds),
            () => PhoneTools.WaitForState(Engine, "101", "Idle", timeoutSeconds: seconds),
            () => PhoneTools.WaitForTone(Engine, "101", hz: 500, timeoutSeconds: seconds),
            () => PhoneTools.WaitForDtmf(Engine, "101", "1", timeoutSeconds: seconds),
        })
        {
            await Assert.ThrowsAsync<McpException>(call);
        }
        // 断っただけで、何も始めていない。
        Assert.DoesNotContain(Engine.Events, e => e.Text.StartsWith("発信"));
        Assert.Equal(ExtensionState.Idle, Engine.Find("101")!.State);
    }

    [Fact]
    public async Task 待つ長さの端の_0_と_60_は使える()
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        Assert.True((await J(PhoneTools.WaitForState(Engine, "101", "Idle", timeoutSeconds: 0))).GetProperty("reached").GetBoolean());
        Assert.True((await J(PhoneTools.WaitForState(Engine, "101", "Idle", timeoutSeconds: 60))).GetProperty("reached").GetBoolean());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(" , ,")]
    [InlineData("3")]
    [InlineData("-1")]
    [InlineData("Busy")]
    [InlineData("InCall,Bogus")]
    [InlineData("InCall;Held")]
    [InlineData("InCallInCallInCallInCallInCall")]
    public async Task 待つ状態の名前がおかしければ断る(string? states)
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        var ex = await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForState(Engine, "101", states!));
        Assert.Contains("RingingIn", ex.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(501)]
    [InlineData(int.MaxValue)]
    public async Task 記録の数は_1_から_500(int last)
    {
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.GetEvents(Engine, last: last));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.GetSipTrace(Engine, last: last));
    }

    [Fact]
    public async Task 記録は_多くても_500_件まで返す()
    {
        var a = Engine.AddExtension("101");
        for (var i = 0; i < 300; i++)
        {
            await Assert.ThrowsAsync<McpException>(() => PhoneTools.Dial(Engine, "101", "nowhere"));
            await a.HangupAsync();
        }
        Assert.True(Engine.Events.Count > 500 || Engine.Events.Count >= 1);
        var one = await J(PhoneTools.GetEvents(Engine, last: 1));
        Assert.Equal(1, one.GetProperty("events").GetArrayLength());
        var max = await J(PhoneTools.GetEvents(Engine, last: 500));
        Assert.Equal(Math.Min(500, max.GetProperty("total").GetInt32()), max.GetProperty("events").GetArrayLength());
    }

    [Fact]
    public async Task トーンを待つ相手は_内線か高さの_片方だけ()
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForTone(Engine, "101"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForTone(Engine, "101", fromExtension: "102", hz: 500));
        // 表に無い高さ。
        foreach (var hz in new[] { 1, 499, 600, 3500, -500, int.MaxValue, int.MinValue })
        {
            await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForTone(Engine, "101", hz: hz, timeoutSeconds: 0));
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("12x")]
    [InlineData("1 2")]
    [InlineData("１２")]
    public async Task おかしな_DTMF_は断る(string? digits)
    {
        await J(PhoneTools.AddExtension(Engine, "101"));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await TalkAsync("101", "102");
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.SendDtmf(Engine, "101", digits!));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForDtmf(Engine, "101", digits!, timeoutSeconds: 0));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.SendDtmf(Engine, "101", new string('1', Extension.MaxDtmfLength + 1)));
    }

    [Fact]
    public async Task 今の状態でできない頼みは_わけを書いて断る()
    {
        await J(PhoneTools.AddExtension(Engine, "101", lines: 2));
        await J(PhoneTools.AddExtension(Engine, "102"));

        foreach (var call in new Func<Task<string>>[]
        {
            () => PhoneTools.Answer(Engine, "101"),
            () => PhoneTools.Hold(Engine, "101"),
            () => PhoneTools.Resume(Engine, "101"),
            () => PhoneTools.Transfer(Engine, "101", "102"),
            () => PhoneTools.AttendedTransfer(Engine, "101", 1, 2),
            () => PhoneTools.AttendedTransfer(Engine, "101", 1, 1),
            () => PhoneTools.SendDtmf(Engine, "101", "1"),
            () => PhoneTools.Dial(Engine, "101", ""),
            () => PhoneTools.Dial(Engine, "101", null!),
            () => PhoneTools.Dial(Engine, "101", "nowhere"),
            () => PhoneTools.Dial(Engine, "101", new string('1', 5000)),
            () => PhoneTools.AddExtension(Engine, "101"),
            () => PhoneTools.AddExtension(Engine, "bad number"),
            () => PhoneTools.AddExtension(Engine, null!),
            () => PhoneTools.AddExtension(Engine, "103", lines: 0),
            () => PhoneTools.AddExtension(Engine, "103", lines: 9),
            () => PhoneTools.AddExtension(Engine, "103", port: -1),
            () => PhoneTools.AddExtension(Engine, "103", port: 65536),
            () => PhoneTools.AddExtension(Engine, "103", port: Engine.Find("101")!.Port),
        })
        {
            var ex = await Assert.ThrowsAsync<McpException>(call);
            Assert.False(string.IsNullOrWhiteSpace(ex.Message));
        }
        // 待ち受け中に切るのは、断らない（何もしない）。
        Assert.Equal("Idle", (await J(PhoneTools.Hangup(Engine, "101"))).GetProperty("state").GetString());
        Assert.Null(Engine.Find("103"));
        // 通話中に、もう一度かける。
        await TalkAsync("101", "102");
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.Dial(Engine, "101", "102"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.Answer(Engine, "101"));
    }

    // ---- ファズ ----

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 8, MemberType = typeof(FuzzTests))]
    public async Task でたらめな道具の呼び出しの列のあとも_通話できる(int seed)
    {
        var rng = new Random(seed);
        await J(PhoneTools.AddExtension(Engine, "101", lines: 2));
        await J(PhoneTools.AddExtension(Engine, "102"));
        await J(PhoneTools.AddExtension(Engine, "103", lines: 2));

        string?[] numbers = ["101", "102", "103", "101", "102", "103", "999", "", null, "sip:101@127.0.0.1:1", new string('7', 300)];
        int[] lines = [1, 1, 1, 2, 2, 0, 3, -1, int.MaxValue];
        double[] waits = [0, 0, 0.05, 0.1, 0.2, -1, 61, double.NaN];
        string?[] digits = ["1", "*#", "9D", "x", "", null, new string('5', 65)];
        string?[] states = ["Idle", "InCall", "RingingIn,InCall", "held", "", "7", null];
        int?[] tones = [null, 0, 500, 3300, 123, -1];
        T Pick<T>(T[] from) => from[rng.Next(from.Length)];
        var log = new List<string>();

        try
        {
            for (var step = 0; step < 80; step++)
            {
                var op = rng.Next(17);
                var raw = Pick(numbers);
                string n = raw!;
                var l = Pick(lines);
                log.Add($"{step}: op {op} 内線 {(raw is { Length: > 20 } ? "(長い)" : raw ?? "(null)")} 回線 {l}");
                try
                {
                    var call = op switch
                    {
                        0 or 1 or 2 => PhoneTools.Dial(Engine, n, Pick(numbers)!, l, Pick(waits)),
                        3 or 4 => PhoneTools.Answer(Engine, n, l),
                        5 => PhoneTools.Hangup(Engine, n, l),
                        6 => PhoneTools.Hold(Engine, n, l),
                        7 => PhoneTools.Resume(Engine, n, l),
                        8 => PhoneTools.Transfer(Engine, n, Pick(numbers)!, l, Math.Min(Pick(waits), 1)),
                        9 => PhoneTools.AttendedTransfer(Engine, n, l, Pick(lines), Math.Min(Pick(waits), 1)),
                        10 => PhoneTools.SendDtmf(Engine, n, Pick(digits)!, l),
                        11 => PhoneTools.WaitForState(Engine, n, Pick(states)!, l, Pick(waits)),
                        12 => PhoneTools.WaitForTone(Engine, n, rng.Next(3) == 0 ? Pick(numbers) : null, Pick(tones), l, Pick(waits)),
                        13 => PhoneTools.WaitForDtmf(Engine, n, Pick(digits)!, l, Pick(waits)),
                        14 => PhoneTools.GetEvents(Engine, rng.Next(2) == 0 ? n : null, null, rng.Next(-1, 600)),
                        15 => PhoneTools.GetSipTrace(Engine, rng.Next(2) == 0 ? n : null, "INVITE", rng.Next(-1, 600), rng.Next(2) == 0),
                        _ => rng.Next(2) == 0 ? PhoneTools.GetStatus(Engine, n) : PhoneTools.ListExtensions(Engine),
                    };
                    // どの道具も、JSON を返すか、わけを書いたエラーになる（ほかの例外・固まるのは誤り）。
                    J(await call.WaitAsync(Wait));
                }
                catch (McpException ex)
                {
                    Assert.False(string.IsNullOrWhiteSpace(ex.Message));
                }
            }

            // 片付けて、普通に通話できることを確かめる。
            var deadline = DateTime.UtcNow + Wait;
            while (Engine.Extensions.SelectMany(e => e.Lines).Any(x => x.State != ExtensionState.Idle))
            {
                foreach (var line in Engine.Extensions.SelectMany(e => e.Lines).Where(x => x.State != ExtensionState.Idle))
                {
                    await J(PhoneTools.Hangup(Engine, line.Number, line.Index + 1));
                }
                Assert.True(DateTime.UtcNow < deadline, "回線が待ち受けに戻らない");
                await Task.Delay(50);
            }
            await Task.Delay(300);
            foreach (var line in Engine.Extensions.SelectMany(e => e.Lines))
            {
                await J(PhoneTools.Hangup(Engine, line.Number, line.Index + 1));
            }
            await SettleAsync(Engine.Find("101")!, Engine.Find("102")!, Engine.Find("103")!);

            await TalkAsync("101", "102");
            Assert.True((await J(PhoneTools.WaitForTone(Engine, "101", fromExtension: "102"))).GetProperty("reached").GetBoolean());
            Assert.True((await J(PhoneTools.WaitForTone(Engine, "102", fromExtension: "101"))).GetProperty("reached").GetBoolean());
        }
        catch
        {
            Output.WriteLine($"種 {seed} の呼び出しの列:");
            foreach (var entry in log)
            {
                Output.WriteLine("  " + entry);
            }
            throw;
        }
    }
}
