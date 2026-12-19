using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>
/// エンジンを 1 つ用意し、終わったら片付けるテストの土台。
/// 失敗したときに流れを追えるよう、起きたことと SIP のやり取りを出力に残す。
/// </summary>
public abstract class EngineTestBase : IAsyncLifetime
{
    protected static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

    protected ITestOutputHelper Output { get; }
    protected PhoneEngine Engine { get; } = new();

    private readonly DateTime _started = DateTime.Now;

    protected EngineTestBase(ITestOutputHelper output) => Output = output;

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        const int Max = 400;
        var events = Engine.Events;
        Output.WriteLine($"== 起きたこと（{events.Count} 件。終わりの {Max} 件まで）");
        foreach (var e in events.Skip(Math.Max(0, events.Count - Max)))
        {
            Output.WriteLine($"{e.Time:HH:mm:ss.fff} {e.Extension}  {e.Text}");
        }
        var trace = Engine.SipTrace;
        Output.WriteLine($"== SIP（{trace.Count} 件。終わりの {Max} 件まで）");
        foreach (var t in trace.Skip(Math.Max(0, trace.Count - Max)))
        {
            Output.WriteLine(t.ToString());
        }
        var log = SipSorceryLog.Since(_started);
        Output.WriteLine($"== SIPSorcery のログ（{log.Count} 件。終わりの {Max} 件まで。同時に動いたほかのテストの分も混ざる）");
        foreach (var l in log.Skip(Math.Max(0, log.Count - Max)))
        {
            Output.WriteLine(l);
        }
        await Engine.DisposeAsync();
    }

    /// <summary>a から b にかけて、b が出て、両方が通話中になるまで進める。</summary>
    protected static async Task ConnectAsync(Extension a, Extension b)
    {
        var dial = a.Dial(b.Number);
        await b.WaitForStateAsync(ExtensionState.RingingIn, Wait);
        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await a.WaitForStateAsync(ExtensionState.InCall, Wait);
        await b.WaitForStateAsync(ExtensionState.InCall, Wait);
    }

    /// <summary>
    /// どの内線も待ち受けに戻し、しばらく待ち受けのままでいることを確かめる
    /// （遅れて届いた着信が残っていれば、それも断る）。
    /// </summary>
    protected static async Task SettleAsync(params Extension[] extensions)
    {
        var deadline = DateTime.UtcNow + Wait;
        var quietSince = DateTime.UtcNow;
        while (true)
        {
            var busy = false;
            foreach (var e in extensions)
            {
                if (e.State != ExtensionState.Idle)
                {
                    busy = true;
                    await e.HangupAsync();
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
            Assert.True(DateTime.UtcNow < deadline,
                "内線が待ち受けに戻らない: " + string.Join(", ", extensions.Select(e => $"{e.Number}={e.State}")));
            await Task.Delay(20);
        }
    }
}
