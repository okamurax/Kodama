using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>保留・解除と、DTMF（プッシュ信号）の送り受け。</summary>
public class HoldDtmfTests(ITestOutputHelper output) : EngineTestBase(output)
{
    private async Task<(Extension A, Extension B)> CallAsync()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
        return (a, b);
    }

    // ---- 保留 ----

    [Fact]
    public async Task 保留にすると_相手に保留音が聞こえ_相手の音は届かなくなる()
    {
        var (a, b) = await CallAsync();

        await a.HoldAsync();

        Assert.Equal(ExtensionState.Holding, a.State);
        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        await b.WaitForToneAsync(Tones.HoldHz, Wait);
        await a.WaitForToneAsync(null, Wait);
        Assert.Equal(Tones.HoldHz, a.Audio!.SendingToneHz);
        Assert.Equal(0, b.Audio!.SendingToneHz);
    }

    [Fact]
    public async Task 保留を解くと_元どおり互いの音が届く()
    {
        var (a, b) = await CallAsync();
        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        await b.WaitForToneAsync(Tones.HoldHz, Wait);

        await a.ResumeAsync();

        Assert.Equal(ExtensionState.InCall, a.State);
        await b.WaitForStateAsync(ExtensionState.InCall, Wait);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
        Assert.Equal(a.ToneHz, a.Audio!.SendingToneHz);
        Assert.Equal(b.ToneHz, b.Audio!.SendingToneHz);
    }

    [Fact]
    public async Task かけた側も_受けた側も_保留にできる()
    {
        var (a, b) = await CallAsync();

        await b.HoldAsync();
        await a.WaitForStateAsync(ExtensionState.Held, Wait);
        await a.WaitForToneAsync(Tones.HoldHz, Wait);
        await b.ResumeAsync();
        await a.WaitForStateAsync(ExtensionState.InCall, Wait);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
    }

    [Fact]
    public async Task 保留と解除を何度繰り返しても_音が戻る()
    {
        var (a, b) = await CallAsync();
        for (var i = 0; i < 8; i++)
        {
            var (holder, other) = i % 2 == 0 ? (a, b) : (b, a);
            await holder.HoldAsync();
            await other.WaitForStateAsync(ExtensionState.Held, Wait);
            await other.WaitForToneAsync(Tones.HoldHz, Wait);
            await holder.ResumeAsync();
            await other.WaitForStateAsync(ExtensionState.InCall, Wait);
            await a.WaitToHearAsync(b, Wait);
            await b.WaitToHearAsync(a, Wait);
        }
        Assert.Equal(0, a.Audio!.PacketsLost);
        Assert.Equal(0, b.Audio!.PacketsLost);
    }

    [Fact]
    public async Task 二度保留にしても_二度解いても_何も起きない()
    {
        var (a, b) = await CallAsync();

        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        var sip = Engine.SipTrace.Count;
        await a.HoldAsync();
        await Task.Delay(200);
        Assert.Equal(ExtensionState.Holding, a.State);
        Assert.DoesNotContain(Engine.SipTrace.Skip(sip), t => t.Summary.StartsWith("INVITE"));

        await a.ResumeAsync();
        await b.WaitForStateAsync(ExtensionState.InCall, Wait);
        sip = Engine.SipTrace.Count;
        await a.ResumeAsync();
        await Task.Delay(200);
        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.DoesNotContain(Engine.SipTrace.Skip(sip), t => t.Summary.StartsWith("INVITE"));
    }

    [Fact]
    public async Task 保留にしていないのに解いても_何も起きない()
    {
        var (a, b) = await CallAsync();
        await a.ResumeAsync();
        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.Equal(ExtensionState.InCall, b.State);
    }

    [Fact]
    public async Task 保留にされている側は_相手の保留を解けない()
    {
        var (a, b) = await CallAsync();
        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);

        await b.ResumeAsync();
        await Task.Delay(300);

        Assert.Equal(ExtensionState.Holding, a.State);
        Assert.Equal(ExtensionState.Held, b.State);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task 保留中に切ると_両方が待ち受けに戻る(bool holderHangsUp)
    {
        var (a, b) = await CallAsync();
        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);

        await (holderHangsUp ? a : b).HangupAsync();

        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal(holderHangsUp ? "自分で切った" : "相手が切った", a.LastEndReason);
        Assert.Equal(holderHangsUp ? "相手が切った" : "自分で切った", b.LastEndReason);
    }

    [Fact]
    public async Task 保留中に切ったあとの次の通話は_保留ではない()
    {
        var (a, b) = await CallAsync();
        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);

        await ConnectAsync(b, a);

        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.Equal(ExtensionState.InCall, b.State);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
    }

    [Fact]
    public async Task 保留中の内線への着信は_話し中で断る()
    {
        var (a, b) = await CallAsync();
        var c = Engine.AddExtension("103");
        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);

        Assert.False(await c.Dial("101").WaitAsync(Wait));
        Assert.Contains("486", c.LastEndReason);
        Assert.False(await c.Dial("102").WaitAsync(Wait));
        Assert.Contains("486", c.LastEndReason);
        Assert.Equal(ExtensionState.Holding, a.State);
        Assert.Equal(ExtensionState.Held, b.State);
    }

    [Fact]
    public async Task つながっていなければ_保留にも解除にもできない()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.HoldAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.ResumeAsync());

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.HoldAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.HoldAsync());
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.ResumeAsync());

        await a.HangupAsync();
        Assert.False(await dial.WaitAsync(Wait));
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.HoldAsync());
    }

    [Fact]
    public async Task 片付けたあとは_保留にできない()
    {
        var (a, _) = await CallAsync();
        await a.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.HoldAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.ResumeAsync());
        await Assert.ThrowsAsync<ObjectDisposedException>(() => a.SendDtmfAsync("1"));
    }

    [Fact]
    public async Task 同時に何度も保留を頼んでも_保留の頼みは一度だけ出る()
    {
        var (a, b) = await CallAsync();
        var sip = Engine.SipTrace.Count;

        await Task.WhenAll(Enumerable.Range(0, 16).Select(_ => Task.Run(() => a.HoldAsync())));

        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        await Task.Delay(200);
        Assert.Equal(1, Engine.SipTrace.Skip(sip).Count(t => t.Extension == "101" && t.Sent && t.Summary.StartsWith("INVITE")));
        Assert.Equal(ExtensionState.Holding, a.State);
    }

    [Fact]
    public async Task 状態の変化は_保留と解除のたびに知らされる()
    {
        var (a, b) = await CallAsync();
        var seen = new List<string>();
        a.StateChanged += (_, from, to) => { lock (seen) { seen.Add($"a:{from}>{to}"); } };
        b.StateChanged += (_, from, to) => { lock (seen) { seen.Add($"b:{from}>{to}"); } };

        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        await a.ResumeAsync();
        await b.WaitForStateAsync(ExtensionState.InCall, Wait);
        await Task.Delay(100);

        lock (seen)
        {
            Assert.Equal(["a:InCall>Holding", "a:Holding>InCall"], seen.Where(s => s.StartsWith("a:")));
            Assert.Equal(["b:InCall>Held", "b:Held>InCall"], seen.Where(s => s.StartsWith("b:")));
        }
    }

    [Fact]
    public async Task 両方が保留にしたら_両方が解くまで_通話に戻らない()
    {
        var (a, b) = await CallAsync();

        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);
        await b.HoldAsync();
        Assert.Equal(ExtensionState.Holding, b.State);
        await Task.Delay(300);
        Assert.Equal(ExtensionState.Holding, a.State);

        await a.ResumeAsync();
        // a は解いたが、b がまだ保留にしている。
        await a.WaitForStateAsync(ExtensionState.Held, Wait);
        await Task.Delay(300);
        Assert.Equal(ExtensionState.Held, a.State);
        Assert.Equal(ExtensionState.Holding, b.State);
        await a.WaitForToneAsync(Tones.HoldHz, Wait);

        await b.ResumeAsync();
        await a.WaitForStateAsync(ExtensionState.InCall, Wait);
        await b.WaitForStateAsync(ExtensionState.InCall, Wait);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
    }

    [Fact]
    public async Task 両方が同時に保留にしても_固まらず_切って次の通話ができる()
    {
        var (a, b) = await CallAsync();
        for (var i = 0; i < 5; i++)
        {
            await Task.WhenAll(Task.Run(() => a.HoldAsync()), Task.Run(() => b.HoldAsync()));
            await Task.Delay(150);
            Assert.Equal(ExtensionState.Holding, a.State);
            Assert.Equal(ExtensionState.Holding, b.State);
            await Task.WhenAll(Task.Run(() => a.ResumeAsync()), Task.Run(() => b.ResumeAsync()));
            await Task.Delay(150);
        }

        await SettleAsync(a, b);
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);
    }

    // ---- DTMF ----

    [Fact]
    public async Task DTMF_は_送った順に届く()
    {
        var (a, b) = await CallAsync();

        await a.SendDtmfAsync("123#");

        Assert.Equal("123#", await b.WaitForDtmfAsync("123#", Wait));
        Assert.Equal("", a.ReceivedDtmf);
    }

    [Fact]
    public async Task DTMF_は_16_種類とも届く()
    {
        var (a, b) = await CallAsync();

        await a.SendDtmfAsync("0123456789*#ABCD");

        await b.WaitForDtmfAsync("0123456789*#ABCD", Wait);
        Assert.Equal("0123456789*#ABCD", b.ReceivedDtmf);
    }

    [Fact]
    public async Task 同じ字を続けて送っても_その数だけ届く()
    {
        var (a, b) = await CallAsync();

        await a.SendDtmfAsync("1111");
        await a.SendDtmfAsync("1");

        await b.WaitForDtmfAsync("11111", Wait);
        await Task.Delay(300);
        Assert.Equal("11111", b.ReceivedDtmf);
    }

    [Fact]
    public async Task 小文字の_abcd_も送れる()
    {
        var (a, b) = await CallAsync();
        await a.SendDtmfAsync("abcd");
        Assert.Equal("ABCD", await b.WaitForDtmfAsync("abcd", Wait));
    }

    [Fact]
    public async Task 両方から同時に送っても_それぞれに届く()
    {
        var (a, b) = await CallAsync();

        await Task.WhenAll(a.SendDtmfAsync("147*"), b.SendDtmfAsync("369#"));

        await b.WaitForDtmfAsync("147*", Wait);
        await a.WaitForDtmfAsync("369#", Wait);
        Assert.Equal("147*", b.ReceivedDtmf);
        Assert.Equal("369#", a.ReceivedDtmf);
    }

    [Fact]
    public async Task 同時に頼まれた_DTMF_は_混ざらずに順に送る()
    {
        var (a, b) = await CallAsync();

        await Task.WhenAll(a.SendDtmfAsync("111"), a.SendDtmfAsync("222"), a.SendDtmfAsync("333"));

        await Task.Delay(300);
        var got = b.ReceivedDtmf;
        Assert.Equal(9, got.Length);
        Assert.Contains("111", got);
        Assert.Contains("222", got);
        Assert.Contains("333", got);
    }

    [Fact]
    public async Task DTMF_のあとも_音は元どおり届く()
    {
        var (a, b) = await CallAsync();
        await a.SendDtmfAsync("5");
        await b.WaitForDtmfAsync("5", Wait);

        await b.WaitToHearAsync(a, Wait);
        await a.WaitToHearAsync(b, Wait);
        Assert.Equal(0, b.Audio!.PacketsLost);
    }

    [Fact]
    public async Task 受けた_DTMF_は_次の通話に持ち越さない()
    {
        var (a, b) = await CallAsync();
        await a.SendDtmfAsync("99");
        await b.WaitForDtmfAsync("99", Wait);
        await a.HangupAsync();
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal("99", b.ReceivedDtmf);

        await ConnectAsync(a, b);

        Assert.Equal("", b.ReceivedDtmf);
        await a.SendDtmfAsync("1");
        Assert.Equal("1", await b.WaitForDtmfAsync("1", Wait));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("1 2")]
    [InlineData("E")]
    [InlineData("e")]
    [InlineData("12x")]
    [InlineData("１")]
    [InlineData("1\n")]
    [InlineData("1\0")]
    [InlineData("+")]
    [InlineData(",")]
    public async Task DTMF_に使えない字は_送る前に断る(string digits)
    {
        var (a, b) = await CallAsync();
        Assert.False(Extension.IsValidDtmf(digits));
        await Assert.ThrowsAsync<ArgumentException>(() => a.SendDtmfAsync(digits));
        await Assert.ThrowsAsync<ArgumentException>(() => a.WaitForDtmfAsync(digits, TimeSpan.Zero));
        await Task.Delay(100);
        Assert.Equal("", b.ReceivedDtmf);
    }

    [Fact]
    public async Task DTMF_の長さは_64_字まで()
    {
        Assert.True(Extension.IsValidDtmf(new string('1', Extension.MaxDtmfLength)));
        Assert.False(Extension.IsValidDtmf(new string('1', Extension.MaxDtmfLength + 1)));
        Assert.False(Extension.IsValidDtmf(null));

        var (a, _) = await CallAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => a.SendDtmfAsync(new string('1', Extension.MaxDtmfLength + 1)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => a.SendDtmfAsync(null!));
        await Assert.ThrowsAsync<ArgumentNullException>(() => a.WaitForDtmfAsync(null!, Wait));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.WaitForDtmfAsync("1", TimeSpan.FromSeconds(-1)));
    }

    [Fact]
    public async Task つながっていなければ_DTMF_は送れない()
    {
        var a = Engine.AddExtension("101");
        var b = Engine.AddExtension("102");
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendDtmfAsync("1"));

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await Assert.ThrowsAsync<InvalidOperationException>(() => a.SendDtmfAsync("1"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => b.SendDtmfAsync("1"));
        await a.HangupAsync();
        Assert.False(await dial.WaitAsync(Wait));
    }

    [Fact]
    public async Task 送っている途中で通話が終わると_例外で知らせる()
    {
        var (a, b) = await CallAsync();

        var sending = a.SendDtmfAsync(new string('7', Extension.MaxDtmfLength));
        await b.WaitForDtmfAsync("7", Wait);
        await b.HangupAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => sending.WaitAsync(Wait));
        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        // そのあとも普通に通話できる。
        await ConnectAsync(a, b);
        await a.SendDtmfAsync("1");
        Assert.Equal("1", await b.WaitForDtmfAsync("1", Wait));
    }

    [Fact]
    public async Task 送るのを途中でやめられる()
    {
        var (a, b) = await CallAsync();
        using var cancel = new CancellationTokenSource();

        var sending = a.SendDtmfAsync(new string('3', Extension.MaxDtmfLength), cancel.Token);
        await b.WaitForDtmfAsync("3", Wait);
        cancel.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sending.WaitAsync(Wait));
        Assert.Equal(ExtensionState.InCall, a.State);
        // やめたあとも、送れる。
        await a.SendDtmfAsync("#");
        await b.WaitForDtmfAsync("#", Wait);
        await b.WaitToHearAsync(a, Wait);
    }

    [Fact]
    public async Task 届かない_DTMF_を待つと_時間切れになる()
    {
        var (a, b) = await CallAsync();
        await a.SendDtmfAsync("12");
        await b.WaitForDtmfAsync("12", Wait);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => b.WaitForDtmfAsync("21", TimeSpan.FromMilliseconds(200)));
        Assert.Contains("12", ex.Message);
    }

    [Fact]
    public async Task 保留にしていても_DTMF_は送れる()
    {
        var (a, b) = await CallAsync();
        await a.HoldAsync();
        await b.WaitForStateAsync(ExtensionState.Held, Wait);

        await a.SendDtmfAsync("42");

        await b.WaitForDtmfAsync("42", Wait);
        await b.WaitForToneAsync(Tones.HoldHz, Wait);
    }
}
