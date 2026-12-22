using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace Kodama.Phone;

/// <summary>「Asterisk の設定」のタブで開いているファイル 1 つ（サーバーから読んだ中身と、直している中身）。</summary>
public sealed class ConfigFile : Observable
{
    private string? _original;
    private string? _text;

    public ConfigFile(string name) => Name = name;

    public string Name { get; }

    /// <summary>サーバーから読んだ（保存した）中身。まだ読んでいなければ null。</summary>
    public string? Original { get => _original; set { _original = value; Changed(); } }

    /// <summary>直している中身（まだ読んでいなければ null）。</summary>
    public string? Text { get => _text; set { _text = value; Changed(); } }

    /// <summary>保存していない直しがあるか（行の終わりの違いは見ない）。</summary>
    public bool IsDirty => Original is not null && Text is not null && Normalize(Text) != Normalize(Original);

    /// <summary>タブに出す名前（直しがあれば ● を付ける）。</summary>
    public string Title => IsDirty ? Name + " ●" : Name;

    private void Changed() => Raise(nameof(Title));

    public static string Normalize(string text) => text.Replace("\r\n", "\n");
}

/// <summary>
/// 「Asterisk の設定」のタブ（2026-12-21 持ち主の希望）。PBX の /etc/asterisk の設定ファイルを、ターミナルのタブの接続先を使って
/// ssh で読み、画面で直して保存する（保存の前に控えを作る）。「保存して反映」で、そのファイルを Asterisk に読み込み直させる。
/// 最初に開くのは pjsip.conf と extensions.conf。ほかのファイルは「ほかのファイルを開く」でタブに足す。
/// </summary>
public partial class MainWindow
{
    private AsteriskFiles? _asterisk;
    private readonly ObservableCollection<ConfigFile> _configFiles = new() { new ConfigFile("pjsip.conf"), new ConfigFile("extensions.conf") };
    private ConfigFile? _configCurrent;
    private bool _configBusy;
    private bool _configLoadingEditor;
    private bool _configOpenedOnce;
    private bool _fillingConfigOther;

    private ConfigFile? SelectedConfigFile => ConfigFileTabs.SelectedItem as ConfigFile;

    /// <summary>タブを開いた。初めてなら、選べる接続先があれば、つないで読み込む。無ければ、先に接続先を登録するよう知らせる。</summary>
    private void OnConfigTabOpened()
    {
        if (ConfigFileTabs.ItemsSource is null)
        {
            ConfigFileTabs.ItemsSource = _configFiles;
            ConfigEditor.SyntaxHighlighting = ConfigHighlighting();
            ConfigEditor.Options.ConvertTabsToSpaces = false;
            ConfigFileTabs.SelectedIndex = 0;
        }
        RefreshConfigTargets();
        UpdateConfigButtons();
        if (_configOpenedOnce || _asterisk is not null) return;
        _configOpenedOnce = true;

        if (ConfigTargetBox.SelectedItem is not SshConnection target)
        {
            MessageBox.Show(this,
                "Asterisk の設定ファイルは、ssh で PBX につないで読み書きします。\n先に「ターミナル」のタブの「接続先」に、PBX（ホスト・ユーザー・パスワード）を登録してください。",
                "Kodama", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (AsteriskFiles.CannotLogIn(target) is { } reason)
        {
            MessageBox.Show(this, reason, "Kodama", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        ConnectConfig(target);
    }

    /// <summary>接続先の一覧を、ターミナルのタブの接続先に合わせる（選んでいたものは、同じ名前のものを選び直す）。</summary>
    private void RefreshConfigTargets()
    {
        if (ConfigTargetBox is null) return;
        var selectedName = (ConfigTargetBox.SelectedItem as SshConnection)?.Name ?? _asterisk?.Name;
        var list = _connections.Entries.OrderBy(c => c.Name, StringComparer.CurrentCulture).ToList();
        ConfigTargetBox.ItemsSource = list;
        ConfigTargetBox.SelectedItem = list.FirstOrDefault(c => c.Name == selectedName) ?? list.FirstOrDefault();
    }

    private void OnConfigConnect(object sender, RoutedEventArgs e)
    {
        if (ConfigTargetBox.SelectedItem is not SshConnection target)
        {
            MessageBox.Show(this, "先に「ターミナル」のタブの「接続先」に、PBX を登録してください。", "Kodama", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (AsteriskFiles.CannotLogIn(target) is { } reason)
        {
            MessageBox.Show(this, reason, "Kodama", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        if (!ConfirmDiscardConfig("つなぎ直します")) return;
        ConnectConfig(target);
    }

    /// <summary>つなぐ（前のつなぎは切る）。つないだら、ファイルの一覧を取り、選んでいるファイルを読む。</summary>
    private async void ConnectConfig(SshConnection target)
    {
        CloseConfigConnection();
        foreach (var file in _configFiles)
        {
            file.Original = null;
            file.Text = null;
        }
        ShowConfigText(SelectedConfigFile);

        var files = new AsteriskFiles(target);
        SetConfigBusy(true, $"{target.Target} につないでいます…");
        try
        {
            var names = await Task.Run(() =>
            {
                files.Connect();
                return files.ListFiles();
            });
            _asterisk = files;
            ConfigTargetText.Text = $"{target.Target} につないだ（{AsteriskFiles.Folder}）";
            AppendConfigOutput($"{target.Target} につないだ。相手の鍵の指紋 {files.HostKeyFingerprint}");
            ShowInfo($"{target.Name}（{target.Target}）につないだ。");

            _fillingConfigOther = true;
            ConfigOtherBox.ItemsSource = names;
            ConfigOtherBox.SelectedItem = null;
            _fillingConfigOther = false;
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException or InvalidOperationException
                                       or IOException or ArgumentException)
        {
            files.Dispose();
            ConfigTargetText.Text = "つないでいない";
            AppendConfigOutput($"{target.Target} につなげなかった: {Reason(ex)}");
            MessageBox.Show(this, $"{target.Name}（{target.Target}）に ssh でつなげませんでした。\n{Reason(ex)}\n\nターミナルのタブで「接続」して、入れるかを確かめてください。",
                "Kodama", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            SetConfigBusy(false, null);
        }
        if (_asterisk is not null && SelectedConfigFile is { Original: null } current) await LoadConfigFile(current);
    }

    private void OnConfigFileSelected(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedConfigFile is not { } file) return;
        ShowConfigText(file);
        if (file.Original is null && _asterisk is not null && !_configBusy) _ = LoadConfigFile(file);
    }

    /// <summary>「ほかのファイルを開く」で選んだファイルを、タブに足して開く（もう開いていれば、そのタブにする）。</summary>
    private void OnConfigOtherFile(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingConfigOther || ConfigOtherBox.SelectedItem is not string name) return;
        var file = _configFiles.FirstOrDefault(f => f.Name == name);
        if (file is null)
        {
            file = new ConfigFile(name);
            _configFiles.Add(file);
        }
        ConfigFileTabs.SelectedItem = file;
        _fillingConfigOther = true;
        ConfigOtherBox.SelectedItem = null;
        _fillingConfigOther = false;
    }

    /// <summary>エディタにファイルの中身を出す（まだ読んでいなければ空で、直せないようにする）。</summary>
    private void ShowConfigText(ConfigFile? file)
    {
        _configCurrent = file;
        _configLoadingEditor = true;
        ConfigEditor.Text = file?.Text ?? "";
        ConfigEditor.ScrollToHome();
        _configLoadingEditor = false;
        UpdateConfigButtons();
    }

    private async Task LoadConfigFile(ConfigFile file)
    {
        if (_asterisk is not { } asterisk) return;
        SetConfigBusy(true, $"{file.Name} を読んでいます…");
        try
        {
            var text = await Task.Run(() => asterisk.ReadFile(file.Name));
            file.Original = text;
            file.Text = text;
            if (ReferenceEquals(file, _configCurrent)) ShowConfigText(file);
            AppendConfigOutput($"{AsteriskFiles.Folder}/{file.Name} を読んだ（{CountLines(text)} 行）。");
            ShowInfo($"{file.Name} を読んだ（{CountLines(text)} 行）。");
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or InvalidOperationException or IOException)
        {
            AppendConfigOutput($"{file.Name} を読めなかった: {Reason(ex)}");
            ShowError($"{file.Name} を読めない: {Reason(ex)}");
        }
        finally
        {
            SetConfigBusy(false, null);
        }
    }

    private void OnConfigTextChanged(object? sender, EventArgs e)
    {
        if (_configLoadingEditor || _configCurrent is not { Original: not null } file) return;
        file.Text = ConfigEditor.Text;
        UpdateConfigButtons();
    }

    private void OnConfigSave(object sender, RoutedEventArgs e) => _ = SaveConfig(reload: false);

    private void OnConfigSaveReload(object sender, RoutedEventArgs e) => _ = SaveConfig(reload: true);

    /// <summary>
    /// 保存する（控えを作ってから書く）。サーバーのファイルが、読んだあとにほかで直されていたら、上書きしてよいかを尋ねる。
    /// reload なら、保存のあとで Asterisk に読み込み直させ、その結果（コマンドの出力と、増えた記録）を下に出す。
    /// 直しが無くても reload なら反映だけする。
    /// </summary>
    private async Task SaveConfig(bool reload)
    {
        if (_asterisk is not { } asterisk || _configCurrent is not { Original: not null, Text: not null } file) return;
        SetConfigBusy(true, $"{file.Name} を保存しています…");
        try
        {
            if (file.IsDirty)
            {
                var text = file.Text;
                var original = file.Original;
                string backup = "";
                var written = await Task.Run(() => asterisk.WriteFile(file.Name, text, original, force: false, out backup));
                if (!written)
                {
                    var answer = MessageBox.Show(this,
                        $"{file.Name} は、読み込んだあとに、ほかで直されています（ターミナルの vi などで）。\n上書きしますか？\n\n「いいえ」なら保存しません（「読み込み直す」で、今のサーバーの中身を見られます）。",
                        "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Warning);
                    if (answer != MessageBoxResult.Yes)
                    {
                        AppendConfigOutput($"{file.Name} は保存しなかった（ほかで直されていた）。");
                        return;
                    }
                    await Task.Run(() => asterisk.WriteFile(file.Name, text, original, force: true, out backup));
                }
                file.Original = ConfigFile.Normalize(text);
                AppendConfigOutput($"{AsteriskFiles.Folder}/{file.Name} を保存した（控え: {backup}）。");
                ShowInfo($"{file.Name} を保存した（控え: {backup}）。");
            }
            else if (!reload)
            {
                ShowInfo($"{file.Name} は直していないので、保存しなかった。");
                return;
            }

            if (reload)
            {
                SetConfigBusy(true, $"{file.Name} を反映しています…");
                var result = await Task.Run(() => asterisk.Reload(file.Name));
                AppendConfigOutput(result.TrimEnd());
                ShowInfo($"{file.Name} を反映した（{AsteriskFiles.ReloadCommand(file.Name)}）。結果は下の欄。");
            }
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or InvalidOperationException or IOException or ArgumentException)
        {
            AppendConfigOutput($"{file.Name} を保存・反映できなかった: {Reason(ex)}");
            ShowError($"{file.Name} を保存・反映できない: {Reason(ex)}");
        }
        finally
        {
            SetConfigBusy(false, null);
        }
    }

    /// <summary>保存せずに、サーバーにあるファイルを Asterisk に読み込み直させる。</summary>
    private async void OnConfigReload(object sender, RoutedEventArgs e)
    {
        if (_asterisk is not { } asterisk || _configCurrent is not { } file) return;
        if (file.IsDirty && MessageBox.Show(this,
                $"{file.Name} には保存していない直しがあります。反映されるのはサーバーにある中身（直す前）です。続けますか？",
                "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }
        SetConfigBusy(true, $"{file.Name} を反映しています…");
        try
        {
            AppendConfigOutput((await Task.Run(() => asterisk.Reload(file.Name))).TrimEnd());
            ShowInfo($"{file.Name} を反映した。結果は下の欄。");
        }
        catch (Exception ex) when (ex is Renci.SshNet.Common.SshException or InvalidOperationException or IOException)
        {
            AppendConfigOutput($"{file.Name} を反映できなかった: {Reason(ex)}");
            ShowError($"{file.Name} を反映できない: {Reason(ex)}");
        }
        finally
        {
            SetConfigBusy(false, null);
        }
    }

    /// <summary>直したところを捨てて、サーバーのファイルを読み込み直す。</summary>
    private void OnConfigRevert(object sender, RoutedEventArgs e)
    {
        if (_configCurrent is not { } file) return;
        if (file.IsDirty && MessageBox.Show(this, $"{file.Name} の直したところを捨てて、サーバーの中身を読み込み直しますか？",
                "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
        {
            return;
        }
        _ = LoadConfigFile(file);
    }

    /// <summary>保存していない直しがあれば、捨ててよいかを尋ねる（無ければ true）。</summary>
    private bool ConfirmDiscardConfig(string action)
    {
        var dirty = _configFiles.Where(f => f.IsDirty).Select(f => f.Name).ToList();
        if (dirty.Count == 0) return true;
        return MessageBox.Show(this, $"Asterisk の設定のタブに、保存していない直しがあります（{string.Join("・", dirty)}）。\n捨てて{action}か？",
            "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Warning) == MessageBoxResult.Yes;
    }

    private void SetConfigBusy(bool busy, string? text)
    {
        _configBusy = busy;
        if (text is not null) ShowInfo(text);
        UpdateConfigButtons();
    }

    private void UpdateConfigButtons()
    {
        if (ConfigSaveButton is null) return;
        var ready = !_configBusy && _asterisk is not null && _configCurrent is { Original: not null };
        var dirty = _configCurrent?.IsDirty == true;
        ConfigEditor.IsEnabled = _asterisk is not null && _configCurrent is { Original: not null };
        ConfigEditor.IsReadOnly = _configBusy;
        ConfigSaveButton.IsEnabled = ready && dirty;
        ConfigSaveReloadButton.IsEnabled = ready;
        ConfigSaveReloadButton.Content = dirty ? "保存して反映" : "反映";
        ConfigReloadButton.IsEnabled = ready && dirty;
        ConfigRevertButton.IsEnabled = ready;
        ConfigConnectButton.IsEnabled = !_configBusy;
        ConfigConnectButton.Content = _asterisk is null ? "つなぐ" : "つなぎ直す";
        ConfigFileState.Text = _configCurrent is null ? ""
            : _asterisk is null ? "つないでいない"
            : _configCurrent.Original is null ? "まだ読んでいない"
            : $"{AsteriskFiles.Folder}/{_configCurrent.Name}　{CountLines(_configCurrent.Text ?? "")} 行" + (dirty ? "　保存していない直しがある" : "");
    }

    private void AppendConfigOutput(string text)
    {
        ConfigOutput.AppendText($"{DateTime.Now:HH:mm:ss}  {text.Replace("\n", Environment.NewLine + "          ")}{Environment.NewLine}");
        ConfigOutput.ScrollToEnd();
    }

    private static int CountLines(string text) => text.Length == 0 ? 0 : text.TrimEnd('\n').Split('\n').Length;

    private void CloseConfigConnection()
    {
        _asterisk?.Dispose();
        _asterisk = null;
        if (ConfigTargetText is not null) ConfigTargetText.Text = "";
    }

    /// <summary>閉じるとき、ssh のつなぎを切る。</summary>
    private void DisposeConfig() => CloseConfigConnection();

    /// <summary>
    /// Asterisk の設定ファイルの色分け。; から行の終わりまで（コメント）、[セクション]、項目の名前（type = など）、
    /// exten・same・include、${変数}・$[式]、#include。
    /// </summary>
    private static IHighlightingDefinition ConfigHighlighting()
    {
        const string xshd = """
            <SyntaxDefinition name="AsteriskConf" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
              <Color name="Comment" foreground="#6A737D" />
              <Color name="Section" foreground="#1D4ED8" fontWeight="bold" />
              <Color name="Key" foreground="#9A3412" />
              <Color name="Dialplan" foreground="#7C3AED" fontWeight="bold" />
              <Color name="Variable" foreground="#047857" />
              <RuleSet>
                <Span color="Comment"><Begin>;</Begin></Span>
                <Rule color="Variable">\$\{[^}]*\}|\$\[[^\]]*\]</Rule>
                <Rule color="Section">^\s*\[[^\]]*\](\([^)]*\))?</Rule>
                <Rule color="Dialplan">^\s*(\#include|\#tryinclude|exten|same|include)\b</Rule>
                <Rule color="Key">^\s*[A-Za-z0-9_.\-]+(?=\s*=)</Rule>
              </RuleSet>
            </SyntaxDefinition>
            """;
        using var reader = XmlReader.Create(new StringReader(xshd));
        return HighlightingLoader.Load(reader, HighlightingManager.Instance);
    }
}
