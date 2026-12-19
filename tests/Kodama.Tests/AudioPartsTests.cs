using System.Buffers.Binary;
using Kodama.Core.Audio;
using SIPSorcery.Media;
using SIPSorceryMedia.Abstractions;

namespace Kodama.Tests;

/// <summary>音声の部品（G.711・識別トーン・RTP の統計・WAV）の確認。境界とファズを含む。</summary>
public class AudioPartsTests
{
    public static IEnumerable<object[]> TableTones() => Tones.Detectable.Select(hz => new object[] { hz });

    private static short[] Sine(double hz, int count, double amplitude = Tones.Amplitude, double phase = 0) =>
        Enumerable.Range(0, count)
            .Select(i => (short)Math.Round(amplitude * Math.Sin(phase + 2 * Math.PI * hz * i / Tones.SampleRate)))
            .ToArray();

    // ==== G.711 ====

    [Fact]
    public void G711_全部の値で_SIPSorcery_の変換と一致する()
    {
        // 別の実装（SIPSorcery）と突き合わせる。16 ビットの全部の値。
        // ただし -32768 は除く: SIPSorcery の μ-law は、この値だけ 0x7F（ほぼ 0）にしてしまう
        // （符号を反転するときにあふれる）。正しくは、いちばん大きな負の値の 0x00。
        Assert.Equal(0x00, G711.EncodeMuLaw(short.MinValue));
        Assert.Equal(G711.EncodeALaw(-32767), G711.EncodeALaw(short.MinValue));
        var all = Enumerable.Range(short.MinValue + 1, 65535).Select(i => (short)i).ToArray();
        var encoder = new AudioEncoder();
        var pcmu = new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMU);
        var pcma = new AudioFormat(SDPWellKnownMediaFormatsEnum.PCMA);

        Assert.Equal(encoder.EncodeAudio(all, pcmu), all.Select(G711.EncodeMuLaw).ToArray());
        Assert.Equal(encoder.EncodeAudio(all, pcma), all.Select(G711.EncodeALaw).ToArray());

        // 0x7F は除く: SIPSorcery の μ-law は -1 に戻すが、正しくは 0（0xFF と同じ無音）。
        Assert.Equal(0, G711.DecodeMuLaw(0x7F));
        Assert.Equal(0, G711.DecodeMuLaw(0xFF));
        var bytes = Enumerable.Range(0, 256).Where(i => i != 0x7F).Select(i => (byte)i).ToArray();
        Assert.Equal(encoder.DecodeAudio(bytes, pcmu), bytes.Select(G711.DecodeMuLaw).ToArray());
        Assert.Equal(encoder.DecodeAudio(bytes, pcma), bytes.Select(G711.DecodeALaw).ToArray());
    }

    [Fact]
    public void G711_戻した値は_元に近い()
    {
        for (int i = short.MinValue; i <= short.MaxValue; i++)
        {
            var s = (short)i;
            // 誤差は、音の大きさに比べて小さい（大きい音で 1/16 ほど）。
            var tolerance = Math.Max(16, Math.Abs(i) / 14);
            Assert.InRange(G711.DecodeMuLaw(G711.EncodeMuLaw(s)), i - tolerance - 900 * (Math.Abs(i) > 32000 ? 1 : 0), i + tolerance + 900 * (Math.Abs(i) > 32000 ? 1 : 0));
            Assert.InRange(G711.DecodeALaw(G711.EncodeALaw(s)), i - tolerance, i + tolerance);
        }
    }

    [Fact]
    public void G711_符号と端の値()
    {
        Assert.Equal(0, G711.DecodeMuLaw(G711.EncodeMuLaw(0)));
        Assert.True(G711.DecodeMuLaw(G711.EncodeMuLaw(short.MaxValue)) > 30000);
        Assert.True(G711.DecodeMuLaw(G711.EncodeMuLaw(short.MinValue)) < -30000);
        Assert.True(G711.DecodeALaw(G711.EncodeALaw(short.MaxValue)) > 30000);
        Assert.True(G711.DecodeALaw(G711.EncodeALaw(short.MinValue)) < -30000);
        Assert.True(G711.DecodeALaw(G711.EncodeALaw(1)) > 0);
        Assert.True(G711.DecodeALaw(G711.EncodeALaw(-1)) < 0);
        // 大きくなれば、戻した値も小さくはならない。
        for (int i = short.MinValue; i < short.MaxValue; i++)
        {
            Assert.True(G711.DecodeMuLaw(G711.EncodeMuLaw((short)i)) <= G711.DecodeMuLaw(G711.EncodeMuLaw((short)(i + 1))));
            Assert.True(G711.DecodeALaw(G711.EncodeALaw((short)i)) <= G711.DecodeALaw(G711.EncodeALaw((short)(i + 1))));
        }
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(9)]
    [InlineData(18)]
    [InlineData(96)]
    [InlineData(101)]
    [InlineData(127)]
    [InlineData(-1)]
    [InlineData(int.MaxValue)]
    public void G711_でない種類のペイロードは_null(int payloadType)
    {
        Assert.Null(G711.Decode(payloadType, new byte[160]));
    }

    [Fact]
    public void G711_ペイロードの長さは_何でもよい()
    {
        Assert.Empty(G711.Decode(G711.PayloadTypeMuLaw, [])!);
        Assert.Single(G711.Decode(G711.PayloadTypeALaw, [0x55])!);
        Assert.Equal(65507, G711.Decode(G711.PayloadTypeMuLaw, new byte[65507])!.Length);
    }

    // ==== 識別トーン ====

    [Fact]
    public void トーンの表は_昇順で_200_Hz_ずつ離れ_電話の帯域に収まる()
    {
        Assert.Equal(Tones.Table.Distinct().OrderBy(x => x), Tones.Table);
        Assert.All(Tones.Table.Zip(Tones.Table.Skip(1)), p => Assert.Equal(200, p.Second - p.First));
        Assert.All(Tones.Table, hz => Assert.InRange(hz, 300, 3400));
        Assert.Equal(160, Tones.FrameSamples);
    }

    [Fact]
    public void 保留音は_識別トーンの表の外で_ほかの高さから_200_Hz_離れ_当てられる()
    {
        Assert.DoesNotContain(Tones.HoldHz, Tones.Table);
        Assert.False(Tones.IsValid(Tones.HoldHz));
        Assert.True(Tones.IsDetectable(Tones.HoldHz));
        Assert.Equal([.. Tones.Table, Tones.HoldHz], Tones.Detectable);
        Assert.All(Tones.Table, hz => Assert.True(Math.Abs(hz - Tones.HoldHz) >= 200));
        Assert.InRange(Tones.HoldHz, 300, 3400);
    }

    [Theory]
    [MemberData(nameof(TableTones))]
    public void 表のトーンは_当てられる_G711_を通しても(int hz)
    {
        var generator = new Tones.Generator(hz);
        for (var frame = 0; frame < 50; frame++)   // 続きの音（位相がいろいろ）
        {
            var samples = generator.Next();
            Assert.Equal(hz, Tones.Detect(samples, out var rms));
            Assert.InRange(rms, Tones.Amplitude / Math.Sqrt(2) * 0.95, Tones.Amplitude / Math.Sqrt(2) * 1.05);

            var viaMu = samples.Select(s => G711.DecodeMuLaw(G711.EncodeMuLaw(s))).ToArray();
            var viaA = samples.Select(s => G711.DecodeALaw(G711.EncodeALaw(s))).ToArray();
            Assert.Equal(hz, Tones.Detect(viaMu));
            Assert.Equal(hz, Tones.Detect(viaA));
        }
    }

    [Theory]
    [MemberData(nameof(TableTones))]
    public void トーンは_大きさが違っても当てられる_小さすぎれば無音(int hz)
    {
        Assert.Equal(hz, Tones.Detect(Sine(hz, 160, short.MaxValue)));         // 最大
        Assert.Equal(hz, Tones.Detect(Sine(hz, 160, 1000)));
        Assert.Equal(hz, Tones.Detect(Sine(hz, 160, 200)));                    // 実効値 141: 無音の境の少し上
        Assert.Null(Tones.Detect(Sine(hz, 160, 120)));                         // 実効値 85: 境の少し下
        Assert.Null(Tones.Detect(Sine(hz, 160, 1)));
    }

    [Theory]
    [MemberData(nameof(TableTones))]
    public void トーンは_少しずれた高さでも当てられ_隣の真ん中では当てない(int hz)
    {
        Assert.Equal(hz, Tones.Detect(Sine(hz + 10, 160)));
        Assert.Equal(hz, Tones.Detect(Sine(hz - 10, 160)));
        // 隣のトーンとのちょうど真ん中（100 Hz ずれ）は、どちらとも言わない。
        Assert.Null(Tones.Detect(Sine(hz + 100, 160)));
        Assert.Null(Tones.Detect(Sine(hz - 100, 160)));
    }

    [Fact]
    public void 無音_直流_雑音_混ざった音は_トーンではない()
    {
        Assert.Null(Tones.Detect([]));
        Assert.Null(Tones.Detect(new short[160]));
        Assert.Null(Tones.Detect(Enumerable.Repeat((short)5000, 160).ToArray()));       // 直流
        Assert.Null(Tones.Detect(Enumerable.Repeat(short.MinValue, 160).ToArray()));
        Assert.Null(Tones.Detect(Sine(100, 160)));                                      // 表より低い
        Assert.Null(Tones.Detect(Sine(3700, 160)));                                     // 表より高い

        var rng = new Random(1);
        for (var i = 0; i < 200; i++)
        {
            var noise = Enumerable.Range(0, 160).Select(_ => (short)rng.Next(-20000, 20000)).ToArray();
            Assert.Null(Tones.Detect(noise));
        }

        // 同じ大きさの 2 つのトーンが混ざったもの（どちらが相手か言えない）。
        var mixed = Sine(700, 160, 6000).Zip(Sine(1900, 160, 6000), (x, y) => (short)(x + y)).ToArray();
        Assert.Null(Tones.Detect(mixed));
    }

    [Fact]
    public void 混ざっていても_ずっと大きいほうは当てられる()
    {
        var mostly = Sine(700, 160, 9000).Zip(Sine(1900, 160, 1500), (x, y) => (short)(x + y)).ToArray();
        Assert.Equal(700, Tones.Detect(mostly));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(40)]
    [InlineData(80)]
    [InlineData(159)]
    [InlineData(161)]
    [InlineData(320)]
    [InlineData(8000)]
    public void かたまりの長さが違っても_落ちない_長ければ当たる(int count)
    {
        var heard = Tones.Detect(Sine(1100, count), out var rms);
        Assert.False(double.IsNaN(rms));
        if (count >= 80)
        {
            Assert.Equal(1100, heard);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(4000)]
    [InlineData(4001)]
    [InlineData(int.MaxValue)]
    public void 作れない高さのトーンは_断る(int hz)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new Tones.Generator(hz));
    }

    [Fact]
    public void トーンは_つなぎ目で途切れない_長さは自由()
    {
        var generator = new Tones.Generator(900);
        Assert.Empty(generator.Next(0));
        Assert.Throws<ArgumentOutOfRangeException>(() => generator.Next(-1));

        // 細かく分けて作っても、まとめて作ったのと同じ音になる。
        var whole = new Tones.Generator(900).Next(1000);
        var pieces = new List<short>();
        var g = new Tones.Generator(900);
        foreach (var n in new[] { 1, 7, 160, 0, 333, 499 })
        {
            pieces.AddRange(g.Next(n));
        }
        Assert.Equal(whole.Length, pieces.Count);
        for (var i = 0; i < whole.Length; i++)
        {
            Assert.InRange(pieces[i] - whole[i], -1, 1);
        }
        Assert.All(whole, s => Assert.InRange(s, -Tones.Amplitude, Tones.Amplitude));
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 5, MemberType = typeof(FuzzTests))]
    public void ファズ_でたらめな音を当てさせても_落ちず_答えは表の高さか_null(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < 3000; i++)
        {
            var samples = new short[rng.Next(0, 400)];
            switch (rng.Next(5))
            {
                case 0:
                    for (var k = 0; k < samples.Length; k++) { samples[k] = (short)rng.Next(short.MinValue, short.MaxValue + 1); }
                    break;
                case 1:
                    samples.AsSpan().Fill((short)rng.Next(short.MinValue, short.MaxValue + 1));
                    break;
                case 2:
                    samples = Sine(rng.Next(1, 4000), samples.Length, rng.Next(0, 32768), rng.NextDouble() * 6);
                    break;
                case 3:
                    for (var k = 0; k < samples.Length; k++) { samples[k] = k % 2 == 0 ? short.MaxValue : short.MinValue; }
                    break;
                default:
                    for (var k = 0; k < samples.Length; k++) { samples[k] = (short)(rng.Next(3) - 1); }
                    break;
            }

            var heard = Tones.Detect(samples, out var rms);
            Assert.True(heard == null || Tones.IsDetectable(heard.Value));
            Assert.InRange(rms, 0, 32768);
        }
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 3, MemberType = typeof(FuzzTests))]
    public void ファズ_どの高さの純音も_当てるなら_いちばん近い表の高さ(int seed)
    {
        var rng = new Random(seed);
        for (var i = 0; i < 3000; i++)
        {
            var hz = 300 + rng.NextDouble() * 3100;
            var heard = Tones.Detect(Sine(hz, 160, rng.Next(500, 32000), rng.NextDouble() * 6));
            if (heard != null)
            {
                Assert.True(Math.Abs(heard.Value - hz) <= 100, $"{hz:0.0} Hz を {heard} Hz と当てた");
            }
            // 表の高さから 12 Hz 以内なら、必ず当てる
            // （20 ミリ秒の音で見分けられる細かさは 50 Hz。25 Hz ずれると、もう当てない）。
            var nearest = Tones.Detectable.MinBy(t => Math.Abs(t - hz));
            if (Math.Abs(nearest - hz) <= 12)
            {
                Assert.Equal(nearest, heard);
            }
        }
    }

    // ==== RTP の統計 ====

    private static TimeSpan At(int n) => TimeSpan.FromMilliseconds(n * 20.0);

    [Fact]
    public void 統計_何も届いていなければ_全部_0()
    {
        var stats = new RtpStats();
        Assert.Equal(0, stats.Received);
        Assert.Equal(0, stats.Lost);
        Assert.Equal(0, stats.OutOfOrder);
        Assert.Equal(0, stats.Duplicates);
        Assert.Equal(0, stats.JitterMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(65000)]
    [InlineData(65535)]
    public void 統計_順番どおりなら_抜けは無い_番号が一回りしても(int start)
    {
        var stats = new RtpStats();
        for (var i = 0; i < 2000; i++)
        {
            stats.OnPacket(7, (ushort)(start + i), (uint)(i * 160), At(i));
        }
        Assert.Equal(2000, stats.Received);
        Assert.Equal(0, stats.Lost);
        Assert.Equal(0, stats.OutOfOrder);
        Assert.Equal(0, stats.Duplicates);
        Assert.Equal(0, stats.Restarts);
        Assert.InRange(stats.JitterMs, 0, 0.5);
    }

    [Fact]
    public void 統計_番号が何周しても_数えられる()
    {
        var stats = new RtpStats();
        const int Count = 65536 * 3 + 10;
        for (var i = 0; i < Count; i++)
        {
            stats.OnPacket(7, (ushort)i, (uint)(i * 160L), At(i));
        }
        Assert.Equal(Count, stats.Received);
        Assert.Equal(0, stats.Lost);
    }

    [Fact]
    public void 統計_抜けを数える_一回りの境でも()
    {
        var stats = new RtpStats();
        ushort[] sequence = [65533, 65534, /* 65535 抜け */ 0, 1, /* 2・3 抜け */ 4];
        for (var i = 0; i < sequence.Length; i++)
        {
            stats.OnPacket(7, sequence[i], (uint)(i * 160), At(i));
        }
        Assert.Equal(5, stats.Received);
        Assert.Equal(3, stats.Lost);
        Assert.Equal(0, stats.OutOfOrder);
    }

    [Fact]
    public void 統計_遅れて届けば_抜けは減り_順番の乱れに数える()
    {
        var stats = new RtpStats();
        stats.OnPacket(7, 10, 0, At(0));
        stats.OnPacket(7, 12, 320, At(1));
        Assert.Equal(1, stats.Lost);
        stats.OnPacket(7, 11, 160, At(2));
        Assert.Equal(0, stats.Lost);
        Assert.Equal(1, stats.OutOfOrder);
        Assert.Equal(3, stats.Received);
    }

    [Fact]
    public void 統計_重なって届いたものは_抜けを減らさない()
    {
        var stats = new RtpStats();
        stats.OnPacket(7, 10, 0, At(0));
        stats.OnPacket(7, 10, 0, At(0));       // いちばん新しいものの重なり
        stats.OnPacket(7, 13, 480, At(1));     // 11・12 抜け
        stats.OnPacket(7, 10, 0, At(2));       // 古いものの重なり
        stats.OnPacket(7, 13, 480, At(2));
        Assert.Equal(5, stats.Received);
        Assert.Equal(3, stats.Duplicates);
        Assert.Equal(2, stats.Lost);
        Assert.Equal(0, stats.OutOfOrder);
    }

    [Fact]
    public void 統計_送り手が替わったら_数え直す_抜けは持ち越さない()
    {
        var stats = new RtpStats();
        stats.OnPacket(1, 100, 0, At(0));
        stats.OnPacket(1, 101, 160, At(1));
        stats.OnPacket(2, 40000, 999999, At(2));   // 別の送り手（転送のあとなど）
        stats.OnPacket(2, 40001, 1000159, At(3));
        Assert.Equal(4, stats.Received);
        Assert.Equal(0, stats.Lost);
        Assert.Equal(1, stats.Restarts);

        stats.OnPacket(2, 50000, 0, At(4));        // 同じ送り手が、番号を大きく飛ばした
        Assert.Equal(2, stats.Restarts);
        Assert.Equal(0, stats.Lost);
        Assert.Equal(5, stats.Received);
    }

    [Fact]
    public void 統計_届く間隔がゆらげば_ジッタが増える()
    {
        var steady = new RtpStats();
        var shaky = new RtpStats();
        var rng = new Random(3);
        for (var i = 0; i < 500; i++)
        {
            steady.OnPacket(7, (ushort)i, (uint)(i * 160), At(i));
            shaky.OnPacket(7, (ushort)i, (uint)(i * 160), At(i) + TimeSpan.FromMilliseconds(rng.Next(0, 30)));
        }
        Assert.InRange(steady.JitterMs, 0, 0.5);
        Assert.InRange(shaky.JitterMs, 3, 30);
    }

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 5, MemberType = typeof(FuzzTests))]
    public void 統計_ファズ_でたらめな並びでも_数字はおかしくならない(int seed)
    {
        var rng = new Random(seed);
        var stats = new RtpStats();
        long count = 0;
        var seq = rng.Next(65536);
        for (var i = 0; i < 20000; i++)
        {
            switch (rng.Next(10))
            {
                case 0: seq = rng.Next(65536); break;          // 飛ぶ
                case 1: seq -= rng.Next(1, 50); break;         // 戻る
                case 2: break;                                 // 重なる
                case 3: seq += rng.Next(2, 20); break;         // 抜ける
                default: seq++; break;
            }
            var ssrc = rng.Next(50) == 0 ? (uint)rng.Next(1, 4) : 1u;
            var arrival = TimeSpan.FromMilliseconds(rng.Next(3) == 0 ? rng.Next(0, 1_000_000) : i * 20);
            stats.OnPacket(ssrc, (ushort)seq, (uint)rng.NextInt64(uint.MaxValue), arrival);
            count++;

            Assert.Equal(count, stats.Received);
            Assert.True(stats.Lost >= 0);
            Assert.InRange(stats.Duplicates + stats.OutOfOrder, 0, count);
            Assert.True(stats.JitterMs >= 0 && !double.IsNaN(stats.JitterMs) && !double.IsInfinity(stats.JitterMs));
        }
    }

    [Fact]
    public void 統計_四方から同時に呼んでも_数は合う()
    {
        var stats = new RtpStats();
        Parallel.For(0, 8, worker =>
        {
            for (var i = 0; i < 5000; i++)
            {
                stats.OnPacket(1, (ushort)(worker * 5000 + i), (uint)i, At(i));
            }
        });
        Assert.Equal(40000, stats.Received);
        Assert.True(stats.Lost >= 0);
    }

    // ==== WAV ====

    private static (uint Riff, uint Rate, uint Data, int Length) Header(MemoryStream stream)
    {
        var b = stream.ToArray();
        return (BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(4)),
            BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(24)),
            BinaryPrimitives.ReadUInt32LittleEndian(b.AsSpan(40)), b.Length);
    }

    [Fact]
    public void WAV_何も書かなくても_正しいヘッダーになる()
    {
        var stream = new MemoryStream();
        var wav = new WavWriter(stream);
        var bytes = stream.ToArray();
        Assert.Equal(44, bytes.Length);
        Assert.Equal("RIFF"u8.ToArray(), bytes.Take(4).ToArray());
        Assert.Equal("WAVEfmt "u8.ToArray(), bytes.Skip(8).Take(8).ToArray());
        Assert.Equal("data"u8.ToArray(), bytes.Skip(36).Take(4).ToArray());
        Assert.Equal((36u, 8000u, 0u, 44), Header(stream));
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(20)));   // PCM
        Assert.Equal(1, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(22)));   // モノラル
        Assert.Equal(16000u, BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(28)));
        Assert.Equal(16, BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(34)));
        Assert.Equal(0, wav.Samples);
        Assert.Null(wav.Path);
    }

    [Fact]
    public void WAV_書くたびに_長さが合っている()
    {
        var stream = new MemoryStream();
        var wav = new WavWriter(stream);
        var total = 0;
        foreach (var n in new[] { 1, 0, 160, 159, 1000 })
        {
            wav.Write(Enumerable.Range(0, n).Select(i => (short)(total + i)).ToArray());
            total += n;
            Assert.Equal(total, wav.Samples);
            Assert.Equal((uint)(36 + total * 2), Header(stream).Riff);
            Assert.Equal((uint)(total * 2), Header(stream).Data);
            Assert.Equal(44 + total * 2, Header(stream).Length);
        }

        var bytes = stream.ToArray();
        for (var i = 0; i < total; i++)
        {
            Assert.Equal((short)i, BinaryPrimitives.ReadInt16LittleEndian(bytes.AsSpan(44 + i * 2)));
        }
    }

    [Fact]
    public void WAV_端の値も_そのまま書く()
    {
        var stream = new MemoryStream();
        var wav = new WavWriter(stream);
        wav.Write([short.MinValue, -1, 0, 1, short.MaxValue]);
        var b = stream.ToArray().AsSpan(44);
        Assert.Equal(short.MinValue, BinaryPrimitives.ReadInt16LittleEndian(b));
        Assert.Equal(-1, BinaryPrimitives.ReadInt16LittleEndian(b[2..]));
        Assert.Equal(short.MaxValue, BinaryPrimitives.ReadInt16LittleEndian(b[8..]));
    }

    [Fact]
    public void WAV_閉じたあとに書いても_何も起きない_2_度閉じてもよい()
    {
        var path = Path.Combine(Path.GetTempPath(), "kodama-test-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            var wav = new WavWriter(path);
            Assert.Equal(path, wav.Path);
            wav.Write(new short[160]);
            wav.Dispose();
            wav.Dispose();
            wav.Write(new short[160]);
            Assert.Equal(160, wav.Samples);
            Assert.Equal(44 + 320, new FileInfo(path).Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void WAV_書いている途中でも_ほかから読める()
    {
        var path = Path.Combine(Path.GetTempPath(), "kodama-test-" + Guid.NewGuid().ToString("N") + ".wav");
        try
        {
            using var wav = new WavWriter(path);
            wav.Write(new short[160]);
            using var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Assert.Equal(44 + 320, reader.Length);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(int.MinValue)]
    public void WAV_おかしなサンプリング周波数は_断る(int rate)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new WavWriter(new MemoryStream(), rate));
    }

    [Fact]
    public void WAV_書けない_Stream_は_断る()
    {
        Assert.Throws<ArgumentNullException>(() => new WavWriter((Stream)null!));
        Assert.Throws<ArgumentException>(() => new WavWriter(new MemoryStream([1, 2, 3], writable: false)));
        Assert.ThrowsAny<Exception>(() => new WavWriter(Path.Combine(Path.GetTempPath(), "kodama-no-such-dir-" + Guid.NewGuid().ToString("N"), "x.wav")));
    }

    [Fact]
    public void WAV_四方から同時に書いても_壊れない()
    {
        var stream = new MemoryStream();
        var wav = new WavWriter(stream);
        Parallel.For(0, 8, _ =>
        {
            for (var i = 0; i < 200; i++)
            {
                wav.Write(new short[160]);
            }
        });
        Assert.Equal(8 * 200 * 160, wav.Samples);
        Assert.Equal((uint)(8 * 200 * 160 * 2), Header(stream).Data);
        Assert.Equal(44 + 8 * 200 * 160 * 2, Header(stream).Length);
    }
}
