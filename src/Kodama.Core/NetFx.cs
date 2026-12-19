using System.Globalization;
using System.Net;

namespace Kodama.Core;

/// <summary>
/// .NET Framework 4.8 にない、新しい .NET の小さな機能の代わり。
/// </summary>
internal static class NetFx
{
    /// <summary>char.IsAsciiLetterOrDigit の代わり（ASCII の英字か数字か）。</summary>
    internal static bool IsAsciiLetterOrDigit(char c) =>
        c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');

    /// <summary>
    /// IPEndPoint.TryParse の代わり。「アドレス」「アドレス:ポート」「[IPv6]」「[IPv6]:ポート」を読む。
    /// ポートを書かなければ 0。新しい .NET の IPEndPoint.TryParse と同じ決まりで読む。
    /// </summary>
    internal static bool TryParseIPEndPoint(string s, out IPEndPoint endPoint)
    {
        endPoint = null!;
        var addressLength = s.Length;
        var lastColon = s.LastIndexOf(':');
        if (lastColon > 0)
        {
            // [IPv6]:ポート か、コロンが 1 つだけの IPv4:ポート なら、最後のコロンの後ろがポート。
            if (s[lastColon - 1] == ']' || s.LastIndexOf(':', lastColon - 1) < 0)
            {
                addressLength = lastColon;
            }
        }
        if (!IPAddress.TryParse(s.Substring(0, addressLength), out var address))
        {
            return false;
        }
        uint port = 0;
        if (addressLength < s.Length
            && (!uint.TryParse(s.Substring(addressLength + 1), NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port > IPEndPoint.MaxPort))
        {
            return false;
        }
        endPoint = new IPEndPoint(address, (int)port);
        return true;
    }
}
