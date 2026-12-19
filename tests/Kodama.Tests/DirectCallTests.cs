using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>土台の確認: 内線同士を直接つないで、発信・応答・切断。Asterisk は要らない。</summary>
public class DirectCallTests : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    private readonly ITestOutputHelper _output;
    private readonly PhoneEngine _engine = new();

    public DirectCallTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    /// <summary>失敗したときに流れを追えるよう、起きたことと SIP のやり取りを出力に残す。</summary>
    public async Task DisposeAsync()
    {
        _output.WriteLine("== 起きたこと");
        foreach (var e in _engine.Events)
        {
            _output.WriteLine($"{e.Time:HH:mm:ss.fff} {e.Extension}  {e.Text}");
        }
        _output.WriteLine("== SIP");
        foreach (var t in _engine.SipTrace)
        {
            _output.WriteLine(t.ToString());
        }
        await _engine.DisposeAsync();
    }

    [Fact]
    public async Task 発信して_相手が出て_かけた側が切る()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await a.WaitForStateAsync(ExtensionState.RingingOut, Wait);
        Assert.Contains("101", b.RemoteParty);

        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await a.WaitForStateAsync(ExtensionState.InCall, Wait);
        await b.WaitForStateAsync(ExtensionState.InCall, Wait);

        await a.HangupAsync();
        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal("自分で切った", a.LastEndReason);
        Assert.Equal("相手が切った", b.LastEndReason);
    }

    [Fact]
    public async Task 通話中に_受けた側が切る()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await b.HangupAsync();
        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Equal("相手が切った", a.LastEndReason);
        Assert.Equal("自分で切った", b.LastEndReason);
    }

    [Fact]
    public async Task 着信を断ると_発信はつながらない()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.HangupAsync();

        Assert.False(await dial.WaitAsync(Wait));
        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Contains("486", a.LastEndReason);
        Assert.Equal("着信を断った", b.LastEndReason);
    }

    [Fact]
    public async Task 相手が出る前に_発信を取り消す()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await a.WaitForStateAsync(ExtensionState.RingingOut, Wait);

        await a.HangupAsync();
        await a.WaitForStateAsync(ExtensionState.Idle, Wait);
        await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.False(await dial.WaitAsync(Wait));
        Assert.Equal("発信を取り消した", a.LastEndReason);
        Assert.Equal("着信: 相手が出る前に切った", b.LastEndReason);
    }

    [Fact]
    public async Task 話し中の内線にかけると_断られる()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");
        var c = _engine.AddExtension("103");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        Assert.False(await c.Dial("102").WaitAsync(Wait));
        await c.WaitForStateAsync(ExtensionState.Idle, Wait);
        Assert.Contains("486", c.LastEndReason);

        // 元の通話は続いている。
        Assert.Equal(ExtensionState.InCall, a.State);
        Assert.Equal(ExtensionState.InCall, b.State);
    }

    [Fact]
    public async Task 鳴っている内線にかけると_断られ_先の着信には出られる()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");
        var c = _engine.AddExtension("103");

        var dial = a.Dial("102");
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);

        Assert.False(await c.Dial("102").WaitAsync(Wait));
        Assert.Contains("486", c.LastEndReason);
        Assert.Equal(ExtensionState.RingingIn, b.State);

        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        Assert.Contains("101", b.RemoteParty);
    }

    [Fact]
    public async Task 切ったあと_続けてもう一度かけられる()
    {
        var a = _engine.AddExtension("101");
        var b = _engine.AddExtension("102");

        for (var i = 0; i < 2; i++)
        {
            var dial = a.Dial("102");
            await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
            await b.AnswerAsync();
            Assert.True(await dial.WaitAsync(Wait));
            await a.HangupAsync();
            await b.WaitForStateAsync(ExtensionState.Idle, Wait);
        }

        // 逆向きにもかけられる。
        var back = b.Dial("101");
        await a.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await a.AnswerAsync();
        Assert.True(await back.WaitAsync(Wait));
    }

    [Fact]
    public void 知らない発信先は_発信できない()
    {
        var a = _engine.AddExtension("101");

        Assert.Throws<InvalidOperationException>(() => { _ = a.Dial("999"); });
        Assert.Equal(ExtensionState.Idle, a.State);
    }
}
