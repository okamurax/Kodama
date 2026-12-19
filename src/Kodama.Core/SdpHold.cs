namespace Kodama.Core;

/// <summary>SDP の音声の向き。</summary>
public enum SdpDirection
{
    /// <summary>送りも受けもする（向きの行が無いときも）。</summary>
    SendRecv,
    /// <summary>送るだけ（保留にしている側が出す）。</summary>
    SendOnly,
    /// <summary>受けるだけ。</summary>
    RecvOnly,
    /// <summary>送りも受けもしない（両方が保留にしているときなど）。</summary>
    Inactive,
}

/// <summary>SDP から、保留の判断に要るところだけを読む。</summary>
public static class SdpHold
{
    /// <summary>
    /// SDP の音声の向きを読む。音声（m=audio）の中の向きの行を先に見て、無ければ全体の向きの行、
    /// それも無ければ SendRecv。読めない SDP・空の SDP も SendRecv。
    /// </summary>
    public static SdpDirection DirectionOf(string? sdp)
    {
        if (string.IsNullOrEmpty(sdp))
        {
            return SdpDirection.SendRecv;
        }

        SdpDirection? session = null;
        SdpDirection? audio = null;
        var inAudio = false;
        var inMedia = false;
        foreach (var raw in sdp.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith("m=", StringComparison.Ordinal))
            {
                if (inAudio)
                {
                    // 最初の音声の分だけを見る。
                    break;
                }
                inMedia = true;
                inAudio = line.StartsWith("m=audio", StringComparison.Ordinal);
                continue;
            }
            SdpDirection? direction = line switch
            {
                "a=sendrecv" => SdpDirection.SendRecv,
                "a=sendonly" => SdpDirection.SendOnly,
                "a=recvonly" => SdpDirection.RecvOnly,
                "a=inactive" => SdpDirection.Inactive,
                _ => null,
            };
            if (direction == null)
            {
                continue;
            }
            if (inAudio)
            {
                audio ??= direction;
            }
            else if (!inMedia)
            {
                session ??= direction;
            }
        }
        return audio ?? session ?? SdpDirection.SendRecv;
    }

    /// <summary>この向きを出した側は、保留にしているか（送るだけ・送りも受けもしない）。</summary>
    public static bool IsHolding(SdpDirection direction) =>
        direction is SdpDirection.SendOnly or SdpDirection.Inactive;
}
