using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace Kodama.Phone;

/// <summary>
/// ターミナルのタブの接続先（ssh で入る PBX など）の 1 件。「接続」を押すと、ターミナルで ssh を起動する。
/// パスワードも、画面とファイルにそのまま見える形で持つ（2026-12-21 持ち主の判断: 試験と設定に使う道具なので、
/// 何かあったときに隠されているほうが困る）。
/// </summary>
public sealed class SshConnection
{
    public string Name { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 22;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";

    /// <summary>ssh に足す引数（例: <c>-i C:\Users\me\.ssh\id_ed25519</c>）。空でよい。</summary>
    public string Options { get; set; } = "";

    /// <summary>自由に書くメモ（Asterisk の版、SIP サーバーの設定、HGW の管理画面の場所など）。</summary>
    public string Note { get; set; } = "";

    /// <summary>一覧の 2 行目（labadmin@192.168.101.10 など。ポートは 22 以外のときだけ）。</summary>
    public string Target => (User.Length > 0 ? User + "@" : "") + Host + (Port != 22 ? ":" + Port : "");

    /// <summary>ターミナルで打つ ssh のコマンド（PowerShell の書き方）。パスワードは入れない（ssh は引数でパスワードを受け取らない）。</summary>
    public string Command
    {
        get
        {
            var command = new StringBuilder("ssh");
            if (Port != 22) command.Append(" -p ").Append(Port);
            if (Options.Trim().Length > 0) command.Append(' ').Append(Options.Trim());
            command.Append(' ').Append(User.Length > 0 ? User + "@" + Host : Host);
            return command.ToString();
        }
    }

    /// <summary>
    /// ホスト名・IP アドレスに使える文字（IPv6 の [ ] と % も）。空白や引用符は入れさせない（コマンドを壊さない）。
    /// 頭の「-」も入れさせない（ssh がオプションと読む）。
    /// </summary>
    private static readonly Regex HostPattern = new(@"^[A-Za-z0-9._:%\[\]][A-Za-z0-9._:%\[\]-]*$");

    /// <summary>ユーザー名に使える文字（空なら、ssh は Windows のユーザー名を使う）。頭の「-」は入れさせない。</summary>
    private static readonly Regex UserPattern = new(@"^([A-Za-z0-9._][A-Za-z0-9._-]*)?$");

    /// <summary>入れた値がおかしければ、その理由（画面に出す）。よければ null。</summary>
    public static string? Check(string name, string host, string port, string user)
    {
        if (name.Trim().Length == 0) return "名前を入れてください。";
        if (name.Contains('\n') || name.Contains('\r')) return "名前は 1 行にしてください。";
        if (!HostPattern.IsMatch(host.Trim())) return "ホストには、IP アドレスかホスト名を入れてください（空白は入れない）。";
        if (!int.TryParse(port.Trim(), out var number) || number < 1 || number > 65535) return "ポートは 1〜65535 の数にしてください（ssh の既定は 22）。";
        if (!UserPattern.IsMatch(user.Trim())) return "ユーザー名には、英数字と . _ - だけを使ってください。";
        return null;
    }
}

/// <summary>
/// 接続先の一覧。%APPDATA%\Kodama\Connections.txt に、メモ帳で読み書きできる形で残す（パスワードもそのまま）。
/// <code>
/// [拠点 A の PBX]
/// host=192.168.101.10
/// port=22
/// user=labadmin
/// password=...
/// options=
/// note=1 行目\n2 行目
/// </code>
/// 値の中の改行は \n、\ は \\ と書く。
/// </summary>
public sealed class SshConnections
{
    public static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kodama", "Connections.txt");

    public List<SshConnection> Entries { get; } = new();

    /// <summary>ファイルから読む（無ければ空）。読めない行は飛ばし、その数を返す。</summary>
    public int Load()
    {
        Entries.Clear();
        if (!File.Exists(FilePath)) return 0;

        var skipped = 0;
        SshConnection? current = null;
        foreach (var raw in File.ReadAllLines(FilePath, Encoding.UTF8))
        {
            var line = raw.TrimEnd();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal)) continue;

            if (line.StartsWith("[", StringComparison.Ordinal) && line.EndsWith("]", StringComparison.Ordinal))
            {
                current = new SshConnection { Name = line.Substring(1, line.Length - 2).Trim() };
                Entries.Add(current);
                continue;
            }

            var equals = line.IndexOf('=');
            if (current is null || equals <= 0)
            {
                skipped++;
                continue;
            }
            var value = Unescape(line.Substring(equals + 1));
            switch (line.Substring(0, equals).Trim().ToLowerInvariant())
            {
                case "host": current.Host = value.Trim(); break;
                case "port":
                    if (int.TryParse(value.Trim(), out var port) && port is >= 1 and <= 65535) current.Port = port;
                    else skipped++;
                    break;
                case "user": current.User = value.Trim(); break;
                case "password": current.Password = value; break;
                case "options": current.Options = value.Trim(); break;
                case "note": current.Note = value; break;
                default: skipped++; break;
            }
        }
        return skipped;
    }

    /// <summary>書く。途中で止まっても前のファイルを壊さないよう、別の名前に書いてから入れ替える。</summary>
    public void Save()
    {
        var text = new StringBuilder();
        text.AppendLine("# KodamaPhone の接続先（ターミナルのタブ）。画面で変えると書き直される。");
        text.AppendLine("# 値の中の改行は \\n、\\ は \\\\ と書く。");
        foreach (var c in Entries)
        {
            text.AppendLine();
            text.Append('[').Append(c.Name).AppendLine("]");
            text.Append("host=").AppendLine(Escape(c.Host));
            text.Append("port=").AppendLine(c.Port.ToString());
            text.Append("user=").AppendLine(Escape(c.User));
            text.Append("password=").AppendLine(Escape(c.Password));
            text.Append("options=").AppendLine(Escape(c.Options));
            text.Append("note=").AppendLine(Escape(c.Note));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        var temp = FilePath + ".tmp";
        File.WriteAllText(temp, text.ToString(), new UTF8Encoding(false));
        if (File.Exists(FilePath)) File.Replace(temp, FilePath, null);
        else File.Move(temp, FilePath);
    }

    /// <summary>1 行に書けるようにする（改行は \n、\ は \\）。電話機のファイル（SavedPhones.cs）でも使う。</summary>
    internal static string Escape(string value) =>
        value.Replace("\\", "\\\\").Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\\n");

    /// <summary>Escape の逆。</summary>
    internal static string Unescape(string value)
    {
        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] == '\\' && i + 1 < value.Length)
            {
                var next = value[++i];
                text.Append(next == 'n' ? Environment.NewLine : next.ToString());
            }
            else
            {
                text.Append(value[i]);
            }
        }
        return text.ToString();
    }
}
