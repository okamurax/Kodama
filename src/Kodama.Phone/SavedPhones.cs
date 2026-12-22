using System.IO;
using System.Text;

namespace Kodama.Phone;

/// <summary>次に起動したときに足し直す電話機 1 台（番号・通話の数・SIP サーバーのアカウント・BLF キー）。</summary>
public sealed class SavedPhone
{
    public string Number { get; set; } = "";
    public int Lines { get; set; } = 1;

    /// <summary>SIP サーバーに登録しない電話機なら空。</summary>
    public string Server { get; set; } = "";
    public string User { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>BLF キーで見張る番号（足した順）。</summary>
    public List<string> Blf { get; } = new();
}

/// <summary>
/// 電話機の一覧。%APPDATA%\Kodama\Phones.txt に、メモ帳で読み書きできる形で残す（パスワードもそのまま。
/// 2026-12-21 持ち主の判断: 試験と設定に使う道具なので、隠さず、起動し直しても残しておく）。
/// <code>
/// [201]
/// lines=2
/// server=192.168.101.10
/// user=201
/// password=...
/// blf=701,702,703
/// </code>
/// </summary>
public static class SavedPhones
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kodama", "Phones.txt");

    /// <summary>ファイルから読む（無ければ空）。読めない行は飛ばし、その数を skipped に入れる。</summary>
    public static List<SavedPhone> Load(out int skipped)
    {
        var phones = new List<SavedPhone>();
        skipped = 0;
        if (!File.Exists(FilePath)) return phones;

        SavedPhone? current = null;
        foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                current = new SavedPhone { Number = line.Substring(1, line.Length - 2).Trim() };
                phones.Add(current);
                continue;
            }

            var equals = line.IndexOf('=');
            if (current is null || equals <= 0)
            {
                skipped++;
                continue;
            }
            var value = SshConnections.Unescape(line.Substring(equals + 1));
            switch (line.Substring(0, equals).Trim().ToLowerInvariant())
            {
                case "lines":
                    if (int.TryParse(value.Trim(), out var lines) && lines >= 1) current.Lines = lines;
                    else skipped++;
                    break;
                case "server": current.Server = value.Trim(); break;
                case "user": current.User = value.Trim(); break;
                case "password": current.Password = value; break;
                case "blf":
                    current.Blf.AddRange(value.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0));
                    break;
                default: skipped++; break;
            }
        }
        return phones;
    }

    /// <summary>書く。途中で止まっても前のファイルを壊さないよう、別の名前に書いてから入れ替える。</summary>
    public static void Save(IEnumerable<SavedPhone> phones)
    {
        var text = new StringBuilder();
        text.AppendLine("# KodamaPhone の電話機（次に起動したときに足し直す）。画面で足す・外すと書き直される。");
        text.AppendLine("# 値の中の改行は \\n、\\ は \\\\ と書く。");
        foreach (var p in phones)
        {
            text.AppendLine();
            text.Append('[').Append(p.Number).AppendLine("]");
            text.Append("lines=").AppendLine(p.Lines.ToString());
            text.Append("server=").AppendLine(SshConnections.Escape(p.Server));
            text.Append("user=").AppendLine(SshConnections.Escape(p.User));
            text.Append("password=").AppendLine(SshConnections.Escape(p.Password));
            text.Append("blf=").AppendLine(string.Join(",", p.Blf));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
        if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
        else File.Move(temp, FilePath);
    }
}
