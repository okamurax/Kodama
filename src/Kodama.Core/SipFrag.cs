namespace Kodama.Core;

/// <summary>転送の進みの知らせ（NOTIFY の中身。「SIP/2.0 200 OK」のような 1 行）を読む。</summary>
public static class SipFrag
{
    /// <summary>
    /// 知らせの中の応答の番号（100〜699）を読む。読めなければ null。
    /// </summary>
    public static int? StatusOf(string? sipFrag)
    {
        if (string.IsNullOrEmpty(sipFrag))
        {
            return null;
        }
        foreach (var raw in sipFrag.Split('\n'))
        {
            var line = raw.Trim();
            if (!line.StartsWith("SIP/2.0 ", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            var rest = line.AsSpan(8).TrimStart();
            if (rest.Length < 3 || (rest.Length > 3 && rest[3] != ' '))
            {
                return null;
            }
            var code = 0;
            for (var i = 0; i < 3; i++)
            {
                if (rest[i] is < '0' or > '9')
                {
                    return null;
                }
                code = (code * 10) + (rest[i] - '0');
            }
            return code is >= 100 and <= 699 ? code : null;
        }
        return null;
    }
}
