using System.Net;
using System.Net.Sockets;

namespace Kodama.Tests;

/// <summary>
/// .NET Framework 4.8 にない、新しい .NET の小さな機能の代わり（テスト用）。
/// </summary>
internal static class NetFxShims
{
    /// <summary>
    /// UdpClient.ReceiveAsync(CancellationToken) の代わり。止めたときは OperationCanceledException。
    /// 待っている受信そのものは残るが、ソケットを閉じれば終わる。
    /// </summary>
    public static Task<UdpReceiveResult> ReceiveAsync(this UdpClient udp, CancellationToken cancel) =>
        udp.ReceiveAsync().WaitAsync(cancel);

    /// <summary>Random.NextInt64(maxValue) の代わり（0 以上 maxValue 未満）。</summary>
    public static long NextInt64(this Random rng, long maxValue) => (long)(rng.NextDouble() * maxValue);

    /// <summary>IPEndPoint.Parse の代わり。「アドレス:ポート」か「[IPv6]:ポート」だけを読む（テストではいつもポートが付く）。</summary>
    public static IPEndPoint ParseEndPoint(string s)
    {
        var colon = s.LastIndexOf(':');
        return new IPEndPoint(IPAddress.Parse(s.Substring(0, colon).Trim('[', ']')), int.Parse(s.Substring(colon + 1)));
    }

    /// <summary>char.IsAsciiLetterOrDigit の代わり。</summary>
    public static bool IsAsciiLetterOrDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
}
