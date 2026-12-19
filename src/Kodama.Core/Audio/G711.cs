namespace Kodama.Core.Audio;

/// <summary>G.711（μ-law と A-law）。1 バイトが 16 ビットの音 1 サンプル。</summary>
public static class G711
{
    /// <summary>RTP のペイロードの種類: μ-law（PCMU）。</summary>
    public const int PayloadTypeMuLaw = 0;

    /// <summary>RTP のペイロードの種類: A-law（PCMA）。</summary>
    public const int PayloadTypeALaw = 8;

    private const int MuLawBias = 0x84;
    private const int MuLawClip = 32635;

    private static readonly short[] MuLawToLinear = BuildMuLawTable();
    private static readonly short[] ALawToLinear = BuildALawTable();

    public static short DecodeMuLaw(byte value) => MuLawToLinear[value];

    public static short DecodeALaw(byte value) => ALawToLinear[value];

    public static byte EncodeMuLaw(short sample)
    {
        var sign = sample < 0 ? 0x80 : 0x00;
        var magnitude = sample < 0 ? -(int)sample : sample;
        if (magnitude > MuLawClip)
        {
            magnitude = MuLawClip;
        }
        magnitude += MuLawBias;

        var exponent = 7;
        for (var mask = 0x4000; (magnitude & mask) == 0 && exponent > 0; mask >>= 1)
        {
            exponent--;
        }
        var mantissa = (magnitude >> (exponent + 3)) & 0x0F;
        return (byte)~(sign | (exponent << 4) | mantissa);
    }

    public static byte EncodeALaw(short sample)
    {
        var sign = sample >= 0 ? 0x80 : 0x00;
        // 負の値は、絶対値で区切る（SIPSorcery など、広く使われている実装と同じ区切り方）。
        var magnitude = Math.Min(sample >= 0 ? sample : -(int)sample, short.MaxValue);

        int compressed;
        if (magnitude < 256)
        {
            compressed = magnitude >> 4;
        }
        else
        {
            var exponent = 7;
            for (var mask = 0x4000; (magnitude & mask) == 0 && exponent > 1; mask >>= 1)
            {
                exponent--;
            }
            compressed = (exponent << 4) | ((magnitude >> (exponent + 3)) & 0x0F);
        }
        return (byte)((sign | compressed) ^ 0x55);
    }

    /// <summary>
    /// ペイロードを 16 ビットの音にする。知らない種類（G.711 でない）なら null。
    /// </summary>
    public static short[]? Decode(int payloadType, ReadOnlySpan<byte> payload)
    {
        short[] table;
        switch (payloadType)
        {
            case PayloadTypeMuLaw: table = MuLawToLinear; break;
            case PayloadTypeALaw: table = ALawToLinear; break;
            default: return null;
        }

        var samples = new short[payload.Length];
        for (var i = 0; i < payload.Length; i++)
        {
            samples[i] = table[payload[i]];
        }
        return samples;
    }

    private static short[] BuildMuLawTable()
    {
        var table = new short[256];
        for (var i = 0; i < 256; i++)
        {
            var u = ~i & 0xFF;
            var exponent = (u >> 4) & 0x07;
            var mantissa = u & 0x0F;
            var magnitude = (((mantissa << 3) + MuLawBias) << exponent) - MuLawBias;
            table[i] = (short)((u & 0x80) != 0 ? -magnitude : magnitude);
        }
        return table;
    }

    private static short[] BuildALawTable()
    {
        var table = new short[256];
        for (var i = 0; i < 256; i++)
        {
            var a = i ^ 0x55;
            var exponent = (a >> 4) & 0x07;
            var mantissa = a & 0x0F;
            var magnitude = exponent == 0
                ? (mantissa << 4) + 8
                : ((mantissa << 4) + 0x108) << (exponent - 1);
            table[i] = (short)((a & 0x80) != 0 ? magnitude : -magnitude);
        }
        return table;
    }
}
