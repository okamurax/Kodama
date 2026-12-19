using System.Net;
using System.Net.Sockets;
using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>境界の確認: 端の値・おかしな入力・順番の違う操作・同時の操作。</summary>
public class BoundaryTests : EngineTestBase
{
    public BoundaryTests(ITestOutputHelper output) : base(output) { }

    // ---- 内線番号 ----

    [Theory]
    [InlineData("1")]
    [InlineData("101")]
    [InlineData("0")]
    [InlineData("*72")]
    [InlineData("#9")]
    [InlineData("+81-3.x_Y")]
    [InlineData("abcXYZ")]
    [InlineData("12345678901234567890123456789012")] // ちょうど 32 字
    public void 使える内線番号は_足せる(string number)
    {
        var ext = Engine.AddExtension(number);
        Assert.Equal(number, ext.Number);
        Assert.InRange(ext.Port, 1, 65535);
        Assert.Equal($"sip:{number}@127.0.0.1:{ext.Port}", ext.Uri);
        Assert.Same(ext, Engine.Find(number));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\t")]
    [InlineData("10 1")]
    [InlineData(" 101")]
    [InlineData("101 ")]
    [InlineData("101\n")]
    [InlineData("101\r\nVia: x")]
    [InlineData("101@host")]
    [InlineData("sip:101")]
    [InlineData("10:1")]
    [InlineData("10;1")]
    [InlineData("10/1")]
    [InlineData("10<1>")]
    [InlineData("10\"1")]
    [InlineData("10%1")]
    [InlineData("内線")]
    [InlineData("１０１")] // 全角の数字
    [InlineData("101\0")]
    [InlineData("123456789012345678901234567890123")] // 33 字
    public void 使えない内線番号は_足せない(string number)
    {
        Assert.Throws<ArgumentException>(() => Engine.AddExtension(number));
        Assert.Empty(Engine.Extensions);
    }

    [Fact]
    public void 内線番号が_null_なら_足せない()
    {
        Assert.Throws<ArgumentException>(() => Engine.AddExtension(null!));
        Assert.Null(Engine.Find(null!));
    }

    [Fact]
    public void 同じ内線番号は_2_台目を足せない()
    {
        var first = Engine.AddExtension("101");
        Assert.Throws<InvalidOperationException>(() => Engine.AddExtension("101"));
        Assert.Single(Engine.Extensions);
        Assert.Same(first, Engine.Find("101"));
    }

    [Fact]
    public void 内線番号は_大文字と小文字を区別する()
    {
        var lower = Engine.AddExtension("abc");
        var upper = Engine.AddExtension("ABC");
        Assert.NotSame(lower, upper);
        Assert.Null(Engine.Find("Abc"));
    }

    // ---- ポート ----

    [Theory]
    [InlineData(-1)]
    [InlineData(65536)]
    [InlineData(int.MinValue)]
    [InlineData(int.MaxValue)]
    public void 範囲の外のポートは_足せない(int port)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => Engine.AddExtension("101", port));
        Assert.Empty(Engine.Extensions);
    }

    [Fact]
    public void ポートを指定して_足せる()
    {
        // 空いているポートを調べてから使うまでの間に、並んで動くほかのテストに取られることがある。取られたら選び直す。
        for (var attempt = 0; ; attempt++)
        {
            var port = FreeUdpPort();
            try
            {
                var ext = Engine.AddExtension("101", port);
                Assert.Equal(port, ext.Port);
                return;
            }
            catch (InvalidOperationException) when (attempt < 5)
            {
                Assert.Empty(Engine.Extensions);
            }
        }
    }

    [Fact]
    public async Task 使われているポートは_足せず_ほかの内線は足せる()
    {
        var a = Engine.AddExtension("101");
        Assert.ThrowsAny<Exception>(() => Engine.AddExtension("102", a.Port));
        Assert.Single(Engine.Extensions);
        Assert.Null(Engine.Find("102"));

        // 失敗のあとも、同じ番号で足し直せて、通話できる。
        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);
    }

    [Fact]
    public void 内線を_たくさん足せる()
    {
        var ports = new HashSet<int>();
        for (var i = 0; i < 50; i++)
        {
            Assert.True(ports.Add(Engine.AddExtension((1000 + i).ToString()).Port));
        }
        Assert.Equal(50, Engine.Extensions.Count);
    }

    // ---- 発信先 ----

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("\r\n")]
    [InlineData("10 2")]
    [InlineData("102\r\nX: y")]
    [InlineData("sip:")]
    [InlineData("sip:@")]
    [InlineData("sip:102@")]
    [InlineData("@")]
    [InlineData("102@")]
    [InlineData("sip:102@127.0.0.1:0")]
    [InlineData("sip:102@127.0.0.1:65536")]
    [InlineData("sip:102@127.0.0.1:-1")]
    [InlineData("sip:102@127.0.0.1:abc")]
    [InlineData("sip:102@127.0.0.1:99999999999999999999")]
    [InlineData("sip:102@:5060")]
    [InlineData("sip:102@[::1")]
    [InlineData("sip:102@host name")]
    [InlineData("sip:102@ho<st")]
    public void 読めない発信先は_発信せずに断る(string destination)
    {
        var a = Engine.AddExtension("101");
        Assert.Throws<ArgumentException>(() => { _ = a.Dial(destination); });
        Assert.Equal(ExtensionState.Idle, a.State);
        Assert.Empty(Engine.SipTrace);
    }

    [Theory]
    [InlineData("999")]
    [InlineData("102x")]
    [InlineData("tel:102")]
    [InlineData("１０２")]
    public void 知らない発信先は_発信せずに断る(string destination)
    {
        var a = Engine.AddExtension("101");
        Engine.AddExtension("102");
        Assert.Throws<InvalidOperationException>(() => { _ = a.Dial(destination); });
        Assert.Equal(ExtensionState.Idle, a.State);
        Assert.Empty(Engine.SipTrace);
    }

    [Fact]
    public void 発信先が_null_なら_断る()
    {
        var a = Engine.AddExtension("101");
        Assert.Throws<ArgumentException>(() => { _ = a.Dial(null!); });
    }

    [Fact]
    public void 発信先の長さは_256_字まで()
    {
        var a = Engine.AddExtension("101");
        var prefix = "sip:";
        var suffix = "@127.0.0.1:9";

        var tooLong = prefix + new string('u', PhoneEngine.MaxDestinationLength + 1 - prefix.Length - suffix.Length) + suffix;
        Assert.Equal(PhoneEngine.MaxDestinationLength + 1, tooLong.Length);
        Assert.Throws<ArgumentException>(() => { _ = a.Dial(tooLong); });
        Assert.Throws<ArgumentException>(() => { _ = a.Dial(new string('9', 100_000)); });
        Assert.Equal(ExtensionState.Idle, a.State);
    }

    [Fact]
    public async Task ちょうど_256_字の発信先は_発信できる()
    {
        var a = Engine.AddExtension("101");
        var prefix = "sip:";
        var suffix = "@127.0.0.1:9";
        var longest = prefix + new string('u', PhoneEngine.MaxDestinationLength - prefix.Length - suffix.Length) + suffix;
        Assert.Equal(PhoneEngine.MaxDestinationLength, longest.Length);

        var dial = a.Dial(longest);
        await a.HangupAsync();
        Assert.False(await dial.WaitAsync(Wait));
        Assert.Equal(ExtensionState.Idle, a.State);
    }

    [Fact]
    public void 自分自身には_かけられない()
    {
        var a = Engine.AddExtension("101");
        Assert.Throws<InvalidOperationException>(() => { _ = a.Dial("101"); });
        Assert.Equal(ExtensionState.Idle, a.State);
    }

    [Fact]
    public async Task 前後の空白は_取って発信する()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        var dial = a.Dial("  102\t");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
    }

    [Theory]
    [InlineData("sip:102@127.0.0.1:{0}")]
    [InlineData("SIP:102@127.0.0.1:{0}")]
    [InlineData("102@127.0.0.1:{0}")]
    [InlineData("sip:anything@127.0.0.1:{0}")]
    [InlineData("sip:127.0.0.1:{0}")]
    public async Task SIP_の_URI_で発信できる(string format)
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        var dial = a.Dial(string.Format(format, b.Port));
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
    }

    [Fact]
    public async Task 誰も聞いていないポートへの発信は_取り消せる()
    {
        var a = Engine.AddExtension("101");
        var dial = a.Dial($"sip:nobody@127.0.0.1:{FreeUdpPort()}");
        Assert.Contains(a.State, new[] { ExtensionState.Dialing, ExtensionState.Idle });

        await Task.Delay(200);
        await a.HangupAsync();
        Assert.False(await dial.WaitAsync(Wait));
        Assert.Equal(ExtensionState.Idle, a.State);
    }

    [Theory]
    [InlineData("sips:102@127.0.0.1")]
    [InlineData("SIPS:102@127.0.0.1:5061")]
    [InlineData("sip:102@127.0.0.256")]
    [InlineData("sip:102@1.2.3")]
    [InlineData("sip:102@999")]
    public void まだ対応していない_引けない発信先は_断る(string destination)
    {
        var a = Engine.AddExtension("101");
        Assert.Throws<ArgumentException>(() => { _ = a.Dial(destination); });
        Assert.Equal(ExtensionState.Idle, a.State);
        Assert.Empty(Engine.SipTrace);
    }

    [Fact]
    public async Task 発信した直後に取り消しても_落ちずに終わる()
    {
        // SIPUserAgent.Cancel は、発信の準備が済む前に呼ぶと例外を出す。その間に取り消しても困らないこと。
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        for (var i = 0; i < 30; i++)
        {
            var dial = a.Dial("102");
            await a.HangupAsync();
            Assert.Equal(ExtensionState.Idle, a.State);
            Assert.Equal("発信を取り消した", a.LastEndReason);
            Assert.False(await dial.WaitAsync(Wait));
        }
        await SettleAsync(a, b);
        await ConnectAsync(a, b);
    }

    [Fact]
    public async Task 取り消してすぐかけ直すと_かけ直したほうがつながる()
    {
        // 取り消した前の発信の知らせ（487）が、かけ直した発信を終わらせないこと。
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        var c = Engine.AddExtension("103");
        for (var i = 0; i < 10; i++)
        {
            var first = a.Dial("102");
            if (i % 2 == 0)
            {
                await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
            }
            await a.HangupAsync();
            var second = a.Dial("103");

            Assert.False(await first.WaitAsync(Wait));
            await c.WaitForStateAsync(ExtensionState.RingingIn, Wait);
            await c.AnswerAsync();
            Assert.True(await second.WaitAsync(Wait));
            Assert.Equal(ExtensionState.InCall, a.State);
            Assert.Contains("103", a.RemoteParty);

            await a.HangupAsync();
            await SettleAsync(a, b, c);
        }
    }

    [Fact]
    public async Task 鳴った瞬間に出ても_必ずつながる()
    {
        // AI は、人と違って、鳴った瞬間に出る。呼び出し（180）の確認（PRACK）と行き違っても、つながること。
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        for (var i = 0; i < 150; i++)
        {
            var dial = a.Dial("102");
            await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
            await b.AnswerAsync();
            Assert.True(await dial.WaitAsync(Wait), $"{i} 回目");
            Assert.Equal(ExtensionState.InCall, a.State);
            Assert.Equal(ExtensionState.InCall, b.State);

            if (i % 2 == 0)
            {
                await a.HangupAsync();
                await b.WaitForStateAsync(ExtensionState.Idle, Wait);
            }
            else
            {
                await b.HangupAsync();
                await a.WaitForStateAsync(ExtensionState.Idle, Wait);
            }
        }
    }

    // ---- 順番の違う操作 ----

    [Fact]
    public async Task 待ち受け中に切っても_何も起きない()
    {
        var a = Engine.AddExtension("101");
        await a.HangupAsync();
        await a.HangupAsync();
        Assert.Equal(ExtensionState.Idle, a.State);
        Assert.Null(a.LastEndReason);
        Assert.Null(a.RemoteParty);
        Assert.Empty(Engine.SipTrace);
    }

    [Fact]
    public async Task 着信が無いのに出ようとすると_断る()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");

        await Assert.ThrowsAsync<InvalidOperationException>(() => a.AnswerAsync());

        // 発信中の側も、通話中の側も、出るものは無い。
        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.AnswerAsync());
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.AnswerAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.AnswerAsync());

        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.Equal(ExtensionState.InCall, b.State);
    }

    [Fact]
    public async Task 待ち受け中でなければ_発信できない()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        var c = Engine.AddExtension("103");

        var dial = a.Dial("102");
        Assert.Throws<InvalidOperationException>(() => { _ = a.Dial("103"); });   // 発信中
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        Assert.Throws<InvalidOperationException>(() => { _ = b.Dial("103"); });   // 着信中
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        Assert.Throws<InvalidOperationException>(() => { _ = a.Dial("103"); });   // 通話中
        Assert.Throws<InvalidOperationException>(() => { _ = b.Dial("103"); });

        Assert.Equal(ExtensionState.Idle, c.State);
        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.Equal(ExtensionState.InCall, b.State);
    }

    [Fact]
    public async Task 両方が同時に切っても_待ち受けに戻る()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);

        await Task.WhenAll(Task.Run(() => a.HangupAsync()), Task.Run(() => b.HangupAsync()));
        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);

        await SettleAsync(a, b);
        await ConnectAsync(a, b);
    }

    [Fact]
    public async Task 互いに同時にかけ合っても_固まらない()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");

        var ab = a.Dial("102");
        var ba = b.Dial("101");
        // ふつうは、どちらも相手が発信中なので話し中で断られる。
        // ただし、片方が断られて待ち受けに戻ったところへ、もう片方の発信が届けば、そちらは鳴る（これも正しい）。
        // どちらになっても、切れば両方の発信が終わり、待ち受けに戻る。
        await Task.WhenAny(Task.WhenAll(ab, ba), Task.Delay(500));
        await SettleAsync(a, b);
        Assert.False(await ab.WaitAsync(Wait));
        Assert.False(await ba.WaitAsync(Wait));
        await SettleAsync(a, b);
        await ConnectAsync(a, b);
    }

    // ---- 同時の操作 ----

    [Fact]
    public async Task 同時に何度発信しても_始まるのは_1_回だけ()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");

        var started = 0;
        var refused = 0;
        var gate = new ManualResetEventSlim();
        var tasks = Enumerable.Range(0, 32).Select(i => Task.Run(() =>
        {
            gate.Wait();
            try
            {
                a.Dial("102").GetType();
                Interlocked.Increment(ref started);
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref refused);
            }
        })).ToArray();
        gate.Set();
        await Task.WhenAll(tasks);

        Assert.Equal(1, started);
        Assert.Equal(31, refused);
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        Assert.Single(Engine.SipTrace, t => t.Sent && t.Extension == "101" && t.Summary.StartsWith("INVITE"));
    }

    [Fact]
    public async Task 同時に何度出ても_出るのは_1_回だけ()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);

        var answered = 0;
        var refused = 0;
        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            try
            {
                await b.AnswerAsync();
                Interlocked.Increment(ref answered);
            }
            catch (InvalidOperationException)
            {
                Interlocked.Increment(ref refused);
            }
        })));

        Assert.Equal(1, answered);
        Assert.Equal(15, refused);
        Assert.True(await dial.WaitAsync(Wait));
        Assert.Equal(ExtensionState.InCall, b.State);
    }

    [Fact]
    public async Task 同時に何度切っても_BYE_は_1_回だけ()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);

        await Task.WhenAll(Enumerable.Range(0, 32).Select(_ => Task.Run(() => a.HangupAsync())));
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal("自分で切った", a.LastEndReason);
        Assert.Equal("相手が切った", b.LastEndReason);
        Assert.Single(Engine.SipTrace, t => t.Sent && t.Extension == "101" && t.Summary.StartsWith("BYE"));
    }

    // ---- 待つ ----

    [Fact]
    public async Task もう望む状態なら_待ち時間が_0_でもすぐ戻る()
    {
        var a = Engine.AddExtension("101");
        Assert.Equal(ExtensionState.Idle, await a.WaitForStateAsync(ExtensionState.Idle, TimeSpan.Zero));
    }

    [Fact]
    public async Task 望む状態にならなければ_時間切れになる()
    {
        var a = Engine.AddExtension("101");
        await Assert.ThrowsAsync<TimeoutException>(() => a.WaitForStateAsync(ExtensionState.InCall, TimeSpan.Zero));
        var ex = await Assert.ThrowsAsync<TimeoutException>(
            () => a.WaitForStateAsync(ExtensionState.InCall, TimeSpan.FromMilliseconds(50)));
        Assert.Contains("101", ex.Message);
    }

    [Fact]
    public async Task 待つ時間が負_条件が_null_なら_断る()
    {
        var a = Engine.AddExtension("101");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => a.WaitForStateAsync(ExtensionState.Idle, TimeSpan.FromMilliseconds(-1)));
        await Assert.ThrowsAsync<ArgumentNullException>(
            () => a.WaitForStateAsync((Func<ExtensionState, bool>)null!, Wait));
    }

    [Fact]
    public async Task 待つのは_取り消せる()
    {
        var a = Engine.AddExtension("101");
        using var cts = new CancellationTokenSource();
        var waiting = a.WaitForStateAsync(ExtensionState.InCall, Wait, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    [Fact]
    public async Task 状態の知らせは_順番どおりに届く()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        var seenA = new List<(ExtensionState, ExtensionState)>();
        var seenB = new List<(ExtensionState, ExtensionState)>();
        a.StateChanged += (_, prev, next) => { lock (seenA) { seenA.Add((prev, next)); } };
        b.StateChanged += (_, prev, next) => { lock (seenB) { seenB.Add((prev, next)); } };

        await ConnectAsync(a, b);
        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);

        Assert.Equal(
            new[]
            {
                (ExtensionState.Idle, ExtensionState.Dialing),
                (ExtensionState.Dialing, ExtensionState.RingingOut),
                (ExtensionState.RingingOut, ExtensionState.InCall),
                (ExtensionState.InCall, ExtensionState.Idle),
            },
            seenA);
        Assert.Equal(
            new[]
            {
                (ExtensionState.Idle, ExtensionState.RingingIn),
                (ExtensionState.RingingIn, ExtensionState.InCall),
                (ExtensionState.InCall, ExtensionState.Idle),
            },
            seenB);
    }

    [Fact]
    public async Task 状態の聞き手が失敗しても_電話は動く()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        a.StateChanged += (_, _, _) => throw new InvalidOperationException("聞き手の失敗");
        b.StateChanged += (_, _, _) => throw new InvalidOperationException("聞き手の失敗");
        Engine.EventLogged += _ => throw new InvalidOperationException("聞き手の失敗");

        await ConnectAsync(a, b);
        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
    }

    // ---- 片付け ----

    [Fact]
    public async Task 通話中に片付けると_相手は切られる()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);

        await a.DisposeAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal("相手が切った", b.LastEndReason);
    }

    [Fact]
    public async Task 片付けたあとは_使えない_2_度片付けてもよい()
    {
        var a = Engine.AddExtension("101");
        await a.DisposeAsync();
        await a.DisposeAsync();

        Assert.Throws<ObjectDisposedException>(() => { _ = a.Dial("102"); });
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.AnswerAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.HangupAsync());
        Assert.Equal(ExtensionState.Idle, a.State);
    }

    [Fact]
    public async Task エンジンを片付けたあとは_内線を足せない()
    {
        var engine = new PhoneEngine();
        var a = engine.AddExtension("101");
        var b = engine.AddExtension("102");
        await ConnectAsync(a, b);

        await engine.DisposeAsync();
        await engine.DisposeAsync();
        Assert.Empty(engine.Extensions);
        Assert.Throws<ObjectDisposedException>(() => engine.AddExtension("103"));
        Assert.Equal(ExtensionState.Idle, a.State);
    }

    [Fact]
    public async Task 片付けたポートは_すぐ使い直せる()
    {
        var engine = new PhoneEngine();
        var port = engine.AddExtension("101").Port;
        await engine.DisposeAsync();

        Assert.Equal(port, Engine.AddExtension("101", port).Port);
    }

    [Fact]
    public async Task 記録は_上限を越えたら古いものから捨てる()
    {
        const int Limit = 20;
        await using var engine = new PhoneEngine(maxLogEntries: Limit);
        Assert.Equal(Limit, engine.MaxLogEntries);
        var a = engine.AddExtension("101");
        var b = engine.AddExtension("102");
        var first = engine.Events[0];

        for (var i = 0; i < 10; i++)
        {
            await ConnectAsync(a, b);
            await a.HangupAsync();
            await b.WaitForStateAsync(ExtensionState.Idle, Wait);
            Assert.InRange(engine.Events.Count, 1, Limit);
            Assert.InRange(engine.SipTrace.Count, 1, Limit);
        }

        Assert.Equal(Limit, engine.Events.Count);
        Assert.Equal(Limit, engine.SipTrace.Count);
        Assert.NotEqual(first, engine.Events[0]);
        // 残っているのは新しいほうで、順番は古い順のまま。
        Assert.Equal(engine.Events.OrderBy(e => e.Time).Select(e => e.Time), engine.Events.Select(e => e.Time));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void 記録の上限は_1_以上(int limit)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new PhoneEngine(maxLogEntries: limit));
    }

    [Fact]
    public async Task 記録の上限が_1_でも動く()
    {
        await using var engine = new PhoneEngine(maxLogEntries: 1);
        var a = engine.AddExtension("101");
        var b = engine.AddExtension("102");
        await ConnectAsync(a, b);
        Assert.Single(engine.Events);
        Assert.Single(engine.SipTrace);
    }

    private static int FreeUdpPort()
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        socket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)socket.LocalEndPoint!).Port;
    }
}
