using System.Net;
using Kodama.Core;
using SIPSorcery.SIP;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>BLF（Busy Lamp Field）。SIP サーバーへの購読（SUBSCRIBE）と、知らせ（NOTIFY）でのランプの変化。</summary>
public class BlfTests(ITestOutputHelper output) : EngineTestBase(output), IAsyncLifetime
{
    private const string Secret = "pw-Blf-Test-2468"; // pii-ok: テスト用の作り物（偽の SIP サーバーにだけ通じる）
    private readonly FakePbx _pbx = new();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await _pbx.DisposeAsync();
    }

    private async Task<Phone> RegisteredAsync(string number)
    {
        _pbx.Users[number] = Secret;
        var phone = Engine.AddPhone(number, account: new SipAccount(_pbx.Server, number, Secret));
        Assert.True(await phone.WaitForRegistrationAsync(Wait));
        return phone;
    }

    private static async Task Eventually(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, what);
            await Task.Delay(20);
        }
    }

    // ---- 購読とランプ ----

    [Fact]
    public async Task 購読すると_相手の様子に合わせてランプが変わる()
    {
        _pbx.Hints["202"] = ("terminated", "");
        var a = await RegisteredAsync("201");

        var key = a.AddBlf("202");
        Assert.Equal("202", key.Target);
        Assert.Same(key, a.FindBlf("202"));
        Assert.Equal(BlfState.Idle, await key.WaitForStateAsync(BlfState.Idle, Wait));
        Assert.True(key.IsSubscribed);
        Assert.Null(key.Error);

        await _pbx.SetHintAsync("202", "early", "recipient");
        await key.WaitForStateAsync(BlfState.Ringing, Wait);
        await _pbx.SetHintAsync("202", "confirmed", "recipient");
        await key.WaitForStateAsync(BlfState.InUse, Wait);
        await _pbx.SetHintAsync("202", "terminated");
        await key.WaitForStateAsync(BlfState.Idle, Wait);

        // SIP では: Event: dialog の SUBSCRIBE を、認証に答えて送っている。
        Assert.Contains(Engine.SipTrace, t => t.Sent && t.Summary.StartsWith("SUBSCRIBE sip:202@")
            && t.Message.Contains("Event: dialog") && t.Message.Contains("Authorization: Digest"));
        Assert.Contains(Engine.SipTrace, t => !t.Sent && t.Summary.StartsWith("NOTIFY"));
        Assert.Contains(Engine.Events, e => e.Phone == "201" && e.Text == "BLF 202: 呼び出し中");
        Assert.Contains(Engine.Events, e => e.Phone == "201" && e.Text == "BLF 202: 使用中");
    }

    [Fact]
    public async Task パーク保留の置き場も_同じように見張れる()
    {
        _pbx.Hints["701"] = ("", "");
        var a = await RegisteredAsync("201");
        var key = a.AddBlf("701");
        await key.WaitForStateAsync(BlfState.Idle, Wait);

        // 置き場に通話が置かれると、Asterisk は confirmed と知らせる。
        await _pbx.SetHintAsync("701", "confirmed");
        await key.WaitForStateAsync(BlfState.InUse, Wait);
        await _pbx.SetHintAsync("701", "");
        await key.WaitForStateAsync(BlfState.Idle, Wait);
    }

    [Fact]
    public async Task 一つの電話機に_いくつもの_BLF_キーを足せる()
    {
        _pbx.Hints["202"] = ("terminated", "");
        _pbx.Hints["203"] = ("confirmed", "initiator");
        _pbx.Hints["701"] = ("", "");
        var a = await RegisteredAsync("201");
        var k202 = a.AddBlf("202");
        var k203 = a.AddBlf("203");
        var k701 = a.AddBlf("701");

        await k202.WaitForStateAsync(BlfState.Idle, Wait);
        await k203.WaitForStateAsync(BlfState.InUse, Wait);
        await k701.WaitForStateAsync(BlfState.Idle, Wait);
        Assert.Equal(new[] { "202", "203", "701" }, a.BlfKeys.Select(k => k.Target).ToArray());

        // 知らせは、見張っているキーにだけ届く。
        await _pbx.SetHintAsync("202", "early", "recipient");
        await k202.WaitForStateAsync(BlfState.Ringing, Wait);
        Assert.Equal(BlfState.InUse, k203.State);
        Assert.Equal(BlfState.Idle, k701.State);
    }

    [Fact]
    public async Task 二台の電話機が_同じ番号を見張れる()
    {
        _pbx.Hints["203"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        var b = await RegisteredAsync("202");
        var ka = a.AddBlf("203");
        var kb = b.AddBlf("203");
        await ka.WaitForStateAsync(BlfState.Idle, Wait);
        await kb.WaitForStateAsync(BlfState.Idle, Wait);

        await _pbx.SetHintAsync("203", "confirmed");
        await ka.WaitForStateAsync(BlfState.InUse, Wait);
        await kb.WaitForStateAsync(BlfState.InUse, Wait);
    }

    // ---- 外す・片付ける ----

    [Fact]
    public async Task キーを外すと_購読を取り消す()
    {
        _pbx.Hints["202"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        var key = a.AddBlf("202");
        await key.WaitForStateAsync(BlfState.Idle, Wait);
        Assert.Equal(1, _pbx.ActiveSubscriptions);

        Assert.True(await a.RemoveBlfAsync("202"));

        Assert.Equal(0, _pbx.ActiveSubscriptions);
        Assert.Empty(a.BlfKeys);
        Assert.Null(a.FindBlf("202"));
        Assert.Equal(BlfState.Unknown, key.State);
        Assert.False(key.IsSubscribed);
        Assert.Contains(Engine.SipTrace, t => t.Sent && t.Summary.StartsWith("SUBSCRIBE") && t.Message.Contains("Expires: 0"));
        // 外したあとに届く終わりの知らせにも、知らない購読（481）とは返さない。
        Assert.DoesNotContain(Engine.SipTrace, t => t.Sent && t.Summary.StartsWith("SIP/2.0 481"));
        // 同じ番号を、また足せる。
        await a.AddBlf("202").WaitForStateAsync(BlfState.Idle, Wait);
        Assert.False(await a.RemoveBlfAsync("999"));
    }

    [Fact]
    public async Task 電話機を外すと_購読も取り消す()
    {
        _pbx.Hints["202"] = ("terminated", "");
        _pbx.Hints["203"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        await a.AddBlf("202").WaitForStateAsync(BlfState.Idle, Wait);
        await a.AddBlf("203").WaitForStateAsync(BlfState.Idle, Wait);
        Assert.Equal(2, _pbx.ActiveSubscriptions);

        Assert.True(await Engine.RemovePhoneAsync("201"));

        Assert.Equal(0, _pbx.ActiveSubscriptions);
        Assert.Throws<ObjectDisposedException>(() => a.AddBlf("204"));
    }

    [Fact]
    public async Task 名前を引き終える前に_BLFのある電話機を外しても_片付けが終わる()
    {
        // SIP サーバーを名前（localhost）で書くと、場所を引いてから登録と購読を始める。引き終える前に外す
        // （2026-12-21 のレビュー。前は、BLF が場所をいつまでも待ち、外す処理が終わらなかった）。
        _pbx.Hints["202"] = ("terminated", "");
        for (var i = 0; i < 12; i++)
        {
            var number = $"2{10 + i}";
            _pbx.Users[number] = Secret;
            var phone = Engine.AddPhone(number, account: new SipAccount($"localhost:{_pbx.Port}", number, Secret));
            phone.AddBlf("202");
            var removed = Engine.RemovePhoneAsync(number);
            Assert.Same(removed, await Task.WhenAny(removed, Task.Delay(Wait)));
            Assert.True(await removed);
        }
    }

    // ---- 購読できないとき・購読が切れたとき ----

    [Fact]
    public async Task 見張れない番号は_不明のままで_わけが分かる()
    {
        var a = await RegisteredAsync("201");
        var key = a.AddBlf("299"); // 偽の SIP サーバーに hint が無い。

        await Eventually(() => key.Error != null, "購読できなかったわけが出ない");
        Assert.Contains("404", key.Error);
        Assert.Equal(BlfState.Unknown, key.State);
        Assert.False(key.IsSubscribed);
        Assert.Contains(Engine.Events, e => e.Text.StartsWith("BLF 299: 購読できなかった（404"));
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => key.WaitForStateAsync(BlfState.Idle, TimeSpan.FromMilliseconds(100)));
        Assert.Contains("404", ex.Message);
    }

    [Fact]
    public async Task パスワードが違えば_購読できない()
    {
        _pbx.Hints["202"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        _pbx.Users["201"] = "another-secret"; // pii-ok: テスト用の作り物
        var key = a.AddBlf("202");

        await Eventually(() => key.Error != null, "購読できなかったわけが出ない");
        Assert.Contains("403", key.Error);
        Assert.Equal(BlfState.Unknown, key.State);
    }

    [Fact]
    public async Task SIP_サーバーが購読を終えたら_購読し直す()
    {
        _pbx.Hints["202"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        var key = a.AddBlf("202");
        await key.WaitForStateAsync(BlfState.Idle, Wait);
        var before = _pbx.Subscribes;

        await _pbx.TerminateSubscriptionsAsync();

        await Eventually(() => _pbx.ActiveSubscriptions == 1 && _pbx.Subscribes > before, "購読し直さない");
        await key.WaitForStateAsync(BlfState.Idle, Wait);
        await _pbx.SetHintAsync("202", "confirmed");
        await key.WaitForStateAsync(BlfState.InUse, Wait);
        Assert.Contains(Engine.Events, e => e.Text.StartsWith("BLF 202: SIP サーバーが購読を終えた"));
    }

    [Fact]
    public async Task 期限の前に購読し直し_SIP_サーバーが忘れていたら新しく購読する()
    {
        _pbx.Hints["202"] = ("terminated", "");
        _pbx.ForcedSubscribeExpiry = 2;
        var a = await RegisteredAsync("201");
        var key = a.AddBlf("202");
        await key.WaitForStateAsync(BlfState.Idle, Wait);
        var first = _pbx.Subscribes;

        // 期限（2 秒）の前に、同じ購読のまま頼み直す。
        await Eventually(() => _pbx.Subscribes > first, "期限の前に購読し直さない");

        // SIP サーバーが購読を忘れても（再起動など）、481 を受けて新しく購読する。
        _pbx.ForgetSubscriptions();
        await Eventually(() => _pbx.ActiveSubscriptions == 1, "新しく購読し直さない");
        await _pbx.SetHintAsync("202", "early", "recipient");
        await key.WaitForStateAsync(BlfState.Ringing, Wait);
        Assert.Contains(Engine.SipTrace, t => !t.Sent && t.Summary.StartsWith("SIP/2.0 481"));
    }

    // ---- 足せないとき ----

    [Fact]
    public void SIP_サーバーに登録しない電話機には_BLF_キーを足せない()
    {
        var a = Engine.AddPhone("101");
        var ex = Assert.Throws<InvalidOperationException>(() => a.AddBlf("102"));
        Assert.Contains("SIP サーバーに登録しない", ex.Message);
        Assert.Empty(a.BlfKeys);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("20 2")]
    [InlineData("202@pbx")]
    [InlineData("内線")]
    public async Task 見張る番号に使えない字は_断る(string target)
    {
        var a = await RegisteredAsync("201");
        Assert.Throws<ArgumentException>(() => a.AddBlf(target));
        Assert.Throws<ArgumentException>(() => a.AddBlf(null!));
        Assert.Empty(a.BlfKeys);
    }

    [Fact]
    public async Task 同じ番号のキーは_二つ足せない()
    {
        _pbx.Hints["202"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        a.AddBlf("202");
        var ex = Assert.Throws<InvalidOperationException>(() => a.AddBlf("202"));
        Assert.Contains("もうあります", ex.Message);
        Assert.Single(a.BlfKeys);
    }

    [Fact]
    public async Task キーの数には上限がある()
    {
        var a = await RegisteredAsync("201");
        for (var i = 0; i < Phone.MaxBlfKeys; i++)
        {
            a.AddBlf($"9{i:00}");
        }
        Assert.Throws<InvalidOperationException>(() => a.AddBlf("999"));
        Assert.Equal(Phone.MaxBlfKeys, a.BlfKeys.Count);
    }

    [Fact]
    public async Task 知らない購読の知らせには_481_を返し_購読中の知らせには_200_を返す()
    {
        _pbx.Hints["202"] = ("terminated", "");
        var a = await RegisteredAsync("201");
        var key = a.AddBlf("202");
        await key.WaitForStateAsync(BlfState.Idle, Wait);

        // 別の送り手から、どの購読でもない Call-ID の NOTIFY を送る。
        var sender = new SIPTransport();
        sender.AddSIPChannel(new SIPUDPChannel(new IPEndPoint(IPAddress.Loopback, 0)));
        var answer = new TaskCompletionSource<SIPResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
        sender.SIPTransportResponseReceived += (_, _, response) =>
        {
            answer.TrySetResult(response);
            return Task.CompletedTask;
        };
        try
        {
            var uri = SIPURI.ParseSIPURI($"sip:201@127.0.0.1:{a.Port}");
            var notify = SIPRequest.GetRequest(SIPMethodsEnum.NOTIFY, uri,
                new SIPToHeader(null, uri, "to-tag"), new SIPFromHeader(null, SIPURI.ParseSIPURI("sip:202@127.0.0.1"), "from-tag"));
            notify.Header.Event = "dialog";
            notify.Header.SubscriptionState = "active";
            await sender.SendRequestAsync(new SIPEndPoint(SIPProtocolsEnum.udp, new IPEndPoint(IPAddress.Loopback, a.Port)), notify);
            Assert.Equal(SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist, (await answer.Task.WaitAsync(Wait)).Status);
        }
        finally
        {
            sender.Shutdown();
        }
        // 購読中のキーへの知らせには、200 を返している。
        Assert.Contains(Engine.SipTrace, t => t.Sent && t.Summary.StartsWith("SIP/2.0 200") && t.Message.Contains("NOTIFY"));
        Assert.Equal(BlfState.Idle, key.State);
    }

    // ---- dialog-info の読み方 ----

    private const string Head = "<?xml version=\"1.0\"?><dialog-info xmlns=\"urn:ietf:params:xml:ns:dialog-info\" version=\"3\" state=\"full\" entity=\"sip:202@pbx\">";

    [Theory]
    [InlineData("", BlfState.Idle)]
    [InlineData("<dialog id=\"202\"><state>terminated</state></dialog>", BlfState.Idle)]
    [InlineData("<dialog id=\"202\" direction=\"recipient\"><state>early</state></dialog>", BlfState.Ringing)]
    [InlineData("<dialog id=\"202\" direction=\"recipient\"><state>proceeding</state></dialog>", BlfState.Ringing)]
    [InlineData("<dialog id=\"202\" direction=\"initiator\"><state>early</state></dialog>", BlfState.InUse)]
    [InlineData("<dialog id=\"202\"><state>trying</state></dialog>", BlfState.InUse)]
    [InlineData("<dialog id=\"202\" direction=\"recipient\"><state>confirmed</state></dialog>", BlfState.InUse)]
    [InlineData("<dialog id=\"202\"><state> CONFIRMED </state></dialog>", BlfState.InUse)]
    // 保留中（Asterisk は、confirmed に保留の印を付けて知らせる）。
    [InlineData("<dialog id=\"202\" direction=\"recipient\"><state>confirmed</state><local><target uri=\"sip:202@pbx\"><param pname=\"+sip.rendering\" pvalue=\"no\"/></target></local></dialog>", BlfState.InUse)]
    // 通話中に着信（鳴っていることを先に見せる）。
    [InlineData("<dialog id=\"a\"><state>confirmed</state></dialog><dialog id=\"b\" direction=\"recipient\"><state>early</state></dialog>", BlfState.Ringing)]
    public void dialog_info_をランプの状態にする(string dialogs, BlfState expected)
    {
        Assert.Equal(expected, BlfKey.ParseDialogInfo(Head + dialogs + "</dialog-info>"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("not xml")]
    [InlineData("<dialog-info")]
    [InlineData("<presence xmlns=\"urn:ietf:params:xml:ns:pidf\"/>")]
    public void 読めない中身は_null(string body)
    {
        Assert.Null(BlfKey.ParseDialogInfo(body));
    }

    [Fact]
    public void 状態の言葉()
    {
        Assert.Equal("空き", BlfKey.Text(BlfState.Idle));
        Assert.Equal("呼び出し中", BlfKey.Text(BlfState.Ringing));
        Assert.Equal("使用中", BlfKey.Text(BlfState.InUse));
        Assert.Equal("不明", BlfKey.Text(BlfState.Unknown));
    }
}
