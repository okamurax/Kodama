using System.Globalization;
using System.Text;

namespace Kodama.Core;

/// <summary>アドレス帳の 1 件。Number は押す番号のまま（外線の 0 も付ける）か、SIP の URI。</summary>
public sealed record AddressEntry(string Name, string Number, string Note = "")
{
    /// <summary>発信に使う文字列（番号なら、見やすさのための「-」「 」「(」「)」を取る。URI ならそのまま）。</summary>
    public string DialString => AddressBook.ToDialString(Number);
}

/// <summary>
/// アドレス帳（名前と番号の一覧）。CSV（UTF-8、見出しは「名前,番号,メモ」）に書いて残す。Excel でも開ける。
/// 番号から名前を引ける（着信の相手の名前を出すため）。外線の頭の 0 を付けて登録した番号（00600002222）は、
/// 0 を取った番号（0600002222。着信で届く番号）とも一致させる。
/// </summary>
public sealed class AddressBook
{
    /// <summary>名前の長さの上限。</summary>
    public const int MaxNameLength = 64;

    /// <summary>番号の長さの上限（SIP の URI も入るように長め）。</summary>
    public const int MaxNumberLength = 256;

    private static readonly StringComparer NameOrder = StringComparer.Create(new CultureInfo("ja-JP"), ignoreCase: true);
    private readonly List<AddressEntry> _entries = new();

    /// <summary>名前の順（日本語の並び）の一覧。</summary>
    public IReadOnlyList<AddressEntry> Entries => _entries;

    /// <summary>1 件足す。名前の順の位置に入る。名前か番号が空・長すぎ・使えない文字なら ArgumentException。</summary>
    public AddressEntry Add(string name, string number, string note = "")
    {
        var entry = Make(name, number, note);
        _entries.Add(entry);
        Sort();
        return entry;
    }

    /// <summary>1 件を書き換える。old が無ければ InvalidOperationException。</summary>
    public AddressEntry Update(AddressEntry old, string name, string number, string note = "")
    {
        var index = IndexOf(old);
        var entry = Make(name, number, note);
        _entries[index] = entry;
        Sort();
        return entry;
    }

    /// <summary>1 件消す。無ければ false。</summary>
    public bool Remove(AddressEntry entry)
    {
        var index = _entries.FindIndex(e => ReferenceEquals(e, entry));
        if (index < 0)
        {
            return false;
        }
        _entries.RemoveAt(index);
        return true;
    }

    /// <summary>
    /// 名前・番号・メモに text を含むもの（大文字小文字を区別しない。番号は「-」などを除いて比べる）。空なら全部。
    /// </summary>
    public IReadOnlyList<AddressEntry> Search(string? text)
    {
        var query = text?.Trim() ?? "";
        if (query.Length == 0)
        {
            return _entries;
        }
        var digits = ToDialString(query);
        return _entries.Where(e =>
                e.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || e.Note.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || e.Number.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                || (digits.Length > 0 && e.DialString.IndexOf(digits, StringComparison.OrdinalIgnoreCase) >= 0))
            .ToList();
    }

    /// <summary>
    /// 番号か SIP の URI（「sip:0600002222@192.0.2.10」や「"名前" &lt;sip:…&gt;」も可）から、登録した相手を探す。
    /// 番号どうしは、そのまま一致するか、登録した番号の頭の 0（外線発信の 0）を取ると一致すれば見つける。無ければ null。
    /// </summary>
    public AddressEntry? Lookup(string? party)
    {
        if (string.IsNullOrWhiteSpace(party))
        {
            return null;
        }
        var uri = Unwrap(party!);
        var user = UserPart(uri);
        foreach (var entry in _entries)
        {
            var dial = entry.DialString;
            if (string.Equals(dial, uri, StringComparison.OrdinalIgnoreCase) || string.Equals(Unwrap(dial), uri, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
            if (user.Length == 0 || IsUri(dial))
            {
                continue;
            }
            if (dial == user || (dial.Length > 1 && dial[0] == '0' && dial.Substring(1) == user))
            {
                return entry;
            }
        }
        return null;
    }

    /// <summary>
    /// 相手の URI から、番号の欄に入れる文字列を取り出す（「sip:0600002222@host」なら「0600002222」）。
    /// ユーザー部が無い URI（「sip:host」）は URI のまま。空なら空。
    /// </summary>
    public static string PartyNumber(string? party)
    {
        if (string.IsNullOrWhiteSpace(party))
        {
            return "";
        }
        var uri = Unwrap(party!);
        if (IsUri(uri) && uri.IndexOf('@') < 0)
        {
            return uri;
        }
        return UserPart(uri);
    }

    /// <summary>CSV から読む。ファイルが無ければ空のまま。壊れた行は飛ばし、その数を返す。</summary>
    public int Load(string path)
    {
        _entries.Clear();
        if (!File.Exists(path))
        {
            return 0;
        }
        return Read(File.ReadAllText(path, Encoding.UTF8));
    }

    /// <summary>CSV の文字列から読む（見出しの行は飛ばす）。壊れた行は飛ばし、その数を返す。</summary>
    public int Read(string csv)
    {
        _entries.Clear();
        var skipped = 0;
        var first = true;
        foreach (var fields in ParseCsv(csv))
        {
            if (first)
            {
                first = false;
                if (fields.Count > 0 && fields[0].Trim() == "名前")
                {
                    continue;
                }
            }
            if (fields.All(f => f.Trim().Length == 0))
            {
                continue;
            }
            try
            {
                _entries.Add(Make(fields[0], fields.Count > 1 ? fields[1] : "", fields.Count > 2 ? fields[2] : ""));
            }
            catch (ArgumentException)
            {
                skipped++;
            }
        }
        Sort();
        return skipped;
    }

    /// <summary>CSV に書く（いったん別のファイルに書いてから置き換える。途中で止まっても、前の中身が残る）。</summary>
    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temp = path + ".tmp";
        File.WriteAllText(temp, Write(), new UTF8Encoding(true));
        if (File.Exists(path))
        {
            File.Replace(temp, path, null);
        }
        else
        {
            File.Move(temp, path);
        }
    }

    /// <summary>CSV の文字列にする（見出し付き。改行は CRLF）。</summary>
    public string Write()
    {
        var text = new StringBuilder("名前,番号,メモ\r\n");
        foreach (var e in _entries)
        {
            text.Append(Quote(e.Name)).Append(',').Append(Quote(e.Number)).Append(',').Append(Quote(e.Note)).Append("\r\n");
        }
        return text.ToString();
    }

    /// <summary>発信に使う文字列。URI ならそのまま、番号なら「-」「 」「(」「)」と全角の同じ文字を取る。</summary>
    public static string ToDialString(string number)
    {
        var trimmed = number.Trim();
        if (IsUri(trimmed))
        {
            return trimmed;
        }
        var result = new StringBuilder(trimmed.Length);
        foreach (var c in trimmed)
        {
            if (c is '-' or ' ' or '(' or ')' or '－' or '　' or '（' or '）' or 'ー')
            {
                continue;
            }
            // 全角の数字と記号は半角にする。
            result.Append(c is >= '０' and <= '９' ? (char)(c - '０' + '0') : c switch { '＊' => '*', '＃' => '#', '＋' => '+', _ => c });
        }
        return result.ToString();
    }

    /// <summary>
    /// 発信先・転送先の欄に手で入れた文字を、送る形にする（2026-12-21）。電話番号に見えるもの（「-」「 」「(」「)」と全角の同じ文字を取ると、
    /// 数字と * # + だけが残るもの）は、それらを取る（「050-6868-0000」→「05068680000」。My050 は「-」付きの宛先を 401 で断る）。
    /// それ以外（URI、名前に「-」を含む Kodama の電話機など）は、前後の空白だけ取ってそのまま。
    /// </summary>
    public static string ToDestination(string text)
    {
        var trimmed = (text ?? "").Trim();
        if (IsUri(trimmed))
        {
            return trimmed;
        }
        var dial = ToDialString(trimmed);
        return dial.Length > 0 && dial.All(c => c is (>= '0' and <= '9') or '*' or '#' or '+') ? dial : trimmed;
    }

    private static AddressEntry Make(string name, string number, string note)
    {
        name = (name ?? "").Trim();
        number = (number ?? "").Trim();
        note = (note ?? "").Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("名前が空です。", nameof(name));
        }
        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"名前が長すぎます（{MaxNameLength} 字まで）。", nameof(name));
        }
        if (number.Length == 0)
        {
            throw new ArgumentException("番号が空です。", nameof(number));
        }
        if (number.Length > MaxNumberLength)
        {
            throw new ArgumentException($"番号が長すぎます（{MaxNumberLength} 字まで）。", nameof(number));
        }
        var dial = ToDialString(number);
        if (dial.Length == 0 || dial.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            throw new ArgumentException("番号に使えない文字があります（空白や改行は使えません）。", nameof(number));
        }
        if (name.Any(char.IsControl) || note.Any(c => char.IsControl(c) && c is not '\t'))
        {
            throw new ArgumentException("名前とメモに改行は使えません。", nameof(name));
        }
        return new AddressEntry(name, number, note);
    }

    private int IndexOf(AddressEntry entry)
    {
        var index = _entries.FindIndex(e => ReferenceEquals(e, entry));
        return index >= 0 ? index : throw new InvalidOperationException("その相手はアドレス帳にありません。");
    }

    private void Sort()
    {
        // 名前が同じなら番号の順（並びが毎回同じになるように）。
        var sorted = _entries.OrderBy(e => e.Name, NameOrder).ThenBy(e => e.Number, StringComparer.Ordinal).ToList();
        _entries.Clear();
        _entries.AddRange(sorted);
    }

    private static bool IsUri(string text) =>
        text.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) || text.StartsWith("sips:", StringComparison.OrdinalIgnoreCase)
        || text.StartsWith("tel:", StringComparison.OrdinalIgnoreCase);

    /// <summary>「"名前" &lt;sip:…&gt;;tag=…」から「sip:…」を取り出す。山かっこが無ければ、そのまま（前後の空白だけ取る）。</summary>
    private static string Unwrap(string party)
    {
        var text = party.Trim();
        var open = text.IndexOf('<');
        var close = text.IndexOf('>', open + 1);
        return open >= 0 && close > open ? text.Substring(open + 1, close - open - 1).Trim() : text;
    }

    /// <summary>URI のユーザー部（「sip:0600002222@host;user=phone」なら「0600002222」）。番号だけならそのまま。</summary>
    private static string UserPart(string uri)
    {
        var text = uri;
        var colon = text.IndexOf(':');
        if (IsUri(text))
        {
            text = text.Substring(colon + 1);
        }
        var at = text.IndexOf('@');
        if (at >= 0)
        {
            text = text.Substring(0, at);
        }
        var semicolon = text.IndexOf(';');
        if (semicolon >= 0)
        {
            text = text.Substring(0, semicolon);
        }
        return ToDialString(text);
    }

    private static string Quote(string field) =>
        field.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0 || field != field.Trim()
            ? "\"" + field.Replace("\"", "\"\"") + "\""
            : field;

    /// <summary>CSV を行ごとの欄に分ける（"…" で囲んだ欄の中の , と改行と "" に対応）。</summary>
    private static IEnumerable<List<string>> ParseCsv(string csv)
    {
        var fields = new List<string>();
        var field = new StringBuilder();
        var quoted = false;
        var any = false;
        for (var i = 0; i < csv.Length; i++)
        {
            var c = csv[i];
            if (quoted)
            {
                if (c == '"')
                {
                    if (i + 1 < csv.Length && csv[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        quoted = false;
                    }
                }
                else
                {
                    field.Append(c);
                }
                continue;
            }
            switch (c)
            {
                case '"':
                    quoted = true;
                    any = true;
                    break;
                case ',':
                    fields.Add(field.ToString());
                    field.Clear();
                    any = true;
                    break;
                case '\r':
                    break;
                case '\n':
                    fields.Add(field.ToString());
                    field.Clear();
                    yield return fields;
                    fields = new List<string>();
                    any = false;
                    break;
                default:
                    field.Append(c);
                    any = true;
                    break;
            }
        }
        if (any || field.Length > 0)
        {
            fields.Add(field.ToString());
            yield return fields;
        }
    }
}
