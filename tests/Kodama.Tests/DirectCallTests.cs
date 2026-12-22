using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>土台の確認: 電話機同士を直接つないで、発信・応答・切断。Asterisk は要らない。</summary>
public class DirectCallTests : EngineTestBase
{
    public DirectCallTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public async Task 発信して_相手が出て_かけた側が切る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.WaitForStateAsync(CallState.RingingOut, Wait);
        // 互いに、相手の URI が見える。
        Assert.Equal(a.Uri, b.RemoteParty);
        Assert.Equal(b.Uri, a.RemoteParty);

        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await a.WaitForStateAsync(CallState.InCall, Wait);
        await b.WaitForStateAsync(CallState.InCall, Wait);

        await a.HangupAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("自分で切った", a.LastEndReason);
        Assert.Equal("相手が切った", b.LastEndReason);
    }

    [Fact]
    public async Task 通話中に_受けた側が切る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await b.HangupAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Equal("相手が切った", a.LastEndReason);
        Assert.Equal("自分で切った", b.LastEndReason);
    }

    [Fact]
    public async Task 着信を断ると_発信はつながらない()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.HangupAsync();

        Assert.False(await dial.WaitAsync(Wait));
        await a.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Contains("486", a.LastEndReason);
        Assert.Equal("着信を断った", b.LastEndReason);
    }

    [Fact]
    public async Task 相手が出る前に_発信を取り消す()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.WaitForStateAsync(CallState.RingingOut, Wait);

        await a.HangupAsync();
        await a.WaitForStateAsync(CallState.Idle, Wait);
        await b.WaitForStateAsync(CallState.Idle, Wait);
        Assert.False(await dial.WaitAsync(Wait));
        Assert.Equal("発信を取り消した", a.LastEndReason);
        Assert.Equal("着信: 相手が出る前に切った", b.LastEndReason);
    }

    [Fact]
    public async Task 話し中の電話機にかけると_断られる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        Assert.False(await c.Dial("102").WaitAsync(Wait));
        await c.WaitForStateAsync(CallState.Idle, Wait);
        Assert.Contains("486", c.LastEndReason);

        // 元の通話は続いている。
        Assert.Equal(CallState.InCall, a.State);
        Assert.Equal(CallState.InCall, b.State);
    }

    [Fact]
    public async Task 鳴っている電話機にかけると_断られ_先の着信には出られる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);

        Assert.False(await c.Dial("102").WaitAsync(Wait));
        Assert.Contains("486", c.LastEndReason);
        Assert.Equal(CallState.RingingIn, b.State);

        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        Assert.Contains("101", b.RemoteParty);
    }

    [Fact]
    public async Task 切ったあと_続けてもう一度かけられる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");

        for (var i = 0; i < 2; i++)
        {
            var dial = a.Dial("102");
            await b.WaitForStateAsync(CallState.RingingIn, Wait);
            await b.AnswerAsync();
            Assert.True(await dial.WaitAsync(Wait));
            await a.HangupAsync();
            await b.WaitForStateAsync(CallState.Idle, Wait);
        }

        // 逆向きにもかけられる。
        var back = b.Dial("101");
        await a.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.AnswerAsync();
        Assert.True(await back.WaitAsync(Wait));
    }

    [Fact]
    public void 知らない発信先は_発信できない()
    {
        var a = Engine.AddPhone("101");

        Assert.Throws<InvalidOperationException>(() => { _ = a.Dial("999"); });
        Assert.Equal(CallState.Idle, a.State);
    }
}
