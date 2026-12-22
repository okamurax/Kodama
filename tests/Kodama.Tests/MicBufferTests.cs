using Kodama.Core.Audio;

namespace Kodama.Tests;

/// <summary>
/// マイクの音のため置き（MicBuffer。KodamaPhone のマイク）。
/// 通話が読みに来ない間（保留中・通話の前）にたまった音を、あとで相手へ送らないこと（2026-12-21 のレビューで見つかった、保留中の声が漏れる不具合）。
/// </summary>
public class MicBufferTests
{
    private long _now;

    private MicBuffer New() => new(() => _now);

    /// <summary>同じ値の音（16 ビット・リトルエンディアン）を、ミリ秒の長さぶん作る。</summary>
    private static byte[] Pcm(short value, int ms)
    {
        var samples = Tones.SampleRate * ms / 1000;
        var bytes = new byte[samples * 2];
        for (var i = 0; i < samples; i++)
        {
            bytes[2 * i] = (byte)value;
            bytes[2 * i + 1] = (byte)(value >> 8);
        }
        return bytes;
    }

    private static void Write(MicBuffer buffer, short value, int ms)
    {
        var pcm = Pcm(value, ms);
        buffer.Write(pcm, pcm.Length);
    }

    /// <summary>通話が 20 ミリ秒ごとに読むのをまねる。</summary>
    private short[]? Read(MicBuffer buffer)
    {
        var frame = new short[Tones.FrameSamples];
        return buffer.ReadFrame(frame) ? frame : null;
    }

    [Fact]
    public void 続けて読めば_たまった音をそのまま渡す()
    {
        var buffer = New();
        Assert.Null(Read(buffer));   // 通話が始まった（まだ音が無い）
        Write(buffer, 1000, 60);
        _now += 20;
        var frame = Read(buffer);
        Assert.NotNull(frame);
        Assert.All(frame!, s => Assert.Equal(1000, s));
    }

    [Fact]
    public void 読みに来ない間にたまった音は_捨てて_今の音から送る()
    {
        var buffer = New();
        Assert.Null(Read(buffer));
        Write(buffer, 1000, 40);
        _now += 20;
        Assert.NotNull(Read(buffer));

        // 保留した。通話は読みに来ない。その間に話した声（1300 Hz のつもりの 5000）がたまる。
        for (var i = 0; i < 10; i++)
        {
            Write(buffer, 5000, 20);
            _now += 20;
        }
        Assert.True(buffer.Count > 0);

        // 解除した。最初の読み出しで、保留中の音は捨てる。
        Assert.Null(Read(buffer));
        Assert.Equal(0, buffer.Count);

        // そのあとの音（7）だけが届く。
        Write(buffer, 7, 40);
        _now += 20;
        var frame = Read(buffer);
        Assert.NotNull(frame);
        Assert.All(frame!, s => Assert.Equal(7, s));
    }

    [Fact]
    public void 通話が始まる前にたまった音も_送らない()
    {
        var buffer = New();
        _now = 5000;
        Write(buffer, 5000, 200);
        Assert.Null(Read(buffer));
        Assert.Equal(0, buffer.Count);
    }

    [Fact]
    public void 少しの遅れでは_捨てない()
    {
        var buffer = New();
        Assert.Null(Read(buffer));
        Write(buffer, 1000, 100);
        _now += MicBuffer.StaleMs;   // タイマーの粗さで、ちょうどこれだけ空いた
        Assert.NotNull(Read(buffer));
    }

    [Fact]
    public void あふれたら_古い音を捨てる()
    {
        var buffer = New();
        Write(buffer, 1, 300);
        Assert.Equal(MicBuffer.Capacity, buffer.Count);
    }
}
