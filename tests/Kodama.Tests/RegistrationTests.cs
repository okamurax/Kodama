using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>PBX への登録（REGISTER）と、PBX を通した通話。PBX は、テスト用の小さな偽物（FakePbx）。</summary>
public class RegistrationTests(ITestOutputHelper output) : EngineTestBase(output), IAsyncLifetime
{
    private const string Secret = "pw-Kodama-Test-0123"; // pii-ok: テスト用の作り物（偽の PBX にだけ通じる）
    private readonly FakePbx _pbx = new();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await _pbx.DisposeAsync();
    }

    private async Task<Extension> RegisteredAsync(string number, int lines = 1)
    {
        _pbx.Users[number] = Secret;
        var ext = Engine.AddExtension(number, lines: lines, account: new SipAccount(_pbx.Server, number, Secret));
        Assert.True(await ext.WaitForRegistrationAsync(Wait));
        return ext;
    }

    private static async Task TalkingAsync(Extension x, Extension y)
    {
        await x.WaitForStateAsync(ExtensionState.InCall, Wait);
        await y.WaitForStateAsync(ExtensionState.InCall, Wait);
        await x.WaitToHearAsync(y, Wait);
        await y.WaitToHearAsync(x, Wait);
    }

    // ---- 登録 ----

    [Fact]
    public async Task PBX_に登録できる()
    {
        _pbx.Users["101"] = Secret;
        var a = Engine.AddExtension("101", account: new SipAccount(_pbx.Server, "101", Secret));
        Assert.Contains(a.Registration, new[] { RegistrationState.Registering, RegistrationState.Registered });

        Assert.True(await a.WaitForRegistrationAsync(Wait));

        Assert.Equal(RegistrationState.Registered, a.Registration);
        Assert.Null(a.RegistrationError);
        Assert.True(_pbx.Bindings.TryGetValue("101", out var contact));
        Assert.Equal($"127.0.0.1:{a.Port}", contact!.Host);
        Assert.Equal("101", contact.User);
        Assert.Contains(Engine.Events, e => e.Extension == "101" && e.Text.StartsWith("PBX に登録した"));
        // 認証を求められて、答えている。
        Assert.Contains(Engine.SipTrace, t => !t.Sent && t.Summary.StartsWith("SIP/2.0 401"));
        Assert.Contains(Engine.SipTrace, t => t.Sent && t.Summary.StartsWith("REGISTER") && t.Message.Contains("Authorization: Digest"));
        // もう一度待っても、すぐ分かる。
        Assert.True(await a.WaitForRegistrationAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task 内線番号と_PBX_のユーザー名は_違っていてよい()
    {
        _pbx.Users["6001"] = Secret;
        var a = Engine.AddExtension("desk", account: new SipAccount(_pbx.Server, "6001", Secret));
        Assert.True(await a.WaitForRegistrationAsync(Wait));
        Assert.True(_pbx.Bindings.ContainsKey("6001"));
        Assert.False(_pbx.Bindings.ContainsKey("desk"));
    }

    [Fact]
    public async Task パスワードが違えば_登録できず_わけが分かる()
    {
        _pbx.Users["101"] = Secret;
        var a = Engine.AddExtension("101", account: new SipAccount(_pbx.Server, "101", "wrong"));

        Assert.False(await a.WaitForRegistrationAsync(Wait));

        Assert.Equal(RegistrationState.Failed, a.Registration);
        Assert.Contains("403", a.RegistrationError);
        Assert.Empty(_pbx.Bindings);
        Assert.Contains(Engine.Events, e => e.Text.StartsWith("PBX に登録できなかった（403"));
        // 登録できなくても、内線は使える（直接の通話）。
        var b = Engine.AddExtension("102");
        await ConnectAsync(b, a);
    }

    [Fact]
    public async Task PBX_に無いユーザーは_登録できない()
    {
        var a = Engine.AddExtension("101", account: new SipAccount(_pbx.Server, "101", Secret));
        Assert.False(await a.WaitForRegistrationAsync(Wait));
        Assert.Equal(RegistrationState.Failed, a.Registration);
    }

    [Fact]
    public async Task PBX_が答えなければ_登録できない()
    {
        // 誰も聞いていないポート。
        using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port;
        var a = Engine.AddExtension("101", account: new SipAccount($"127.0.0.1:{port}", "101", Secret));

        Assert.Equal(RegistrationState.Registering, a.Registration);
        await Assert.ThrowsAsync<TimeoutException>(() => a.WaitForRegistrationAsync(TimeSpan.FromMilliseconds(200)));
        Assert.False(await a.WaitForRegistrationAsync(TimeSpan.FromSeconds(30)));
        Assert.Equal(RegistrationState.Failed, a.Registration);
        Assert.False(string.IsNullOrWhiteSpace(a.RegistrationError));
    }

    [Fact]
    public async Task 期限の前に_登録し直す()
    {
        _pbx.ForcedExpiry = 2;
        await RegisteredAsync("101");
        var first = _pbx.Registers;

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (_pbx.Registers < first + 2 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }
        Assert.True(_pbx.Registers >= first + 2, $"登録し直していない（{first} → {_pbx.Registers}）");
        Assert.Equal(RegistrationState.Registered, Engine.Find("101")!.Registration);
    }

    [Fact]
    public async Task 内線を外すと_登録を取り消す()
    {
        await RegisteredAsync("101");
        await RegisteredAsync("102");

        Assert.True(await Engine.RemoveExtensionAsync("101"));

        Assert.False(_pbx.Bindings.ContainsKey("101"));
        Assert.True(_pbx.Bindings.ContainsKey("102"));
        Assert.Contains(Engine.SipTrace, t => t.Extension == "101" && t.Sent && t.Message.Contains("Expires: 0") || t.Message.Contains("expires=0"));
    }

    [Fact]
    public async Task アカウントの無い内線は_登録しない()
    {
        var a = Engine.AddExtension("101");
        Assert.Null(a.Account);
        Assert.Equal(RegistrationState.None, a.Registration);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.WaitForRegistrationAsync(Wait));
        await Task.Delay(200);
        Assert.Equal(0, _pbx.Registers);
        Assert.DoesNotContain(Engine.SipTrace, t => t.Summary.StartsWith("REGISTER"));
    }

    [Fact]
    public async Task 待つ長さが負なら断る_片付けたあとは待てない()
    {
        var a = await RegisteredAsync("101");
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.WaitForRegistrationAsync(TimeSpan.FromSeconds(-1)));
        await a.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.WaitForRegistrationAsync(Wait));
    }

    // ---- アカウントの端の値 ----

    public static TheoryData<string?, string?, string?, int> BadAccounts() => new()
    {
        { "", "101", "p", 120 },
        { " ", "101", "p", 120 },
        { null, "101", "p", 120 },
        { "pbx example", "101", "p", 120 },
        { "pbx\r\nVia: x", "101", "p", 120 },
        { "pbx:0", "101", "p", 120 },
        { "pbx:65536", "101", "p", 120 },
        { "pbx:port", "101", "p", 120 },
        { "sip:pbx", "101", "p", 120 },
        { "user@pbx", "101", "p", 120 },
        { new string('a', 256), "101", "p", 120 },
        { "127.0.0.1:5060", "", "p", 120 },
        { "127.0.0.1:5060", null, "p", 120 },
        { "127.0.0.1:5060", "10 1", "p", 120 },
        { "127.0.0.1:5060", "101@pbx", "p", 120 },
        { "127.0.0.1:5060", "101\"", "p", 120 },
        { "127.0.0.1:5060", new string('1', 33), "p", 120 },
        { "127.0.0.1:5060", "101", null, 120 },
        { "127.0.0.1:5060", "101", new string('p', 257), 120 },
        { "127.0.0.1:5060", "101", "p", 9 },
        { "127.0.0.1:5060", "101", "p", 0 },
        { "127.0.0.1:5060", "101", "p", -1 },
        { "127.0.0.1:5060", "101", "p", 86401 },
        { "127.0.0.1:5060", "101", "p", int.MaxValue },
    };

    [Theory]
    [MemberData(nameof(BadAccounts))]
    public void おかしなアカウントでは_足さない(string? server, string? user, string? password, int expiry)
    {
        Assert.Throws<ArgumentException>(() => Engine.AddExtension("101", account: new SipAccount(server!, user!, password!, expiry)));
        Assert.Empty(Engine.Extensions);
        Assert.Empty(Engine.SipTrace);
        Assert.Single(Engine.AddExtension("101").Lines);
    }

    [Theory]
    [InlineData("127.0.0.1:5060", "101", "", 10)]
    [InlineData("pbx.example.com", "a-b_c.d+1*#", "p w", 86400)]
    [InlineData("[::1]:5060", "101", "p", 120)]
    public void 端の値のアカウントは_通る(string server, string user, string password, int expiry)
    {
        // 中身の確かめだけ（内線を足すと、答えない相手への登録が残って、ほかのテストを遅くする）。
        new SipAccount(server, user, password, expiry).Validate();
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 4, MemberType = typeof(FuzzTests))]
    public void でたらめなアカウントは_通るか_ArgumentException_になる(int seed)
    {
        var rng = new Random(seed);
        const string chars = "abc019.:-_@[] \r\n\t\"<>;=/\\%　あ";
        string Any(int max) => new(Enumerable.Range(0, rng.Next(max)).Select(_ => chars[rng.Next(chars.Length)]).ToArray());
        var passed = 0;
        for (var i = 0; i < 3000; i++)
        {
            var account = new SipAccount(
                rng.Next(3) == 0 ? "127.0.0.1:1" : Any(rng.Next(2, 20)), rng.Next(3) == 0 ? "101" : Any(10), Any(10), rng.Next(-5, 200));
            try
            {
                account.Validate();
            }
            catch (ArgumentException)
            {
                // 内線を足すときも、同じわけで断る。
                if (i % 50 == 0)
                {
                    Assert.Throws<ArgumentException>(() => Engine.AddExtension("n" + i, account: account));
                    Assert.Null(Engine.Find("n" + i));
                }
                continue;
            }
            // 通ったなら、中身はまともで、SIP に余計な行を混ぜられない。
            passed++;
            Assert.All(account.Server, c => Assert.True(NetFxShims.IsAsciiLetterOrDigit(c) || ".-:[]".Contains(c)));
            Assert.True(Extension.IsValidNumber(account.User));
            Assert.InRange(account.ExpirySeconds, SipAccount.MinExpirySeconds, SipAccount.MaxExpirySeconds);
        }
        Assert.True(passed > 0);
        Assert.Empty(Engine.Extensions);
    }
    [Fact]
    public async Task パスワードは_記録にも_SIP_にも出ない()
    {
        var a = await RegisteredAsync("101");
        var b = await RegisteredAsync("102");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        Assert.DoesNotContain(Secret, a.Account!.ToString());
        Assert.DoesNotContain(Secret, $"{a.Account}");
        Assert.DoesNotContain(Secret, ((object)a.Account).ToString());
        Assert.DoesNotContain(Engine.Events, e => e.Text.Contains(Secret));
        Assert.DoesNotContain(Engine.SipTrace, t => t.Message.Contains(Secret));
    }

    // ---- PBX を通した通話 ----

    [Fact]
    public async Task PBX_を通して_番号でかけて_通話できる()
    {
        var a = await RegisteredAsync("101");
        var b = await RegisteredAsync("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        // 発信先は PBX。相手には、PBX でのこちらの名前が見える。
        Assert.Equal($"sip:102@{_pbx.Server}", a.RemoteParty);
        Assert.Equal($"sip:101@{_pbx.Server}", b.RemoteParty);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await TalkingAsync(a, b);

        Assert.Equal(1, _pbx.InvitesForwarded);
        Assert.Contains(Engine.SipTrace, t => t.Extension == "101" && !t.Sent && t.Summary.StartsWith("SIP/2.0 407"));
        Assert.Contains(Engine.SipTrace, t => t.Extension == "101" && t.Sent && t.Summary.StartsWith("INVITE")
            && t.Message.Contains("Proxy-Authorization: Digest"));

        // 通話の中のことは、今までどおり。
        await a.SendDtmfAsync("42");
        await b.WaitForDtmfAsync("42", Wait);
        await b.HoldAsync();
        await a.WaitForStateAsync(ExtensionState.Held, Wait);
        await a.WaitForToneAsync(Tones.HoldHz, Wait);
        await b.ResumeAsync();
        await TalkingAsync(a, b);
        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal("相手が切った", b.LastEndReason);

        // 逆向きにも、続けてかけられる。
        var back = b.Dial("101");
        await a.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await a.AnswerAsync();
        Assert.True(await back.WaitAsync(Wait));
        await TalkingAsync(a, b);
    }

    [Fact]
    public async Task PBX_に登録していない番号へは_つながらない()
    {
        var a = await RegisteredAsync("101");
        Engine.AddExtension("102");

        // 102 はこのエンジンにあるが、PBX には登録していない。101 の発信は PBX を通るので、見つからない。
        Assert.False(await a.Dial("102").WaitAsync(Wait));
        Assert.Contains("404", a.LastEndReason);
        Assert.Equal(ExtensionState.Idle, a.State);
        Assert.Equal(ExtensionState.Idle, Engine.Find("102")!.State);
    }

    [Fact]
    public async Task PBX_の内線でも_URI_で直接かけられる()
    {
        var a = await RegisteredAsync("101");
        var b = Engine.AddExtension("102");

        var dial = a.Dial(b.Uri);
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await TalkingAsync(a, b);
        Assert.Equal(0, _pbx.InvitesForwarded);
    }

    [Fact]
    public async Task PBX_の話し中と_取り消し()
    {
        var a = await RegisteredAsync("101");
        var b = await RegisteredAsync("102");
        var c = await RegisteredAsync("103");
        var first = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);

        // 鳴っている 102 へ、103 からかけると話し中。
        Assert.False(await c.Dial("102").WaitAsync(Wait));
        Assert.Contains("486", c.LastEndReason);

        // 発信を取り消すと、相手の呼び出しも止まる。
        await a.HangupAsync();
        Assert.False(await first.WaitAsync(Wait));
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        await SettleAsync(a, b, c);

        var again = c.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.HangupAsync();
        Assert.False(await again.WaitAsync(Wait));
    }

    [Theory]
    [InlineData("")]
    [InlineData("10 2")]
    [InlineData("102;x=y")]
    [InlineData("102\r\nRoute: <sip:evil>")]
    [InlineData("<102>")]
    public async Task PBX_の内線の_おかしな発信先は断る(string destination)
    {
        var a = await RegisteredAsync("101");
        var sip = Engine.SipTrace.Count;
        Exception? thrown = null;
        try { _ = a.Dial(destination); } catch (ArgumentException ex) { thrown = ex; }
        Assert.NotNull(thrown);
        Assert.Equal(ExtensionState.Idle, a.State);
        await Task.Delay(100);
        Assert.DoesNotContain(Engine.SipTrace.Skip(sip), t => t.Summary.StartsWith("INVITE"));
    }

    [Fact]
    public async Task PBX_を通して_ブラインド転送できる()
    {
        var a = await RegisteredAsync("101");
        var b = await RegisteredAsync("102");
        var c = await RegisteredAsync("103");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        // 101 が、102 を 103 へ転送する。102 は、PBX を通して（認証に答えて）103 へかける。
        Assert.True(await a.TransferAsync("103").WaitAsync(Wait));
        await c.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        Assert.Equal($"sip:102@{_pbx.Server}", c.RemoteParty);
        await c.AnswerAsync();

        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        await TalkingAsync(b, c);
        Assert.Equal(2, _pbx.InvitesForwarded);
    }

    [Fact]
    public async Task PBX_を通して_取次ぎ転送できる()
    {
        var a = await RegisteredAsync("101", lines: 2);
        var b = await RegisteredAsync("102");
        var c = await RegisteredAsync("103");
        var first = a.Lines[0].Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await first.WaitAsync(Wait));
        await a.Lines[0].HoldAsync();
        var second = a.Lines[1].Dial("103");
        await c.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await c.AnswerAsync();
        Assert.True(await second.WaitAsync(Wait));

        Assert.True(await a.Lines[0].AttendedTransferAsync(a.Lines[1]).WaitAsync(Wait));

        await a.Lines[0].WaitForStateAsync(ExtensionState.Idle, Wait);
        await a.Lines[1].WaitForStateAsync(ExtensionState.Idle, Wait);
        await TalkingAsync(b, c);
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 4, MemberType = typeof(FuzzTests))]
    public async Task PBX_を通した_でたらめな操作の列のあとも_通話できる(int seed)
    {
        var rng = new Random(seed);
        var exts = new[] { await RegisteredAsync("101"), await RegisteredAsync("102"), await RegisteredAsync("103") };
        var dials = new List<Task<bool>>();
        for (var step = 0; step < 50; step++)
        {
            var ext = exts[rng.Next(exts.Length)];
            try
            {
                switch (rng.Next(8))
                {
                    case 0 or 1 or 2: dials.Add(ext.Dial(rng.Next(6) == 0 ? "999" : exts[rng.Next(exts.Length)].Number)); break;
                    case 3 or 4: await ext.AnswerAsync().WaitAsync(Wait); break;
                    case 5: await ext.HangupAsync().WaitAsync(Wait); break;
                    case 6: await ext.HoldAsync().WaitAsync(Wait); break;
                    default: await Task.Delay(rng.Next(0, 60)); break;
                }
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
            {
                // 今の状態ではできない操作。
            }
        }
        await SettleAsync(exts);
        await Task.WhenAll(dials).WaitAsync(Wait);
        await SettleAsync(exts);

        Assert.All(exts, e => Assert.Equal(RegistrationState.Registered, e.Registration));
        var dial = exts[0].Dial("102");
        await exts[1].WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await exts[1].AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await TalkingAsync(exts[0], exts[1]);
    }
}
