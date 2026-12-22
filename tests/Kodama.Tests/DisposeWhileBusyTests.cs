using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>
/// 呼び出している途中で、発信した電話機を外す・エンジンを閉じたとき、相手の着信も止まること
/// （2026-12-21 のレビュー。前は取り消し（CANCEL）を送らずに通信を閉じたので、相手は鳴り続けた）。
/// </summary>
public class DisposeWhileBusyTests(ITestOutputHelper output) : EngineTestBase(output)
{
    [Fact]
    public async Task 呼び出し中に発信した電話機を外すと_相手の着信も止まる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.WaitForStateAsync(CallState.RingingOut, Wait);

        Assert.True(await Engine.RemovePhoneAsync("101"));

        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.False(await dial.WaitAsync(Wait));
        Assert.Contains(Engine.SipTrace, t => t.Sent && t.Summary.StartsWith("CANCEL"));
    }

    [Fact]
    public async Task 発信した側のエンジンを閉じても_相手の着信は止まる()
    {
        var caller = new PhoneEngine();
        var a = caller.AddPhone("101");
        var b = Engine.AddPhone("102");
        _ = a.Dial(b.Uri);
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.WaitForStateAsync(CallState.RingingOut, Wait);

        await caller.DisposeAsync().AsTask().WaitAsync(Wait);

        await b.WaitForStateAsync(CallState.Idle, Wait);
    }

    /// <summary>
    /// 切ってすぐ外しても、相手の着信は止まる（2026-12-21 の再レビュー。切ると状態はすぐ待ち受けに戻るが、
    /// 取り消し（CANCEL）はまだ出ていないことがある。前は状態だけを見て待たずに通信を閉じたので、相手は鳴り続けた）。
    /// </summary>
    [Fact]
    public async Task 切ってすぐ発信した電話機を外しても_相手の着信は止まる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);

        await a.HangupAsync();
        Assert.True(await Engine.RemovePhoneAsync("101"));

        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.False(await dial.WaitAsync(Wait));
    }

    [Fact]
    public async Task 発信を切ってすぐエンジンを閉じても_相手の着信は止まる()
    {
        var caller = new PhoneEngine();
        var a = caller.AddPhone("101");
        var b = Engine.AddPhone("102");
        _ = a.Dial(b.Uri);
        await b.WaitForStateAsync(CallState.RingingIn, Wait);

        await a.HangupAsync();
        await caller.DisposeAsync().AsTask().WaitAsync(Wait);

        await b.WaitForStateAsync(CallState.Idle, Wait);
    }

    [Fact]
    public async Task 外したあと_同じ相手にかけ直せる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        _ = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        Assert.True(await Engine.RemovePhoneAsync("101"));
        await b.WaitForStateAsync(CallState.Idle, Wait);

        // 前は、残った着信のせいで 486 Busy Here になった。
        var c = Engine.AddPhone("103");
        var dial = c.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await SettleAsync(b, c);
    }
}
