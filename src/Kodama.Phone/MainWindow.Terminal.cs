using System.Diagnostics;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Kodama.Phone.Terminal;

namespace Kodama.Phone;

/// <summary>
/// 右側の画面のタブ（電話機・ターミナル・Asterisk の設定・AI）。ターミナルでは PowerShell が動き、ssh で PBX に入って Asterisk を調べられる。
/// ターミナルの部品（Terminal/）は Tsuzuri から写したもの。初めてタブを開いたときに作る（使わなければ WebView2 を起こさない）。
/// ターミナルの右には接続先の一覧があり、選んで「接続」を押すと、ターミナルで ssh を起動する。
/// 自宅で PBX の接続先を登録しておき、現地では選んで押すだけで入れるようにするため（2026-12-21 持ち主の希望）。
/// パスワードも隠さない（試験と設定に使う道具なので、何かあったときに見えないほうが困る。持ち主の判断）。
/// </summary>
public partial class MainWindow
{
    private TerminalView? _terminal;
    private readonly SshConnections _connections = new();

    /// <summary>次にターミナルを起動するときに動かす ssh（「接続」で入れる。起動したら空に戻す）。</summary>
    private SshConnection? _pendingSsh;

    private void OnPageTabChanged(object sender, RoutedEventArgs e)
    {
        // 画面を作っている途中（最初の IsChecked）では、まだ画面の部品が無い。
        if (PhonePage is null || TerminalPage is null || ConfigPage is null || AiPage is null) return;

        var showTerminal = TerminalTab.IsChecked == true;
        var showConfig = ConfigTab.IsChecked == true;
        var showAi = AiTab.IsChecked == true;
        PhonePage.Visibility = showTerminal || showConfig || showAi ? Visibility.Collapsed : Visibility.Visible;
        TerminalPage.Visibility = showTerminal ? Visibility.Visible : Visibility.Collapsed;
        ConfigPage.Visibility = showConfig ? Visibility.Visible : Visibility.Collapsed;
        AiPage.Visibility = showAi ? Visibility.Visible : Visibility.Collapsed;
        if (showConfig) OnConfigTabOpened();
        if (showAi) OnAiTabOpened();
        if (!showTerminal) return;

        EnsureTerminal();
        // タブを開いたら、そのまま打てるようにキーボードを渡す。
        Dispatcher.BeginInvoke(new Action(() => _terminal?.FocusTerminal()), DispatcherPriority.Input);
    }

    /// <summary>ターミナルが無ければ作る（作ると、ページの用意ができたところで TerminalCommand のものを起動する）。</summary>
    private void EnsureTerminal()
    {
        if (_terminal is not null) return;
        _terminal = new TerminalView(TerminalCommand, () => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        TerminalHost.Child = _terminal;
    }

    /// <summary>
    /// ターミナルで動かすもの。Windows に最初から入っている PowerShell（ssh も Windows に入っている）。
    /// 「接続」のあとは、PowerShell の中で ssh を起動する。ssh が終わっても PowerShell は残る（-NoExit）。
    /// </summary>
    private string TerminalCommand()
    {
        var powershell = "\"" + System.IO.Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "WindowsPowerShell", "v1.0", "powershell.exe") + "\" -NoLogo";

        var ssh = _pendingSsh;
        _pendingSsh = null;
        if (ssh is null) return powershell;

        // 打つコマンドを先に出す（何を動かしたかを、見て覚えられるように）。
        // 引用符の入れ子でこわれないよう、PowerShell に -EncodedCommand（UTF-16LE の Base64）で渡す。
        var script = new StringBuilder()
            .Append("Write-Host ").Append(Quote("> " + ssh.Command)).AppendLine(" -ForegroundColor DarkGray")
            .AppendLine(ssh.Command)
            .Append("Write-Host ").Append(Quote("[ssh が終わりました。ここからは PowerShell です]")).AppendLine(" -ForegroundColor DarkGray")
            .ToString();
        return powershell + " -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
    }

    /// <summary>PowerShell の一重引用符の文字列にする（中の ' は '' にする）。</summary>
    private static string Quote(string text) => "'" + text.Replace("'", "''") + "'";

    /// <summary>閉じるとき、ターミナルの PowerShell（とそこから起動した ssh など）と WebView2 を片付ける。</summary>
    private void DisposeTerminal()
    {
        _terminal?.Dispose();
        _terminal = null;
    }

    // ---- 接続先 ----

    private SshConnection? SelectedConnection => SshList.SelectedItem as SshConnection;

    private void LoadConnections()
    {
        try
        {
            var skipped = _connections.Load();
            if (skipped > 0)
            {
                _connectionsGuard.Arm();
                _loadProblems.Add($"接続先の {skipped} 行は読めなかったので飛ばした（{SshConnections.FilePath}）。");
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _connectionsGuard.Arm();
            _loadProblems.Add("接続先を読めない: " + Reason(ex));
        }
        ShowConnections(null);
    }

    private void ShowConnections(SshConnection? select)
    {
        RefreshConfigTargets();
        SshList.ItemsSource = _connections.Entries.OrderBy(c => c.Name, StringComparer.CurrentCulture).ToList();
        SshList.SelectedItem = select;
        UpdateConnectionButtons();
    }

    private void UpdateConnectionButtons()
    {
        var selected = SelectedConnection;
        SshConnectButton.IsEnabled = selected is not null;
        SshDeleteButton.IsEnabled = selected is not null;
        SshPasswordButton.IsEnabled = selected is { Password.Length: > 0 };
        SshSaveButton.Content = selected is not null ? "書き換える" : "足す";
        SshCommandText.Text = selected is not null ? "> " + selected.Command : "";
    }

    private void OnSshSelected(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedConnection is { } c)
        {
            SshNameBox.Text = c.Name;
            SshHostBox.Text = c.Host;
            SshPortBox.Text = c.Port.ToString();
            SshUserBox.Text = c.User;
            SshPasswordBox.Text = c.Password;
            SshOptionsBox.Text = c.Options;
            SshNoteBox.Text = c.Note;
        }
        UpdateConnectionButtons();
    }

    private void OnSshNew(object sender, RoutedEventArgs e)
    {
        SshList.SelectedItem = null;
        SshNameBox.Text = SshHostBox.Text = SshUserBox.Text = SshPasswordBox.Text = SshOptionsBox.Text = SshNoteBox.Text = "";
        SshPortBox.Text = "22";
        SshNameBox.Focus();
    }

    private void OnSshSave(object sender, RoutedEventArgs e)
    {
        var problem = SshConnection.Check(SshNameBox.Text, SshHostBox.Text, SshPortBox.Text, SshUserBox.Text);
        if (problem is not null)
        {
            ShowError(problem);
            return;
        }

        var entry = SelectedConnection;
        // 名前は接続先を見分けるもの（AI の台本 pbx.ps1 も名前で選ぶ）。同じ名前を 2 つ作らない（2026-12-21 のレビュー。
        // 前は同じ名前を何度でも登録でき、AI が思っていたのと違う PBX を直すおそれがあった）。
        var name = SshNameBox.Text.Trim();
        if (_connections.Entries.Any(c => !ReferenceEquals(c, entry) && string.Equals(c.Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            ShowError($"接続先「{name}」はもうあります。別の名前にしてください。");
            return;
        }
        var adding = entry is null;
        entry ??= new SshConnection();
        entry.Name = SshNameBox.Text.Trim();
        entry.Host = SshHostBox.Text.Trim();
        entry.Port = int.Parse(SshPortBox.Text.Trim());
        entry.User = SshUserBox.Text.Trim();
        entry.Password = SshPasswordBox.Text;
        entry.Options = SshOptionsBox.Text.Trim();
        entry.Note = SshNoteBox.Text;
        if (adding) _connections.Entries.Add(entry);

        if (SaveConnections()) ShowInfo($"接続先「{entry.Name}」を{(adding ? "足した" : "書き換えた")}。");
        ShowConnections(entry);
    }

    private void OnSshDelete(object sender, RoutedEventArgs e)
    {
        if (SelectedConnection is not { } entry) return;
        if (MessageBox.Show(this, $"接続先「{entry.Name}」を消しますか？", "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }
        _connections.Entries.Remove(entry);
        if (SaveConnections()) ShowInfo($"接続先「{entry.Name}」を消した。");
        ShowConnections(null);
        OnSshNew(sender, e);
    }

    private bool SaveConnections()
    {
        try
        {
            _connectionsGuard.BeforeSave();
            _connections.Save();
            ExportAiConnections();   // AI のタブの claude が読む接続先の一覧も合わせる
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowError("接続先を書けない: " + Reason(ex));
            return false;
        }
    }

    private void OnSshDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (SelectedConnection is not null) OnSshConnect(sender, e);
    }

    /// <summary>
    /// 選んでいる接続先に ssh する。ターミナルの PowerShell を起動し直し、その中で ssh を動かす。
    /// ターミナルで何か動いている（前の ssh など）ときは、終わらせてよいかを先に尋ねる。
    /// </summary>
    private void OnSshConnect(object sender, RoutedEventArgs e)
    {
        if (SelectedConnection is not { } entry) return;

        var running = RunningInTerminal();
        if (running.Count > 0 && MessageBox.Show(this,
                $"ターミナルで {string.Join("・", running)} が動いています。終わらせて「{entry.Name}」に接続しますか？",
                "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }

        _pendingSsh = entry;
        if (_terminal is null) EnsureTerminal();   // 作ったばかりなら、用意ができたところで ssh を起動する
        else _terminal.Restart();
        ShowInfo($"「{entry.Name}」に接続: {entry.Command}");
        Dispatcher.BeginInvoke(new Action(() => _terminal?.FocusTerminal()), DispatcherPriority.Input);
    }

    /// <summary>
    /// 選んでいる接続先のパスワードを、ターミナルに打って Enter を押す（ssh や sudo に尋ねられたときに押す）。
    /// 尋ねられたかどうかは見ない（押した人が画面で確かめる）。打った文字は、ssh も sudo も画面に出さない。
    /// </summary>
    private void OnSshTypePassword(object sender, RoutedEventArgs e)
    {
        if (SelectedConnection is not { Password.Length: > 0 } entry) return;
        if (_terminal is null || !_terminal.WriteInput(entry.Password + "\r"))
        {
            ShowError("ターミナルで何も動いていないので、パスワードを打てない。");
            return;
        }
        _terminal.FocusTerminal();
    }

    /// <summary>ターミナルの PowerShell の中で動いているもの（ssh など）の名前。PowerShell と画面の部品だけなら空。</summary>
    private List<string> RunningInTerminal()
    {
        var names = new List<string>();
        if (_terminal is null || !_terminal.IsRunning) return names;
        foreach (var id in _terminal.ProcessIds())
        {
            try
            {
                using var process = Process.GetProcessById(id);
                var name = process.ProcessName;
                if (!name.Equals("powershell", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("conhost", StringComparison.OrdinalIgnoreCase)
                    && !name.Equals("OpenConsole", StringComparison.OrdinalIgnoreCase)
                    && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    names.Add(name);
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // 調べている間に終わった
            }
        }
        return names;
    }
}
