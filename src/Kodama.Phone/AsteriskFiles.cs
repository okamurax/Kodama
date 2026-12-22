using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Renci.SshNet;

namespace Kodama.Phone;

/// <summary>
/// Asterisk の設定ファイル（/etc/asterisk）を、ssh で読み書きする（「Asterisk の設定」のタブ。2026-12-21 持ち主の希望）。
/// つなぎ先は、ターミナルのタブの接続先（ホスト・ユーザー・パスワード・「引数」の -i 鍵のファイル）。
/// 設定ファイルは asterisk のユーザーしか読めないので、sudo で読み書きする（sudo がパスワードを尋ねるなら、接続先のパスワードを渡す）。
/// 書くときは、先に同じ場所へ控え（pjsip.conf.kodama-20261221-123456）を作る。
/// どれもネットワークを待つので、画面のスレッドからは Task.Run で呼ぶ。
/// </summary>
public sealed class AsteriskFiles : IDisposable
{
    public const string Folder = "/etc/asterisk";

    /// <summary>Asterisk の記録（logger.conf の messages.log）。反映のあとに、増えた行を見せる。</summary>
    private const string LogFile = "/var/log/asterisk/messages.log";

    /// <summary>扱うファイルの名前に使える文字（コマンドに埋め込むので、空白・引用符・/ などは入れさせない）。</summary>
    private static readonly Regex FileNamePattern = new(@"^[A-Za-z0-9][A-Za-z0-9._-]*$");

    private readonly SshConnection _target;
    private readonly SshClient _ssh;
    private readonly SftpClient _sftp;

    public AsteriskFiles(SshConnection target)
    {
        _target = target;
        var info = new ConnectionInfo(target.Host, target.Port, target.User.Length > 0 ? target.User : Environment.UserName, AuthMethods(target).ToArray())
        {
            Timeout = TimeSpan.FromSeconds(10),
        };
        _ssh = new SshClient(info);
        _sftp = new SftpClient(info);
        _ssh.HostKeyReceived += OnHostKey;
        _sftp.HostKeyReceived += OnHostKey;
    }

    /// <summary>つないだ相手の鍵の指紋（SHA256）。試験の道具なので確かめずに受け入れ、出すだけにする。</summary>
    public string? HostKeyFingerprint { get; private set; }

    public string Name => _target.Name;

    private void OnHostKey(object? sender, Renci.SshNet.Common.HostKeyEventArgs e)
    {
        HostKeyFingerprint = "SHA256:" + e.FingerPrintSHA256;
        e.CanTrust = true;
    }

    /// <summary>入り方: パスワード（と、それを答えるキーボード対話）と、「引数」に -i があればその鍵のファイル。</summary>
    private static List<AuthenticationMethod> AuthMethods(SshConnection target)
    {
        var user = target.User.Length > 0 ? target.User : Environment.UserName;
        var methods = new List<AuthenticationMethod>();
        var key = KeyFile(target.Options);
        if (key is not null && File.Exists(key))
        {
            methods.Add(new PrivateKeyAuthenticationMethod(user, new PrivateKeyFile(key)));
        }
        if (target.Password.Length > 0)
        {
            methods.Add(new PasswordAuthenticationMethod(user, target.Password));
            var interactive = new KeyboardInteractiveAuthenticationMethod(user);
            interactive.AuthenticationPrompt += (_, e) =>
            {
                foreach (var prompt in e.Prompts) prompt.Response = target.Password;
            };
            methods.Add(interactive);
        }
        return methods;
    }

    /// <summary>ssh の引数から「-i 鍵のファイル」を取り出す（無ければ null）。</summary>
    internal static string? KeyFile(string options)
    {
        var match = Regex.Match(options, @"(?:^|\s)-i\s*(""[^""]+""|\S+)");
        return match.Success ? Environment.ExpandEnvironmentVariables(match.Groups[1].Value.Trim('"')) : null;
    }

    /// <summary>入れる手段があるか（パスワードか鍵のファイル）。無ければ、その理由。</summary>
    public static string? CannotLogIn(SshConnection target)
    {
        if (target.Password.Length > 0) return null;
        var key = KeyFile(target.Options);
        if (key is not null && File.Exists(key)) return null;
        return key is not null
            ? $"接続先「{target.Name}」の鍵のファイル（{key}）が見つかりません。"
            : $"接続先「{target.Name}」にパスワードが入っていません。ターミナルのタブの接続先で、パスワードを入れてください。";
    }

    public void Connect()
    {
        _ssh.Connect();
        _sftp.Connect();
    }

    public bool IsConnected => _ssh.IsConnected && _sftp.IsConnected;

    /// <summary>/etc/asterisk の設定ファイル（.conf）の名前の一覧。</summary>
    public List<string> ListFiles()
    {
        var result = Sudo($"ls -1 -- {Folder}");
        return result.Output.Split('\n').Select(n => n.Trim())
            .Where(n => n.EndsWith(".conf", StringComparison.Ordinal) && FileNamePattern.IsMatch(n))
            .OrderBy(n => n, StringComparer.Ordinal).ToList();
    }

    /// <summary>ファイルを読む（UTF-8）。行の終わりは LF のまま返す。</summary>
    public string ReadFile(string name)
    {
        CheckName(name);
        return Sudo($"cat -- {Folder}/{name}").Output;
    }

    /// <summary>
    /// ファイルを書く。今のサーバーの中身が expected と違えば（ほかで直された）、書かずに false。force なら構わず書く。
    /// 書く前に、同じ場所へ控えを作る（その名前を backup に返す）。持ち主と権限は、もとのファイルのまま（中身だけ入れ替える）。
    /// </summary>
    public bool WriteFile(string name, string content, string expected, bool force, out string backup)
    {
        CheckName(name);
        backup = "";
        if (!force && ReadFile(name) != expected) return false;

        var upload = $"{_sftp.WorkingDirectory}/.kodama-upload-{Guid.NewGuid():N}.conf";
        using (var stream = new MemoryStream(new UTF8Encoding(false).GetBytes(content.Replace("\r\n", "\n"))))
        {
            _sftp.UploadFile(stream, upload);
        }
        try
        {
            _sftp.ChangePermissions(upload, 600);   // rw-------（ほかのユーザーに読ませない。SSH.NET は 8 進の数字を 10 進の数として受け取る）
            backup = $"{name}.kodama-{DateTime.Now:yyyyMMdd-HHmmss}";
            Sudo($"sh -c 'cp -p -- {Folder}/{name} {Folder}/{backup} && cat -- {upload} > {Folder}/{name}'");
        }
        finally
        {
            try
            {
                _sftp.DeleteFile(upload);
            }
            catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or IOException)
            {
                // 消せなくても、ホームの隠しファイルが残るだけ
            }
        }
        return true;
    }

    /// <summary>そのファイルを Asterisk に読み込み直させるコマンド（asterisk -rx に渡すもの）。</summary>
    public static string ReloadCommand(string name) => name switch
    {
        "pjsip.conf" => "module reload res_pjsip.so",
        "extensions.conf" => "dialplan reload",
        "res_parking.conf" => "module reload res_parking.so",
        "features.conf" => "module reload features",
        "musiconhold.conf" => "module reload res_musiconhold.so",
        "voicemail.conf" => "module reload app_voicemail.so",
        "queues.conf" => "module reload app_queue.so",
        "logger.conf" => "logger reload",
        _ => "core reload",
    };

    /// <summary>反映する（asterisk -rx）。コマンドの出力と、そのあいだに増えた Asterisk の記録（messages.log）を返す。</summary>
    public string Reload(string name)
    {
        CheckName(name);
        var command = ReloadCommand(name);
        var before = Sudo($"sh -c 'wc -l < {LogFile} 2>/dev/null || echo 0'").Output.Trim();
        var output = Sudo($"asterisk -rx '{command}'").Output.TrimEnd();
        System.Threading.Thread.Sleep(1000);   // 記録が書かれるのを少し待つ
        var start = long.TryParse(before, out var lines) ? lines + 1 : 1;
        var log = Sudo($"sh -c 'tail -n +{start} {LogFile} 2>/dev/null | tail -n 40'").Output.TrimEnd();

        var text = new StringBuilder();
        text.Append("$ sudo asterisk -rx '").Append(command).AppendLine("'");
        if (output.Length > 0) text.AppendLine(output);
        text.AppendLine(log.Length > 0 ? "（Asterisk の記録 " + LogFile + " に増えた行）" : "（Asterisk の記録に増えた行は無い）");
        if (log.Length > 0) text.AppendLine(log);
        return text.ToString();
    }

    private static void CheckName(string name)
    {
        if (!FileNamePattern.IsMatch(name)) throw new ArgumentException($"ファイルの名前に使えない文字があります: {name}");
    }

    /// <summary>sudo でコマンドを動かす。sudo がパスワードを尋ねたら、接続先のパスワードを渡す（標準入力から）。失敗したら InvalidOperationException。</summary>
    private (string Output, string Error) Sudo(string command)
    {
        using var ssh = _ssh.CreateCommand($"sudo -S -p '' {command}");
        ssh.CommandTimeout = TimeSpan.FromSeconds(30);
        var running = ssh.BeginExecute();
        // 標準入力は、パスワードを渡したら閉じる（パスワードが無くても閉じる。sudo が尋ねたまま待ち続けないように）。
        // sudo がパスワードを尋ねない設定（NOPASSWD）なら、渡したものはコマンドに届くが、ここで動かすコマンドは標準入力を読まない。
        using (var input = ssh.CreateInputStream())
        {
            if (_target.Password.Length > 0)
            {
                var bytes = Encoding.UTF8.GetBytes(_target.Password + "\n");
                input.Write(bytes, 0, bytes.Length);
            }
        }
        ssh.EndExecute(running);
        var output = ssh.Result ?? "";
        var error = (ssh.Error ?? "").Trim();
        if (ssh.ExitStatus != 0)
        {
            throw new InvalidOperationException(error.Length > 0 ? error : $"失敗した（終わりの値 {ssh.ExitStatus}）: {command}");
        }
        return (output, error);
    }

    public void Dispose()
    {
        try
        {
            if (_sftp.IsConnected) _sftp.Disconnect();
            if (_ssh.IsConnected) _ssh.Disconnect();
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or IOException or ObjectDisposedException)
        {
        }
        _sftp.Dispose();
        _ssh.Dispose();
    }
}
