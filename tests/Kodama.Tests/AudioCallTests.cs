using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Kodama.Core;
using Kodama.Core.Audio;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>音声の確認: 通話で、互いの識別トーンが届くこと。</summary>
public class AudioCallTests : EngineTestBase
{
    public AudioCallTests(ITestOutputHelper output) : base(output) { }

    [Fact]
    public async Task 通話すると_互いの識別トーンが聞こえる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        Assert.NotEqual(a.ToneHz, b.ToneHz);
        Assert.Null(a.Audio);

        await ConnectAsync(a, b);
        var heardByA = await a.WaitToHearAsync(b, Wait);
        var heardByB = await b.WaitToHearAsync(a, Wait);

        Assert.Equal(b.ToneHz, heardByA!.HeardToneHz);
        Assert.Equal(a.ToneHz, heardByB!.HeardToneHz);
        Assert.Equal(a.ToneHz, heardByA.SendingToneHz);
        Assert.True(heardByA.Active);
        Assert.True(heardByA.PacketsReceived > 0);
        Assert.True(heardByA.FramesSent > 0);
        Assert.InRange(heardByA.HeardLevelDb, -20, -6);       // 送っているのは、およそ -12 dBFS
        Assert.InRange(heardByA.MsSinceLastPacket!.Value, 0, 300);
        Assert.Null(heardByA.RecordingPath);
    }

    [Fact]
    public async Task 一秒話すと_およそ_50_個届き_抜けは無い()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);

        var before = a.Audio!;
        var sentBefore = b.Audio!.FramesSent;
        await Task.Delay(1000);
        var after = a.Audio!;
        var sentAfter = b.Audio!.FramesSent;

        // 20 ミリ秒に 1 個なので、1 秒でおよそ 50 個。ほかのテストと同時に動いて PC が混むと
        // 送るのが間引かれるので、下は広く取る。上は、まとめて送りすぎていないことの確認。
        Assert.InRange(after.PacketsReceived - before.PacketsReceived, 10, 65);
        Assert.InRange(after.FramesSent - before.FramesSent, 10, 65);
        // b が送った数と、a に届いた数が合う（読み取りの時間差のぶんだけずれる）。
        Assert.InRange((after.PacketsReceived - before.PacketsReceived) - (sentAfter - sentBefore), -8, 8);
        Assert.Equal(0, after.PacketsLost);
        Assert.Equal(0, after.OutOfOrder);
        Assert.InRange(after.JitterMs, 0, 200);
        Assert.Equal(b.ToneHz, after.HeardToneHz);
    }

    [Fact]
    public async Task 切ると_音声は止まり_数字は残る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
        await b.WaitToHearAsync(a, Wait);

        await a.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);

        foreach (var ext in new[] { a, b })
        {
            var ended = ext.Audio!;
            Assert.False(ended.Active);
            Assert.Null(ended.HeardToneHz);
            Assert.True(ended.PacketsReceived > 0);

            await Task.Delay(200);
            var later = ext.Audio!;
            Assert.Equal(ended.PacketsReceived, later.PacketsReceived);
            Assert.Equal(ended.FramesSent, later.FramesSent);
        }
        await a.WaitForToneAsync(null, Wait);
    }

    [Fact]
    public async Task 相手を替えると_聞こえるトーンも替わる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var c = Engine.AddPhone("103");
        Assert.Equal(3, new[] { a.ToneHz, b.ToneHz, c.ToneHz }.Distinct().Count());

        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
        await a.HangupAsync();
        await SettleAsync(a, b);

        await ConnectAsync(a, c);
        await a.WaitToHearAsync(c, Wait);
        await c.WaitToHearAsync(a, Wait);
        // b のトーンは、もう聞こえない。
        await Assert.ThrowsAsync<TimeoutException>(() => a.WaitToHearAsync(b, TimeSpan.FromMilliseconds(300)));
    }

    [Fact]
    public async Task 二組が同時に話しても_音は混ざらない()
    {
        var exts = Enumerable.Range(0, 4).Select(i => Engine.AddPhone((101 + i).ToString())).ToArray();
        await ConnectAsync(exts[0], exts[1]);
        await ConnectAsync(exts[2], exts[3]);

        await exts[0].WaitToHearAsync(exts[1], Wait);
        await exts[1].WaitToHearAsync(exts[0], Wait);
        await exts[2].WaitToHearAsync(exts[3], Wait);
        await exts[3].WaitToHearAsync(exts[2], Wait);

        await Task.Delay(300);
        Assert.Equal(exts[1].ToneHz, exts[0].Audio!.HeardToneHz);
        Assert.Equal(exts[3].ToneHz, exts[2].Audio!.HeardToneHz);
    }

    [Fact]
    public async Task トーンの高さは_決められる_次の通話から効く()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        b.ToneHz = 3100;
        await ConnectAsync(a, b);
        Assert.Equal(3100, (await a.WaitForToneAsync(3100, Wait))!.HeardToneHz);

        // 通話の途中で変えても、今の通話は変わらない。
        b.ToneHz = 500;
        await Task.Delay(300);
        Assert.Equal(3100, a.Audio!.HeardToneHz);

        await a.HangupAsync();
        await SettleAsync(a, b);
        a.ToneHz = 2900;
        await ConnectAsync(a, b);
        await a.WaitForToneAsync(500, Wait);
        await b.WaitForToneAsync(2900, Wait);
    }

    [Fact]
    public async Task 同じトーンの電話機同士でも_通話はできる()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        b.ToneHz = a.ToneHz;
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
    }

    // ---- 境界 ----

    [Theory]
    [InlineData(0)]
    [InlineData(-500)]
    [InlineData(499)]
    [InlineData(501)]
    [InlineData(600)]
    [InlineData(3500)]
    [InlineData(4000)]
    [InlineData(int.MaxValue)]
    [InlineData(int.MinValue)]
    public async Task 表に無い高さは_決められない_待てない(int hz)
    {
        var a = Engine.AddPhone("101");
        var before = a.ToneHz;
        Assert.Throws<ArgumentOutOfRangeException>(() => a.ToneHz = hz);
        Assert.Equal(before, a.ToneHz);
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.WaitForToneAsync(hz, Wait));
    }

    [Fact]
    public void 表の高さは_どれも決められる()
    {
        var a = Engine.AddPhone("101");
        foreach (var hz in Tones.Table)
        {
            a.ToneHz = hz;
            Assert.Equal(hz, a.ToneHz);
        }
    }

    [Fact]
    public void 保留音の高さは_識別トーンにできない()
    {
        var a = Engine.AddPhone("101");
        Assert.Throws<ArgumentOutOfRangeException>(() => a.ToneHz = Tones.HoldHz);
        Assert.Equal(Tones.Table[0], a.ToneHz);
    }

    [Fact]
    public void トーンは足した順に割り当て_使い切ったら初めに戻る()
    {
        var tones = Enumerable.Range(0, Tones.Table.Count + 2)
            .Select(i => Engine.AddPhone((200 + i).ToString()).ToneHz).ToArray();
        Assert.Equal(Tones.Table, tones.Take(Tones.Table.Count));
        Assert.Equal(Tones.Table[0], tones[Tones.Table.Count]);
        Assert.Equal(Tones.Table[1], tones[Tones.Table.Count + 1]);
    }

    [Fact]
    public async Task 通話していなければ_トーンは聞こえない()
    {
        var a = Engine.AddPhone("101");
        Assert.Null(await a.WaitForToneAsync(null, TimeSpan.Zero));
        var ex = await Assert.ThrowsAsync<TimeoutException>(() => a.WaitForToneAsync(500, TimeSpan.FromMilliseconds(60)));
        Assert.Contains("500", ex.Message);
        await Assert.ThrowsAsync<TimeoutException>(() => a.WaitForToneAsync(500, TimeSpan.Zero));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => a.WaitForToneAsync(500, TimeSpan.FromMilliseconds(-1)));
        await Assert.ThrowsAsync<ArgumentNullException>(() => a.WaitToHearAsync(null!, Wait));
    }

    [Fact]
    public async Task 鳴っているだけでは_トーンは聞こえない()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);
        await Task.Delay(300);
        Assert.Null(a.Audio?.HeardToneHz);
        Assert.Null(b.Audio?.HeardToneHz);

        await b.AnswerAsync();
        Assert.True(await dial.WaitAsync(Wait));
        await a.WaitToHearAsync(b, Wait);
    }

    [Fact]
    public async Task トーンを待つのは_取り消せる()
    {
        var a = Engine.AddPhone("101");
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => a.WaitForToneAsync(500, Wait, cts.Token));
    }

    // ---- 録音 ----

    [Fact]
    public async Task 録音のフォルダを決めると_受けた音が_WAV_に残る()
    {
        var dir = Path.Combine(Path.GetTempPath(), "kodama-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Engine.RecordingDirectory = dir;
            Assert.True(Directory.Exists(dir));
            var a = Engine.AddPhone("101");
            var b = Engine.AddPhone("*9#");   // ファイルの名前に使えない字のある番号
            await ConnectAsync(a, b);
            await a.WaitToHearAsync(b, Wait);
            await b.WaitToHearAsync(a, Wait);
            await Task.Delay(500);
            var pathA = a.Audio!.RecordingPath!;
            var pathB = b.Audio!.RecordingPath!;
            await a.HangupAsync();
            await b.WaitForStateAsync(CallState.Idle, Wait);

            Assert.Equal(dir, Path.GetDirectoryName(pathA));
            Assert.EndsWith("-101-rx.wav", pathA);
            Assert.EndsWith("-_9_-rx.wav", pathB);
            Assert.NotEqual(pathA, pathB);

            // a の録音には、b のトーンが入っている。
            var samples = ReadWav(pathA, out var rate);
            Assert.Equal(8000, rate);
            Assert.InRange(samples.Length, 8000 / 4, 8000 * 10);
            Assert.Equal(b.ToneHz, Tones.Detect(samples.AsSpan(samples.Length / 2, Tones.FrameSamples)));
            Assert.Equal(a.ToneHz, Tones.Detect(ReadWav(pathB, out _).AsSpan(800, Tones.FrameSamples)));

            // 録音をやめると、次の通話では残さない。
            Engine.RecordingDirectory = null;
            await SettleAsync(a, b);
            await ConnectAsync(a, b);
            Assert.Null(a.Audio!.RecordingPath);
            Assert.Equal(2, Directory.GetFiles(dir).Length);
        }
        finally
        {
            await Engine.DisposeAsync();
            Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public async Task 応答するときに音声の準備で失敗したら_着信を断って待ち受けに戻る()
    {
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        var dial = a.Dial("102");
        await b.WaitForStateAsync(CallState.RingingIn, Wait);

        // 鳴っている間に、録音のフォルダが消えた（応答する側の音声だけが作れない）。
        var dir = Path.Combine(Path.GetTempPath(), "kodama-test-" + Guid.NewGuid().ToString("N"));
        Engine.RecordingDirectory = dir;
        Directory.Delete(dir);
        await b.AnswerAsync().WaitAsync(Wait);

        Assert.Equal(CallState.Idle, b.State);
        Assert.Equal(CallEndCause.Failed, b.Lines[0].LastEndCause);
        Assert.StartsWith("着信に出られなかった（", b.LastEndReason);
        Assert.False(await dial.WaitAsync(Wait));   // 相手も鳴り続けない
        Assert.Equal(CallState.Idle, a.State);
        Assert.Contains(Engine.SipTrace, t => t.Phone == "102" && t.Sent && t.Summary.StartsWith("SIP/2.0 500"));

        // 直れば、同じ電話機で次の着信に出られる。
        Engine.RecordingDirectory = null;
        await SettleAsync(a, b);
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void 録音のフォルダが空なら_断る(string dir)
    {
        Assert.Throws<ArgumentException>(() => Engine.RecordingDirectory = dir);
        Assert.Null(Engine.RecordingDirectory);
    }

    // ---- ファズ ----

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 3, MemberType = typeof(FuzzTests))]
    public async Task 音声のポートに壊れたパケットを浴びても_通話は続く(int seed)
    {
        var rng = new Random(seed);
        var a = Engine.AddPhone("101");
        var b = Engine.AddPhone("102");
        await ConnectAsync(a, b);
        await a.WaitToHearAsync(b, Wait);

        // a が受ける音声のポートは、a が送った INVITE の SDP に書いてある。
        var invite = Engine.SipTrace.First(t => t.Sent && t.Phone == "101" && t.Summary.StartsWith("INVITE"));
        var port = int.Parse(Regex.Match(invite.Message, @"m=audio (\d+) ").Groups[1].Value);
        Assert.InRange(port, 1024, 65535);

        using var socket = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var target = new IPEndPoint(IPAddress.Loopback, port);
        for (var i = 0; i < 500; i++)
        {
            var packet = FuzzRtp(rng);
            await socket.SendAsync(packet, packet.Length, target);
        }
        await Task.Delay(500);

        // よそから何が来ても、落ちずに、相手のトーンに戻る。
        Assert.Equal(CallState.InCall, a.State);
        Assert.Equal(CallState.InCall, b.State);
        await a.WaitToHearAsync(b, Wait);
        var status = a.Audio!;
        Assert.True(status.PacketsLost >= 0);
        Assert.True(status.JitterMs >= 0);
        Assert.False(double.IsNaN(status.HeardLevelDb));

        await a.HangupAsync();
        await b.WaitForStateAsync(CallState.Idle, Wait);
    }

    private static byte[] FuzzRtp(Random rng)
    {
        switch (rng.Next(6))
        {
            case 0: // まったくのでたらめ
            {
                var junk = new byte[rng.Next(0, 1500)];
                rng.NextBytes(junk);
                return junk;
            }
            case 1: // ヘッダーより短い
            {
                var tiny = new byte[rng.Next(0, 12)];
                rng.NextBytes(tiny);
                if (tiny.Length > 0)
                {
                    tiny[0] = 0x80;
                }
                return tiny;
            }
            default: // RTP の形をしていて、中がでたらめ
            {
                var payload = rng.Next(5) switch { 0 => 0, 1 => 1, 2 => 1400, _ => 160 };
                var p = new byte[12 + payload];
                rng.NextBytes(p);
                p[0] = (byte)(rng.Next(8) == 0 ? rng.Next(256) : 0x80);   // 版・拡張・CSRC の数
                int[] types = [0, 8, 9, 18, 101, 13, 96, 127];
                p[1] = (byte)(types[rng.Next(types.Length)] | (rng.Next(2) << 7));
                BinaryPrimitives.WriteUInt16BigEndian(p.AsSpan(2), (ushort)rng.Next(65536));
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(4), (uint)rng.NextInt64(uint.MaxValue));
                BinaryPrimitives.WriteUInt32BigEndian(p.AsSpan(8), (uint)rng.Next(1, 4));   // 送り手は 3 種類
                return p;
            }
        }
    }

    private static short[] ReadWav(string path, out int sampleRate)
    {
        var bytes = File.ReadAllBytes(path);
        Assert.Equal("RIFF"u8.ToArray(), bytes.Take(4).ToArray());
        Assert.Equal("WAVE"u8.ToArray(), bytes.Skip(8).Take(4).ToArray());
        Assert.Equal((uint)(bytes.Length - 8), BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(4)));
        sampleRate = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(24));
        var dataBytes = (int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(40));
        Assert.Equal(bytes.Length - 44, dataBytes);
        var samples = new short[dataBytes / 2];
        for (var i = 0; i < samples.Length; i++)
        {
            samples[i] = BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44 + i * 2));
        }
        return samples;
    }
}
