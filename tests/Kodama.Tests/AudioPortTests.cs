using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>
/// 音の出入り口（Line.AudioPort。画面の電話では、マイクとスピーカー）のテスト。
/// 出入り口の代わりに、決まった高さのトーンを出し、受けた音をためておく偽物を使う。
/// </summary>
public class AudioPortTests : EngineTestBase
{
    public AudioPortTests(ITestOutputHelper output) : base(output) { }

    /// <summary>マイクの代わりにトーンを出し（hz が null なら何も出さない）、スピーカーの代わりに受けた音をためる。</summary>
    private sealed class FakePort : IAudioPort
    {
        private readonly Tones.Generator? _tone;
        private readonly List<short> _played = new();
        private int _reads;

        public FakePort(int? hz) => _tone = hz is { } h ? new Tones.Generator(h) : null;

        /// <summary>true なら、どちらのメソッドも例外を出す。</summary>
        public volatile bool Fail;

        public int Reads => Volatile.Read(ref _reads);

        public int PlayedCount
        {
            get { lock (_played) { return _played.Count; } }
        }

        public bool ReadFrame(short[] frame)
        {
            if (Fail)
            {
                throw new InvalidOperationException("出入り口がつまずいた（テスト）");
            }
            Interlocked.Increment(ref _reads);
            if (_tone is null)
            {
                return false;
            }
            lock (_tone)
            {
                Array.Copy(_tone.Next(frame.Length), frame, frame.Length);
            }
            return true;
        }

        public void Play(short[] samples)
        {
            if (Fail)
            {
                throw new InvalidOperationException("出入り口がつまずいた（テスト）");
            }
            lock (_played) { _played.AddRange(samples); }
        }

        /// <summary>最後に受けた 20 ミリ秒ぶんが、どのトーンか。</summary>
        public int? LastHeard()
        {
            lock (_played)
            {
                if (_played.Count < Tones.FrameSamples)
                {
                    return null;
                }
                return Tones.Detect(_played.Skip(_played.Count - Tones.FrameSamples).ToArray());
            }
        }

        public void Clear()
        {
            lock (_played) { _played.Clear(); }
        }
    }

    /// <summary>a と b のどちらの識別トーンでもない高さ。</summary>
    private static int OtherTone(params Phone[] phones) =>
        Tones.Table.First(hz => phones.All(e => e.ToneHz != hz));

    private static async Task UntilAsync(Func<bool> condition, string what)
    {
        var deadline = DateTime.UtcNow + Wait;
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "時間切れ: " + what);
            await Task.Delay(20);
        }
    }

    [Fact]
    public async Task 出入り口を付けると_その音が相手に届き_相手の音が出入り口に来る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var hz = OtherTone(a, b);
        var port = new FakePort(hz);
        a.Lines[0].AudioPort = port;
        Assert.Same(port, a.Lines[0].AudioPort);

        await ConnectAsync(a, b);

        // b には、a の識別トーンでなく、出入り口の音が聞こえる。
        Assert.Equal(hz, (await b.WaitForToneAsync(hz, Wait))!.HeardToneHz);
        Assert.Equal(0, a.Audio!.SendingToneHz);
        // a の出入り口には、b の識別トーンが来る。
        await UntilAsync(() => port.LastHeard() == b.ToneHz, "a の出入り口に b の音が来る");
        // b は出入り口を付けていないので、これまでどおり識別トーンを送る。
        Assert.Equal(b.ToneHz, b.Audio!.SendingToneHz);
        Assert.Equal(b.ToneHz, (await a.WaitToHearAsync(b, Wait))!.HeardToneHz);
    }

    [Fact]
    public async Task 出入り口に音が無ければ_無音を送り_通話は続く()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var port = new FakePort(null);
        a.Lines[0].AudioPort = port;
        await ConnectAsync(a, b);

        await UntilAsync(() => port.Reads > 10, "出入り口を読む");
        var before = b.Audio!.PacketsReceived;
        await Task.Delay(300);
        // 無音でも RTP は送り続ける（NAT の穴を閉じさせないため）。何のトーンも聞こえない。
        Assert.True(b.Audio!.PacketsReceived > before);
        Assert.Null((await b.WaitForToneAsync(null, Wait))?.HeardToneHz);
        Assert.Equal(CallState.InCall, a.State);
    }

    [Fact]
    public async Task 自分が保留にしている間は_相手の音を出入り口に出さず_保留音を送る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var port = new FakePort(OtherTone(a, b));
        a.Lines[0].AudioPort = port;
        await ConnectAsync(a, b);
        await UntilAsync(() => port.LastHeard() == b.ToneHz, "a の出入り口に b の音が来る");

        await a.HoldAsync();
        await b.WaitForStateAsync(CallState.Held, Wait);
        await b.WaitForToneAsync(Tones.HoldHz, Wait);
        await Task.Delay(200);        // 保留の前に出たぶんを流しきる
        port.Clear();
        await Task.Delay(500);
        Assert.Equal(0, port.PlayedCount);

        await a.ResumeAsync();
        await UntilAsync(() => port.LastHeard() == b.ToneHz, "保留を解くと、また b の音が来る");
    }

    [Fact]
    public async Task 相手に保留にされている間も_相手の保留音は出入り口に出る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var port = new FakePort(OtherTone(a, b));
        a.Lines[0].AudioPort = port;
        await ConnectAsync(a, b);

        await b.HoldAsync();
        await a.WaitForStateAsync(CallState.Held, Wait);
        await UntilAsync(() => port.LastHeard() == Tones.HoldHz, "a の出入り口に b の保留音が来る");
    }

    [Fact]
    public async Task 通話の途中で付け替えられる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        await ConnectAsync(a, b);
        await b.WaitToHearAsync(a, Wait);

        var hz = OtherTone(a, b);
        var port = new FakePort(hz);
        a.Lines[0].AudioPort = port;
        await b.WaitForToneAsync(hz, Wait);
        await UntilAsync(() => port.LastHeard() == b.ToneHz, "付けた出入り口に b の音が来る");

        a.Lines[0].AudioPort = null;
        await b.WaitToHearAsync(a, Wait);
        Assert.Equal(a.ToneHz, a.Audio!.SendingToneHz);
    }

    [Fact]
    public async Task 付けた出入り口は_次の通話にも引き継ぐ()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var hz = OtherTone(a, b);
        a.Lines[0].AudioPort = new FakePort(hz);

        await ConnectAsync(a, b);
        await b.WaitForToneAsync(hz, Wait);
        await SettleAsync(a, b);

        // 次は b からかけて、a が出る。
        var dial = b.Dial(a.Number);
        await a.WaitForStateAsync(CallState.RingingIn, Wait);
        await a.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await b.WaitForToneAsync(hz, Wait);
    }

    [Fact]
    public async Task 出入り口が例外を出しても_通話は続き_無音を送る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var hz = OtherTone(a, b);
        var port = new FakePort(hz) { Fail = true };
        a.Lines[0].AudioPort = port;
        await ConnectAsync(a, b);

        await Task.Delay(500);
        Assert.Equal(CallState.InCall, a.State);
        Assert.Equal(CallState.InCall, b.State);
        Assert.Null((await b.WaitForToneAsync(null, Wait))?.HeardToneHz);
        Assert.True(a.Audio!.PacketsReceived > 0);

        // つまずきが直れば、音が届く。
        port.Fail = false;
        await b.WaitForToneAsync(hz, Wait);
        await a.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
    }

    [Fact]
    public async Task 通話ごとに別の出入り口を付けられる()
    {
        var a = Engine.AddPhone("101", lines: 2);
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        var hz1 = OtherTone(a, b, c);
        var hz2 = Tones.Table.First(hz => hz != hz1 && hz != a.ToneHz && hz != b.ToneHz && hz != c.ToneHz);
        a.Lines[0].AudioPort = new FakePort(hz1);
        a.Lines[1].AudioPort = new FakePort(hz2);

        await ConnectAsync(a, b);                    // 通話 1 で b と
        var dial = a.Lines[1].Dial(c.Number);        // 通話 2 で c と
        await c.WaitForStateAsync(CallState.RingingIn, Wait);
        await c.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));

        await b.WaitForToneAsync(hz1, Wait);
        await c.WaitForToneAsync(hz2, Wait);
    }
}
