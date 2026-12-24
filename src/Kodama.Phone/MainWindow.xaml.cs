using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Media;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Kodama.Core;
using Kodama.Core.Audio;

namespace Kodama.Phone;

/// <summary>
/// 電話機の画面。電話機を足し、選んだ電話機の通話キーで発信・応答・切断・保留・転送・DTMF をする。
/// 画面は 0.2 秒ごとにエンジンの様子を読み直す（エンジンのイベントは別のスレッドから来るので、読み直すほうが確か）。
/// </summary>
public partial class MainWindow : Window
{
    private const int MaxShownEvents = 2000;
    private const int MaxShownTrace = 2000;

    private PhoneEngine _engine;
    private readonly ObservableCollection<PhoneItem> _phones = new();
    private readonly ObservableCollection<PhoneEvent> _events = new();
    private readonly ObservableCollection<SipTraceEntry> _trace = new();
    private readonly DispatcherTimer _timer;
    private SipTraceEntry? _lastTrace;
    private readonly Ringer _ringer = new();
    private readonly RingTracker _ringTracker = new();
    private readonly AddressBook _addressBook = new();
    private static readonly string AddressBookPath = System.IO.Path.Combine(DataFolder.Roaming, "AddressBook.csv");
    private readonly ClipPlayer _tonePlayer = new();
    private readonly CallToneTracker _callToneTracker = new();
    private CallTone _callTone = CallTone.None;
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly PhoneSettings _settings = PhoneSettings.Load();
    private bool _fillingRingtones;
    private bool _ringerFailed;
    private bool _closed;
    private bool _changingBind;

    /// <summary>
    /// 待ち受けるアドレスを変えている（電話機を外して足し直している）。この間は電話機の一覧を空にしているので、ファイルに書かない
    /// （2026-12-21 の再レビュー。前は、変えている間に終わった BLF キーの取り外しが、空の一覧でファイルを上書きし、電話機が全部消えた）。
    /// </summary>
    private bool _rebinding;

    /// <summary>電話機を書き換えている（外して足し直している）。この間は待ち受けるアドレスを変えない。</summary>
    private bool _replacingPhone;

    // 読めなかった分のあるファイルは、次に保存する前に控えを取る。
    private readonly OverwriteGuard _phonesGuard = new(SavedPhones.FilePath);
    private readonly OverwriteGuard _addressBookGuard = new(AddressBookPath);
    private readonly OverwriteGuard _connectionsGuard = new(SshConnections.FilePath);

    /// <summary>ファイルを読めなかった・電話機を足し直せなかったわけ（ほかの知らせに消されないよう、最後にまとめて出す）。</summary>
    private readonly List<string> _loadProblems = new();

    /// <summary>電話機の設定の欄に、こちらで入れたときの中身。今の中身と違えば、使う人が直している途中。</summary>
    private PhoneForm? _filledForm;
    private bool _fillingDevices;
    private SoundDevice? _device;
    private LineItem? _voiceLine;
    private LineItem? _testLine;
    private short[]? _testClip;
    private ClipPort? _testPort;
    private bool _makingTestVoice;
    private readonly Dictionary<string, short[]> _testClips = new();
    private int _ticks;

    public MainWindow()
    {
        InitializeComponent();
        FitToScreen();
        ContentRendered += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(FitHeightToPhonePanel));
        PhoneList.ItemsSource = _phones;
        EventList.ItemsSource = _events;
        TraceList.ItemsSource = _trace;
        for (var i = 1; i <= Core.Phone.MaxLines; i++)
        {
            NewLinesBox.Items.Add(i);
        }
        NewLinesBox.SelectedItem = 2;

        _addresses = LocalAddresses() ?? Array.Empty<IPAddress>();
        var bind = SavedBindAddress();
        _engine = CreateEngine(bind);
        _bindWatch = new BindWatch(IPAddress.TryParse(_missingBindAddress ?? "", out var wanted) ? wanted : bind, bind);
        FillBindAddresses();
        FillSoundDevices();
        FillRingtones();
        LoadAddressBook();
        LoadConnections();
        _filledForm = CurrentPhoneForm();
        RestorePhones();
        ShowLoadProblems();

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(200) };
        _timer.Tick += (_, _) => RefreshAll();
        _timer.Start();
        UpdateButtons();
    }

    /// <summary>
    /// 窓の大きさ（MainWindow.xaml の 1240×790）が画面（タスクバーを除いた所）より大きければ、画面に収めて真ん中に置く
    /// （2026-12-22 持ち主の希望。低い画面では窓の下がはみ出し、全画面にしないと操作画面にスクロールバーが出た）。
    /// </summary>
    private void FitToScreen()
    {
        var area = SystemParameters.WorkArea;
        if (Width <= area.Width && Height <= area.Height) return;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height));
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = area.Left + Math.Max(0, (area.Width - Width) / 2);
        Top = area.Top + Math.Max(0, (area.Height - Height) / 2);
    }

    /// <summary>
    /// 起動したとき、窓の高さを、電話機の操作画面がスクロールせずにちょうど入る高さにする（2026-12-22 持ち主の希望。
    /// 前は 940 で、下が余って長すぎた）。余っていれば縮め、足りなければ画面に入る範囲で伸ばす。
    /// 電話機が無い（操作画面が出ていない）・最大化しているときは、そのまま（MainWindow.xaml の高さ）。
    /// </summary>
    private void FitHeightToPhonePanel()
    {
        if (WindowState != WindowState.Normal || PhonePanel.Visibility != Visibility.Visible) return;
        var spare = PhonePanel.ViewportHeight - PhonePanel.ExtentHeight;
        if (Math.Abs(spare) < 1) return;
        var area = SystemParameters.WorkArea;
        var height = Math.Max(MinHeight, Math.Min(area.Height, Height - spare + 2));   // 2 は、行の端数で入りきらないことがないように
        if (Math.Abs(height - Height) < 1) return;
        Height = height;
        if (Top + Height > area.Bottom) Top = Math.Max(area.Top, area.Bottom - Height);
    }

    private PhoneItem? Selected => PhoneList.SelectedItem as PhoneItem;

    private LineItem? SelectedLine => Selected?.SelectedLine;

    // ---- エンジン ----

    private PhoneEngine CreateEngine(IPAddress bind)
    {
        var engine = new PhoneEngine(bind);
        engine.EventLogged += e => Dispatcher.BeginInvoke(new Action(() =>
        {
            // 作り直す前のエンジンからの、遅れて届いた記録は出さない。
            if (ReferenceEquals(engine, _engine))
            {
                AddEvent(e);
            }
        }));
        return engine;
    }

    /// <summary>
    /// 待ち受けるアドレスの候補: この PC の中だけ（127.0.0.1）と、この PC の IPv4 アドレス。
    /// 今待ち受けているアドレスがこの PC から無くなっていれば、そう書いて残し、欄を赤くする。
    /// </summary>
    private void FillBindAddresses()
    {
        if (BindBox.IsDropDownOpen) return;   // 選んでいる途中に作り直さない（次に調べたときに直す）
        var current = _engine.BindAddress;
        var lost = !IPAddress.IsLoopback(current) && !_addresses.Contains(current);
        var items = new List<(string Text, IPAddress Address)> { ("127.0.0.1（この PC の中だけ）", IPAddress.Loopback) };
        items.AddRange(_addresses.Select(a => (a.ToString(), a)));
        if (lost) items.Add(($"{current}（今は無い）", current));

        if (lost) BindBox.Foreground = ErrorBrush;
        else BindBox.ClearValue(ForegroundProperty);
        if (BindBox.Items.Cast<ComboBoxItem>().Select(i => ((string)i.Content, (IPAddress)i.Tag)).SequenceEqual(items)) return;
        _changingBind = true;
        BindBox.Items.Clear();
        foreach (var (text, address) in items)
        {
            BindBox.Items.Add(new ComboBoxItem { Content = text, Tag = address });
        }
        BindBox.SelectedItem = BindBox.Items.Cast<ComboBoxItem>().First(i => current.Equals(i.Tag));
        _changingBind = false;
    }

    /// <summary>この PC の IPv4 アドレス（127.x を除く。付いたばかりでまだ使えないものも除く）。調べられなければ null。</summary>
    private static IReadOnlyList<IPAddress>? LocalAddresses()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                .Where(n => n.OperationalStatus == OperationalStatus.Up)
                .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                .Where(u => u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address)
                    && u.DuplicateAddressDetectionState is DuplicateAddressDetectionState.Preferred or DuplicateAddressDetectionState.Deprecated)
                .Select(u => u.Address)
                .Distinct()
                .ToList();
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private async void OnBindChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_changingBind || BindBox.SelectedItem is not ComboBoxItem { Tag: IPAddress address } || address.Equals(_engine.BindAddress))
        {
            return;
        }
        // 電話機はエンジンのアドレスでポートを開いている。電話機があれば、外して、新しいアドレスで同じ設定のまま足し直す
        // （2026-12-21 のレビュー。前は電話機を全部外さないと変えられず、外すと保存した電話機の設定も消えた。
        // DHCP などでアドレスが変わって 127.0.0.1 で起動したとき、選び直す手段が無かった）。
        if (_replacingPhone)
        {
            RevertBindBox();
            ShowError("電話機を書き換えている途中なので、待ち受けるアドレスを変えられない。書き換えが終わってから変えてください。");
            return;
        }
        if (_phones.Count > 0)
        {
            var busy = _phones.Where(p => p.Lines.Any(l => l.Model.State != CallState.Idle)).Select(p => p.Number).ToList();
            if (busy.Count > 0)
            {
                RevertBindBox();
                ShowError($"電話機 {string.Join("・", busy)} が通話中なので、待ち受けるアドレスを変えられない。通話を終えてから変えてください。");
                return;
            }
            _askingBind = true;
            var answer = MessageBox.Show(this,
                $"電話機 {_phones.Count} 台を外して、{address} で足し直します（SIP サーバーへの登録もし直します。BLF キーもそのまま）。よいですか？",
                "Kodama", MessageBoxButton.YesNo, MessageBoxImage.Question);
            _askingBind = false;
            if (answer != MessageBoxResult.Yes)
            {
                RevertBindBox();
                return;
            }
        }
        await Rebind(address, $"待ち受けるアドレスを {address} にした");
    }

    /// <summary>電話機を全部外し、このアドレスで同じ設定のまま足し直す（待ち受けるアドレスを変えたとき・消えたアドレスが戻ったとき）。</summary>
    private async Task Rebind(IPAddress address, string done)
    {
        var selected = Selected?.Number;
        BindBox.IsEnabled = false;
        _rebinding = true;
        try
        {
            var restore = _phones.Count > 0;
            // 足し直す電話機は、ファイルでなく、ここで控えた設定から読む（ファイルは書けないことも、あとから書き換わることもある）。
            var snapshot = CurrentPhones();
            if (restore)
            {
                WritePhones(snapshot);   // 一覧を空にする前に、今の電話機をファイルにも書いておく
                if (_testLine is not null) StopTestVoice("テスト音声を止めた（待ち受けるアドレスを変えるため）。");
                _voiceLine = null;
                _phones.Clear();
            }
            var old = _engine;
            _settings.Set(BindAddressSetting, address.ToString());
            // 古い電話機の登録を取り消して、ポートを閉じてから、新しいアドレスで開く。
            await OffUi(() => old.DisposeAsync().AsTask());
            _engine = CreateEngine(address);
            _bindWatch = new BindWatch(address, address);
            _missingBindAddress = null;
            FillBindAddresses();
            RevertBindBox();
            _lastTrace = null;
            _trace.Clear();
            if (restore)
            {
                var form = CurrentPhoneForm();
                var filled = _filledForm;
                RestorePhones(snapshot);
                PhoneList.SelectedItem = _phones.FirstOrDefault(p => p.Number == selected) ?? (form == filled ? _phones.FirstOrDefault() : null);
                if (form != filled) KeepPhoneForm(form, Selected is null ? filled : _filledForm);
            }
            ShowInfo(done + (restore ? $"（電話機 {_phones.Count} 台を足し直した）。" : "。"));
            ShowLoadProblems();
        }
        finally
        {
            _rebinding = false;
            BindBox.IsEnabled = true;
            UpdateButtons();
        }
    }

    /// <summary>待ち受けるアドレスの欄を、今のエンジンのアドレスに戻す（変えるのをやめたとき）。</summary>
    private void RevertBindBox()
    {
        _changingBind = true;
        BindBox.SelectedItem = BindBox.Items.Cast<ComboBoxItem>().First(i => _engine.BindAddress.Equals(i.Tag));
        _changingBind = false;
    }

    // ---- マイクとスピーカー ----

    private void FillSoundDevices()
    {
        _fillingDevices = true;
        try
        {
            RefillDevices(SoundDevice.Microphones(), SoundDevice.Speakers());
        }
        catch (Exception ex)
        {
            ShowError("音声の機器を調べられない: " + Reason(ex));
        }
        _fillingDevices = false;
    }

    private void OnVoiceChanged(object sender, RoutedEventArgs e)
    {
        _resumeVoice = false;
        if (VoiceBox.IsChecked == true)
        {
            StartDevice();
        }
        else
        {
            StopDevice();
            ShowInfo("マイクとスピーカーを使うのをやめた（識別トーンを送る）。");
        }
    }

    private void OnSoundDeviceChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingDevices) return;
        _wantedMic = SelectedDeviceName(MicBox);
        _wantedSpeaker = SelectedDeviceName(SpeakerBox);
        UseSelectedSpeakerForTones(reopen: false);
        if (_device is not null)
        {
            StopDevice();
            StartDevice();
        }
    }

    // ---- 着信音 ----

    private const string RingtoneSetting = "ringtone";
    private const string RingVolumeSetting = "ringvolume";
    private const int DefaultRingVolume = 60;

    /// <summary>着信音の一覧を並べ、前回の設定（なければ「電子音（プルルル）」と音量 60）を選ぶ。</summary>
    private void FillRingtones()
    {
        _fillingRingtones = true;
        foreach (RingtoneKind kind in Enum.GetValues(typeof(RingtoneKind)))
        {
            RingtoneBox.Items.Add(new ComboBoxItem { Content = Ringtones.NameOf(kind), Tag = kind });
        }
        var saved = Enum.TryParse<RingtoneKind>(_settings.Get(RingtoneSetting), out var k) && Enum.IsDefined(typeof(RingtoneKind), k)
            ? k
            : RingtoneKind.Trill;
        RingtoneBox.SelectedItem = RingtoneBox.Items.Cast<ComboBoxItem>().First(i => (RingtoneKind)i.Tag == saved);
        var volume = int.TryParse(_settings.Get(RingVolumeSetting), out var v) ? Math.Max(0, Math.Min(100, v)) : DefaultRingVolume;
        RingVolumeSlider.Value = volume;
        _ringer.Kind = saved;
        _ringer.Volume = volume / 100f;
        RingVolumeText.Text = $"{volume}%";
        _ringer.Failed += reason => ShowError("着信音を鳴らせない: " + reason);
        _fillingRingtones = false;
        UpdateRingPreview();
    }

    private void OnRingtoneChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_fillingRingtones || RingtoneBox.SelectedItem is not ComboBoxItem { Tag: RingtoneKind kind })
        {
            return;
        }
        _ringer.Kind = kind;
        _ringerFailed = false;
        _settings.Set(RingtoneSetting, kind.ToString());
        UpdateRingPreview();
    }

    private void OnRingVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_fillingRingtones || RingVolumeText is null)
        {
            return;
        }
        var volume = (int)Math.Round(RingVolumeSlider.Value);
        _ringer.Volume = volume / 100f;
        RingVolumeText.Text = $"{volume}%";
        _settings.Set(RingVolumeSetting, volume.ToString());
    }

    private void OnRingPreview(object sender, RoutedEventArgs e)
    {
        _ringerFailed = false;
        _ringer.Preview();
    }

    private void UpdateRingPreview() =>
        RingPreviewButton.IsEnabled = _ringer.Kind != RingtoneKind.Off && _ringer.Mode == RingMode.Silent;

    /// <summary>
    /// 鳴っている着信があれば着信音を鳴らす。ただし、マイクとスピーカーで通話中なら、話のじゃまにならない短い音にする
    /// （出た直前から鳴っていた着信は、一斉着信のほかの台の呼び出しかもしれないので、すぐには鳴らさない。RingTracker）。
    /// 鳴らせなかったときは、エラーを 1 回だけ出して、Windows の通知音で代わりに知らせる。
    /// </summary>
    private void UpdateRinger(bool ringing)
    {
        var talking = _device is not null && _phones.Any(p => p.Lines.Any(l => l.State is not CallState.Idle and not CallState.RingingIn));
        var ringingLines = _phones.SelectMany(p => p.Lines).Where(l => l.State == CallState.RingingIn);
        var mode = _ringTracker.Decide(ringingLines, talking, _clock.Elapsed);
        if (mode != _ringer.Mode && !_ringerFailed)
        {
            var failed = false;
            void OnFailed(string _) => failed = true;
            _ringer.Failed += OnFailed;
            _ringer.Update(mode);
            _ringer.Failed -= OnFailed;
            _ringerFailed = failed;
        }
        if (_ringerFailed && ringing && DateTime.Now - _lastFallbackRing > TimeSpan.FromSeconds(2))
        {
            _lastFallbackRing = DateTime.Now;
            SystemSounds.Asterisk.Play();
        }
        if (!ringing)
        {
            _ringerFailed = false;
        }
        UpdateRingPreview();
    }

    private DateTime _lastFallbackRing;

    // ---- アドレス帳 ----

    /// <summary>相手の URI から、アドレス帳の名前を引く（無ければ null）。</summary>
    private string? NameOf(string? party) => _addressBook.Lookup(party)?.Name;

    private AddressEntry? SelectedAddress => AddressList.SelectedItem as AddressEntry;

    private void LoadAddressBook()
    {
        try
        {
            var skipped = _addressBook.Load(AddressBookPath);
            if (skipped > 0)
            {
                _addressBookGuard.Arm();
                _loadProblems.Add($"アドレス帳の {skipped} 行は読めなかったので飛ばした（{AddressBookPath}）。");
            }
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            _addressBookGuard.Arm();
            _loadProblems.Add("アドレス帳を読めない: " + Reason(ex));
        }
        ShowAddresses(null);
    }

    /// <summary>探す欄で絞った一覧を出し直し、select を選ぶ。</summary>
    private void ShowAddresses(AddressEntry? select)
    {
        var shown = _addressBook.Search(AddressSearchBox.Text);
        AddressList.ItemsSource = shown.ToList();
        AddressList.SelectedItem = select is not null && shown.Contains(select) ? select : null;
        AddressCountText.Text = shown.Count == _addressBook.Entries.Count
            ? $"{shown.Count} 件"
            : $"{shown.Count} / {_addressBook.Entries.Count} 件";
        UpdateAddressButtons();
    }

    private void UpdateAddressButtons()
    {
        var selected = SelectedAddress is not null;
        AddressDialButton.IsEnabled = selected && Selected is not null;
        AddressToDestinationButton.IsEnabled = selected;
        AddressDeleteButton.IsEnabled = selected;
        AddressSaveButton.Content = selected ? "書き換える" : "足す";
        AddressFromCallButton.IsEnabled = SelectedLine?.Model.RemoteParty is not null;
    }

    private void OnAddressSearch(object sender, TextChangedEventArgs e) => ShowAddresses(SelectedAddress);

    private void OnAddressSelected(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedAddress is { } entry)
        {
            AddressNameBox.Text = entry.Name;
            AddressNumberBox.Text = entry.Number;
            AddressNoteBox.Text = entry.Note;
        }
        UpdateAddressButtons();
    }

    private void OnAddressNew(object sender, RoutedEventArgs e)
    {
        AddressList.SelectedItem = null;
        AddressNameBox.Clear();
        AddressNumberBox.Clear();
        AddressNoteBox.Clear();
        AddressNameBox.Focus();
    }

    private void OnAddressSave(object sender, RoutedEventArgs e)
    {
        AddressEntry entry;
        try
        {
            entry = SelectedAddress is { } old
                ? _addressBook.Update(old, AddressNameBox.Text, AddressNumberBox.Text, AddressNoteBox.Text)
                : _addressBook.Add(AddressNameBox.Text, AddressNumberBox.Text, AddressNoteBox.Text);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowError(Reason(ex));
            return;
        }
        if (SaveAddressBook())
        {
            ShowInfo($"アドレス帳に「{entry.Name}」（{entry.Number}）を入れた。");
        }
        // 足した相手が絞り込みで隠れないように、探す欄を空にする。
        if (!_addressBook.Search(AddressSearchBox.Text).Contains(entry))
        {
            AddressSearchBox.Clear();
        }
        ShowAddresses(entry);
    }

    private void OnAddressDelete(object sender, RoutedEventArgs e)
    {
        if (SelectedAddress is not { } entry)
        {
            return;
        }
        var answer = MessageBox.Show(this, $"「{entry.Name}」（{entry.Number}）をアドレス帳から消しますか？", "アドレス帳",
            MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes)
        {
            return;
        }
        _addressBook.Remove(entry);
        if (SaveAddressBook())
        {
            ShowInfo($"アドレス帳から「{entry.Name}」を消した。");
        }
        AddressNameBox.Clear();
        AddressNumberBox.Clear();
        AddressNoteBox.Clear();
        ShowAddresses(null);
    }

    private bool SaveAddressBook()
    {
        try
        {
            _addressBookGuard.BeforeSave();
            _addressBook.Save(AddressBookPath);
            return true;
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowError("アドレス帳を保存できない: " + Reason(ex));
            return false;
        }
    }

    private void OnAddressDial(object sender, RoutedEventArgs e)
    {
        if (SelectedAddress is not { } entry)
        {
            return;
        }
        if (Selected is null)
        {
            ShowError("かける電話機を、左の一覧で選んでください。");
            return;
        }
        DestinationBox.Text = entry.DialString;
        Dial();
    }

    private void OnAddressToDestination(object sender, RoutedEventArgs e)
    {
        if (SelectedAddress is { } entry)
        {
            DestinationBox.Text = entry.DialString;
            DestinationBox.Focus();
            DestinationBox.CaretIndex = DestinationBox.Text.Length;
        }
    }

    private void OnAddressDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 一覧の行をダブルクリックしたときだけ（スクロールバーなどは除く）。
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(AddressList, source) is ListBoxItem)
        {
            OnAddressDial(sender, e);
        }
    }

    private void OnAddressFromCall(object sender, RoutedEventArgs e)
    {
        var number = AddressBook.PartyNumber(SelectedLine?.Model.RemoteParty);
        if (number.Length == 0)
        {
            ShowError("選んでいる通話に相手がいません。");
            return;
        }
        AddressNumberBox.Text = number;
        ShowInfo(number.StartsWith("0", StringComparison.Ordinal)
            ? $"番号の欄に {number} を入れた。外線の相手なら、かけ直せるように頭に外線の 0 を足してください。"
            : $"番号の欄に {number} を入れた。");
        AddressNameBox.Focus();
    }

    // ---- 呼出音と話中音 ----

    /// <summary>相手からの音が届いているとみなす大きさ（RMS。-40 dBFS ほど）。これより小さければ、無音が届いているだけとみなす。</summary>
    private const short EarlyMediaRms = 330;

    /// <summary>
    /// 呼出音・話中音・切断音を、選んだスピーカーで鳴らす（識別トーンで試験しているときも、進み具合が耳で分かるように鳴らす）。
    /// いつ鳴らすかは CallToneTracker が決める。呼出音は、相手側が音を流してきたら（アーリーメディア）止める。
    /// </summary>
    private void UpdateCallTones()
    {
        var lines = _phones.SelectMany(p => p.Lines)
            .Select(l => new CallToneLine(l, l.State, l.Model.EndCount, l.Model.LastEndCause))
            .ToList();
        var voice = _voiceLine;
        var hearing = voice is not null && voice.Model.ReceivedWave.Snapshot(30).Any(p => p.Rms >= EarlyMediaRms);
        var tone = _callToneTracker.Decide(lines, voice, hearing, _clock.Elapsed);
        if (tone == _callTone)
        {
            return;
        }
        var previous = _callTone;
        _callTone = tone;
        if (tone == CallTone.None && previous == CallTone.Hangup)
        {
            // 切断音は短いので、最後まで鳴らす（読み直しの間隔しだいで、終わる前に止めてしまわないように）。
            return;
        }
        switch (tone)
        {
            case CallTone.Ringback:
                _tonePlayer.Play(CallTones.Ringback(), loop: true);
                break;
            case CallTone.Busy:
                _tonePlayer.Play(CallTones.Busy(), loop: false);
                break;
            case CallTone.Hangup:
                _tonePlayer.Play(CallTones.Hangup(), loop: false);
                break;
            default:
                _tonePlayer.Stop();
                break;
        }
    }

    /// <summary>マイクとスピーカーを開く。開けなければ、わけを出して印を外し、false を返す。</summary>
    private bool StartDevice()
    {
        var mic = MicBox.SelectedItem is ComboBoxItem { Tag: int m } ? m : SoundDevice.DefaultDevice;
        var speaker = SpeakerBox.SelectedItem is ComboBoxItem { Tag: int s } ? s : SoundDevice.DefaultDevice;
        try
        {
            _device = new SoundDevice(mic, speaker);
            ApplyAudioPorts();
            ShowInfo("マイクとスピーカーを使う。選んでいる通話で話せます。");
            return true;
        }
        catch (Exception ex)
        {
            _device = null;
            VoiceBox.IsChecked = false;
            ShowError("マイクかスピーカーを開けない: " + Reason(ex));
            return false;
        }
    }

    private void StopDevice()
    {
        var device = _device;
        _device = null;
        ApplyAudioPorts();
        device?.Dispose();
        MicMeter.Value = 0;
    }

    /// <summary>
    /// マイクとスピーカーを、話している通話に付ける（ほかの通話は無音）。使わないときは、どの通話も識別トーン。
    /// テスト音声を送っている通話には、テスト音声を付ける（話している通話なら、相手の声はスピーカーに出す）。
    /// 話す通話は、選んでいる通話が使われていれば（発信中・通話中・保留など）それ。
    /// 選んでいる通話が空いているか鳴っているだけなら、今まで話していた通話が使われている限り、そのまま。
    /// </summary>
    private void ApplyAudioPorts()
    {
        var selected = SelectedLine;
        var previousInUse = _voiceLine is { State: not CallState.Idle } previous
            && _phones.Any(x => x.Lines.Contains(previous));
        if (selected is { State: not CallState.Idle and not CallState.RingingIn } || !previousInUse)
        {
            if (!ReferenceEquals(_voiceLine, selected))
            {
                // マイクを別の通話へつなぎ替える。前の通話に向けて話した音を、次の通話へ送らない（2026-12-21 のレビュー）。
                _device?.DiscardMic();
            }
            _voiceLine = selected;
        }

        foreach (var ext in _phones)
        {
            foreach (var line in ext.Lines)
            {
                IAudioPort? port = _device is null ? null : ReferenceEquals(line, _voiceLine) ? _device : SilentPort.Instance;
                if (ReferenceEquals(line, _testLine) && _testClip is not null)
                {
                    var inner = ReferenceEquals(line, _voiceLine) ? _device : null;
                    if (_testPort is null || !ReferenceEquals(_testPort.Inner, inner))
                    {
                        _testPort = new ClipPort(_testClip, TestVoice.Gap, inner);
                    }
                    port = _testPort;
                }
                if (!ReferenceEquals(line.Model.AudioPort, port))
                {
                    line.Model.AudioPort = port;
                }
            }
        }
    }

    // ---- テスト音声 ----

    /// <summary>選んでいる通話でテスト音声を送り始める。送っていれば止める。</summary>
    private async void OnTestVoice(object sender, RoutedEventArgs e)
    {
        if (_testLine is not null)
        {
            StopTestVoice($"テスト音声を止めた（{_testLine.Model.Number} の{_testLine.Title}）。");
            return;
        }
        if (SelectedLine is not { IsConnected: true } line || _makingTestVoice)
        {
            ShowError("テスト音声は、通話中の通話で送れます。");
            return;
        }
        var number = line.Model.Number;
        if (!_testClips.TryGetValue(number, out var clip))
        {
            _makingTestVoice = true;
            UpdateButtons();
            ShowInfo("テスト音声を作っています…");
            var synthesized = false;
            clip = await Task.Run(() => TestVoice.Make(number, out synthesized));
            _makingTestVoice = false;
            _testClips[number] = clip;
            if (!synthesized)
            {
                ShowInfo("音声合成が使えないので、声に似た音をテスト音声にする。");
            }
        }
        if (!line.IsConnected || _testLine is not null)
        {
            UpdateButtons();
            return;
        }
        _testLine = line;
        _testClip = clip;
        _testPort = null;
        ApplyAudioPorts();
        UpdateButtons();
        ShowInfo($"{number} の{line.Title}から、テスト音声をくり返し送っています（{clip.Length / Tones.SampleRate} 秒 + 無音 {TestVoice.Gap.TotalSeconds:0} 秒）。");
    }

    private void StopTestVoice(string message)
    {
        _testLine = null;
        _testClip = null;
        _testPort = null;
        ApplyAudioPorts();
        UpdateButtons();
        ShowInfo(message);
    }

    // ---- 電話機を足す・書き換える・外す ----
    // 電話機の設定の欄は、接続先の欄（ターミナルのタブ）と同じ動き（2026-12-21 持ち主の希望）。
    // 一覧で電話機を選ぶと、その設定が欄に入り、「書き換える」で直せる。「新しく」で選ぶのをやめて、新しい電話機を足す。

    private void OnPhoneSave(object sender, RoutedEventArgs e)
    {
        if (Selected is { } item) ReplacePhone(item);
        else AddPhoneFromForm();
    }

    /// <summary>欄の内容の SIP アカウント（登録しないなら null）。おかしければ ArgumentException。</summary>
    private SipAccount? FormAccount()
    {
        if (UsePbxBox.IsChecked != true) return null;
        var account = new SipAccount(ServerBox.Text.Trim(), UserBox.Text.Trim(), SipPasswordBox.Text);
        account.Validate();
        return account;
    }

    private void AddPhoneFromForm()
    {
        if (_rebinding)
        {
            ShowError("待ち受けるアドレスを変えている途中なので、電話機を足せない。変え終わってから足してください。");
            return;
        }
        var number = NewNumberBox.Text.Trim();
        try
        {
            var ext = _engine.AddPhone(number, lines: (int)NewLinesBox.SelectedItem, account: FormAccount());
            var item = new PhoneItem(ext);
            _phones.Add(item);
            PhoneList.SelectedItem = item;
            SavePhones();
            ShowInfo($"電話機 {number} を足した（{StateLook.Party(ext.Uri)}）。");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            ShowError(Reason(ex));
        }
    }

    /// <summary>
    /// 選んでいる電話機を、欄の内容で作り直す（外して、同じ場所に足し直す。BLF キーは引き継ぐ）。
    /// 通話中（待ち受け以外の通話がある）は書き換えない。足し直せなかったときは、前の設定で足し直す。
    /// </summary>
    private async void ReplacePhone(PhoneItem item)
    {
        var number = NewNumberBox.Text.Trim();
        var lines = (int)NewLinesBox.SelectedItem;
        SipAccount? account;
        try
        {
            account = FormAccount();
        }
        catch (ArgumentException ex)
        {
            ShowError(Reason(ex));
            return;
        }

        var old = item.Model;
        if (number == old.Number && lines == old.Lines.Count && Equals(account, old.Account))
        {
            ShowInfo($"電話機 {number} の設定は変わっていない。");
            return;
        }
        if (old.Lines.Any(l => l.State != CallState.Idle))
        {
            ShowError($"電話機 {old.Number} は通話中なので書き換えられません。通話が終わってからにしてください。");
            return;
        }
        if (number != old.Number && _phones.Any(p => p.Number == number))
        {
            ShowError($"電話機 {number} はもうあります。");
            return;
        }

        var blf = old.BlfKeys.Select(k => k.Target).ToList();
        var oldAccount = old.Account;
        var oldLines = old.Lines.Count;
        var index = _phones.IndexOf(item);
        PhoneSaveButton.IsEnabled = false;
        _replacingPhone = true;
        try
        {
            _phones.Remove(item);
            await OffUi(() => _engine.RemovePhoneAsync(old.Number));

            Core.Phone ext;
            string? failure = null;
            try
            {
                ext = _engine.AddPhone(number, lines: lines, account: account);
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                failure = Reason(ex);
                ext = _engine.AddPhone(old.Number, lines: oldLines, account: oldAccount);   // 前の設定で戻す
            }

            var added = new PhoneItem(ext);
            _phones.Insert(Math.Min(index, _phones.Count), added);
            var lostBlf = new List<string>();
            foreach (var target in blf)
            {
                try
                {
                    ext.AddBlf(target);
                }
                catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                {
                    lostBlf.Add(target);
                }
            }
            PhoneList.SelectedItem = added;
            SavePhones();

            if (failure is not null) ShowError($"書き換えられなかったので、前の設定に戻した: {failure}");
            else if (lostBlf.Count > 0) ShowError($"電話機 {number} を書き換えた。BLF キー {string.Join("・", lostBlf)} は引き継げなかった（SIP サーバーに登録しない電話機は BLF を使えない）。");
            else ShowInfo($"電話機 {number} を書き換えた（{StateLook.Party(ext.Uri)}）。");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            // 前の設定でも足し直せなかった（ポートが取れないなど）。一覧から消えたままになるので、ファイルは書かない（次に起動したときに足し直す）。
            // このあと別の電話機を足す・外すとファイルを書くので、その前に控えを取る。
            _phonesGuard.Arm();
            ShowError($"電話機 {old.Number} を足し直せなかった: {Reason(ex)}");
        }
        finally
        {
            _replacingPhone = false;
            PhoneSaveButton.IsEnabled = true;
        }
    }

    /// <summary>選ぶのをやめて、新しい電話機を足せるようにする（番号は、最後に選んでいた電話機の次の番号。SIP サーバーはそのまま）。</summary>
    private void OnPhoneNew(object sender, RoutedEventArgs e)
    {
        var last = Selected?.Number ?? _phones.LastOrDefault()?.Number;
        PhoneList.SelectedItem = null;
        NewNumberBox.Text = last is null ? "" : NextNumber(last);
        NewLinesBox.SelectedItem = 2;
        UserBox.Text = UsePbxBox.IsChecked == true ? NewNumberBox.Text : "";
        SipPasswordBox.Text = "";
        _filledForm = CurrentPhoneForm();
        NewNumberBox.Focus();
        UpdatePhoneForm();
    }

    /// <summary>電話機を選んだら、その設定を欄に入れる（選ぶのをやめたときは、欄はそのまま）。</summary>
    private void FillPhoneForm(PhoneItem item)
    {
        NewNumberBox.Text = item.Number;
        NewLinesBox.SelectedItem = item.Lines.Count;
        UsePbxBox.IsChecked = item.Model.Account is not null;
        ServerBox.Text = item.Model.Account?.Server ?? "";
        UserBox.Text = item.Model.Account?.User ?? "";
        SipPasswordBox.Text = item.Model.Account?.Password ?? "";
        _filledForm = CurrentPhoneForm();
    }

    /// <summary>電話機の設定の欄の中身（直したかどうかを比べるため）。</summary>
    private sealed record PhoneForm(string Number, object? Lines, bool? UsePbx, string Server, string User, string Password);

    private PhoneForm CurrentPhoneForm() =>
        new(NewNumberBox.Text, NewLinesBox.SelectedItem, UsePbxBox.IsChecked, ServerBox.Text, UserBox.Text, SipPasswordBox.Text);

    /// <summary>直している途中だった欄の中身を、元に戻す（電話機を足し直すと、欄は選んだ電話機の設定で埋まる）。カーソルの場所も残す。</summary>
    private void KeepPhoneForm(PhoneForm form, PhoneForm? filled)
    {
        var focused = new[] { NewNumberBox, ServerBox, UserBox, SipPasswordBox }.FirstOrDefault(b => b.IsKeyboardFocused);
        var caret = focused?.CaretIndex ?? 0;
        UsePbxBox.IsChecked = form.UsePbx;
        NewNumberBox.Text = form.Number;
        NewLinesBox.SelectedItem = form.Lines;
        ServerBox.Text = form.Server;
        UserBox.Text = form.User;
        SipPasswordBox.Text = form.Password;
        _filledForm = filled;
        if (focused is not null) focused.CaretIndex = caret;
    }

    /// <summary>電話機の設定を直している途中か（欄の中身を変えた、または欄に字を入れるところ）。</summary>
    private bool IsEditingPhone =>
        CurrentPhoneForm() != _filledForm || NewLinesBox.IsDropDownOpen
        || new[] { NewNumberBox, ServerBox, UserBox, SipPasswordBox }.Any(b => b.IsKeyboardFocused);

    private void UpdatePhoneForm()
    {
        PhoneSaveButton.Content = Selected is null ? "足す" : "書き換える";
    }

    // ---- 電話機を残す（次に起動したときに足し直す） ----

    private const string BindAddressSetting = "BindAddress";

    /// <summary>前に選んだ待ち受けアドレスが、この PC に今は無かったときの、そのアドレス（起動したときに知らせる）。</summary>
    private string? _missingBindAddress;

    /// <summary>前に選んだ待ち受けるアドレス。今のこの PC に無ければ 127.0.0.1。</summary>
    private IPAddress SavedBindAddress()
    {
        var text = _settings.Get(BindAddressSetting) ?? "";
        if (IPAddress.TryParse(text, out var saved)
            && (saved.Equals(IPAddress.Loopback) || _addresses.Contains(saved)))
        {
            return saved;
        }
        if (text.Length > 0) _missingBindAddress = text;
        return IPAddress.Loopback;
    }

    /// <summary>
    /// 前に足していた電話機を、同じ番号・通話の数・アカウント・BLF キーで足し直す（2026-12-21 持ち主の希望。起動し直しても残す）。
    /// 足せなかった電話機はファイルに残す（次に電話機を足す・外すときは、ファイルの控えを取ってから書く）。
    /// </summary>
    /// <param name="saved">渡したら、ファイルでなくこれを足し直す（待ち受けるアドレスを変えるとき）。</param>
    private void RestorePhones(List<SavedPhone>? saved = null)
    {
        if (saved is null)
        {
            try
            {
                saved = SavedPhones.Load(out var skipped);
                if (skipped > 0)
                {
                    _phonesGuard.Arm();
                    _loadProblems.Add($"電話機のファイルの {skipped} 行は読めなかったので飛ばした（{SavedPhones.FilePath}）。");
                }
            }
            catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
            {
                _phonesGuard.Arm();
                _loadProblems.Add("電話機のファイルを読めない: " + Reason(ex));
                return;
            }
        }

        var problems = new List<string>();
        foreach (var p in saved)
        {
            try
            {
                var account = p.Server.Length > 0 ? new SipAccount(p.Server, p.User, p.Password) : null;
                account?.Validate();
                var ext = _engine.AddPhone(p.Number, lines: Math.Min(p.Lines, Core.Phone.MaxLines), account: account);
                _phones.Add(new PhoneItem(ext));
                foreach (var target in p.Blf)
                {
                    try
                    {
                        ext.AddBlf(target);
                    }
                    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
                    {
                        problems.Add($"{p.Number} の BLF {target}: {Reason(ex)}");
                    }
                }
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
            {
                problems.Add($"{p.Number}: {Reason(ex)}");
            }
        }

        if (_phones.Count > 0) PhoneList.SelectedItem = _phones[0];
        if (problems.Count > 0)
        {
            _phonesGuard.Arm();
            _loadProblems.Add("前の電話機を足し直せなかった: " + string.Join(" / ", problems));
        }
        else if (_missingBindAddress is { } missing)
        {
            // DHCP などでアドレスが変わった・まだネットワークがつながっていない。
            // 選び直せば、電話機は新しいアドレスで足し直す（OnBindChanged）。前のアドレスが付いたら、自動で足し直す（ApplyAddresses）。
            ShowError($"前の待ち受けアドレス {missing} がこの PC に無いので、{_engine.BindAddress} で待ち受けています。"
                + $"{missing} が付いたら、自動で切り替えます。アドレスが変わったのなら、上の「待ち受けるアドレス」で選び直してください。");
            _missingBindAddress = null;
        }
        else if (_phones.Count > 0) ShowInfo($"前の電話機 {_phones.Count} 台を足し直した（{_engine.BindAddress} で待ち受け）。");
    }

    /// <summary>読めなかったファイル・足し直せなかった電話機があれば知らせる。</summary>
    private void ShowLoadProblems()
    {
        if (_loadProblems.Count == 0) return;
        ShowError(string.Join(" / ", _loadProblems)
            + " 次に保存するときは、今のファイルの控え（名前.backup-日時）を同じフォルダに取ってから書く。");
        _loadProblems.Clear();
    }

    /// <summary>
    /// 今の電話機の一覧をファイルに書く（足す・外す・BLF キーを足す・外すたびに）。
    /// 待ち受けるアドレスを変えている間は書かない（一覧を空にしているので）。
    /// </summary>
    private void SavePhones()
    {
        if (_rebinding) return;
        WritePhones(CurrentPhones());
    }

    /// <summary>今の電話機の設定（ファイルに書く形）。</summary>
    private List<SavedPhone> CurrentPhones() =>
        _phones.Select(item =>
        {
            var saved = new SavedPhone { Number = item.Number, Lines = item.Lines.Count };
            if (item.Model.Account is { } account)
            {
                saved.Server = account.Server;
                saved.User = account.User;
                saved.Password = account.Password;
            }
            saved.Blf.AddRange(item.Model.BlfKeys.Select(k => k.Target));
            return saved;
        }).ToList();

    private void WritePhones(List<SavedPhone> phones)
    {
        try
        {
            _phonesGuard.BeforeSave();
            SavedPhones.Save(phones);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException)
        {
            ShowError("電話機のファイルを書けない: " + Reason(ex));
        }
    }

    /// <summary>次に足しそうな番号（101 を足したら 102）。数字でなければ空。</summary>
    private static string NextNumber(string number) =>
        long.TryParse(number, out var n) && n < long.MaxValue ? (n + 1).ToString() : "";

    private async void OnRemovePhone(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } item)
        {
            ShowError("外す電話機を、左の一覧で選んでください。");
            return;
        }
        _phones.Remove(item);
        SavePhones();
        await OffUi(() => _engine.RemovePhoneAsync(item.Number));
        ShowInfo($"電話機 {item.Number} を外した。");
    }

    private void OnPhoneSelected(object sender, SelectionChangedEventArgs e)
    {
        PhonePanel.DataContext = Selected;
        if (Selected is { } selected) FillPhoneForm(selected);
        UpdatePhoneForm();
        PhonePanel.Visibility = Selected is null ? Visibility.Collapsed : Visibility.Visible;
        NoPhoneText.Visibility = Selected is null ? Visibility.Visible : Visibility.Collapsed;
        UpdateButtons();
    }

    private void OnLineKey(object sender, RoutedEventArgs e)
    {
        if (Selected is { } ext && sender is FrameworkElement { Tag: LineItem line })
        {
            ext.SelectedLine = line;
            UpdateButtons();
        }
    }

    // ---- BLF ----

    private void OnAddBlf(object sender, RoutedEventArgs e) => AddBlf();

    private void OnBlfTargetKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            AddBlf();
            e.Handled = true;
        }
    }

    private void AddBlf()
    {
        if (Selected is not { } ext)
        {
            return;
        }
        var target = BlfTargetBox.Text.Trim();
        try
        {
            ext.Model.AddBlf(target);
            BlfTargetBox.Clear();
            SavePhones();
            ShowInfo($"電話機 {ext.Number} に、{target} を見張る BLF キーを足した。");
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
        {
            ShowError(Reason(ex));
        }
    }

    /// <summary>BLF キーを押すと、その番号にかける（パーク保留の置き場なら、置かれた通話を取る）。</summary>
    private void OnBlfKey(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: BlfItem item })
        {
            DestinationBox.Text = item.Target;
            Dial();
        }
    }

    private async void OnRemoveBlf(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } ext || (sender as FrameworkElement)?.DataContext is not BlfItem item)
        {
            return;
        }
        await OffUi(() => ext.Model.RemoveBlfAsync(item.Target));
        // 外している間に、待ち受けるアドレスを変えた・電話機を書き換えたなら、この電話機はもう一覧に無い。
        // 外したキーは、そのとき控えた設定に入っていない（キーは外し始めたときに一覧から除く）ので、ここでは書かない。
        if (_phones.Contains(ext)) SavePhones();
        ShowInfo($"電話機 {ext.Number} の BLF キー {item.Target} を外した。");
    }

    // ---- 電話の操作 ----

    private void OnDial(object sender, RoutedEventArgs e) => Dial();

    private void OnDestinationKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            Dial();
            e.Handled = true;
        }
    }

    /// <summary>
    /// 発信したが、まだ相手が出ていない（つながらずに終わってもいない）通話と、その発信先（2026-12-21）。
    /// 押してから通話の状態が「発信中」に変わるまでには少し間があるので、その間に押されても、同じ枠でもう一度かけないように押さえる。
    /// </summary>
    private readonly Dictionary<LineItem, string> _outgoing = new();

    /// <summary>この通話の枠で、いま発信できるか（待ち受け中で、押さえている発信も無い）。</summary>
    private bool CanDialOn(LineItem line) => line.Model.State == CallState.Idle && !_outgoing.ContainsKey(line);

    private void Dial()
    {
        if (Selected is not { } ext)
        {
            return;
        }
        var destination = AddressBook.ToDestination(DestinationBox.Text);   // 手で入れた番号の「-」などを取る
        if (destination.Length == 0)
        {
            ShowError("発信先を入れてください（電話機の番号か SIP の URI）。");
            return;
        }
        // 同じ相手へ、呼び出している発信が既にあれば、もう一本かけない（2026-12-21。アドレス帳の「発信」を続けて 2 回押すと、
        // 空いているもう一つの通話の枠でも同じ相手にかけていた）。違う相手へかけるのと、つながったあとでかけ直すのはよい。
        if (ext.Lines.FirstOrDefault(l => _outgoing.TryGetValue(l, out var to) && string.Equals(to, destination, StringComparison.OrdinalIgnoreCase)) is { } calling)
        {
            ext.SelectedLine = calling;
            ShowError($"{destination} へは、{calling.Title}で発信しているところです。");
            return;
        }
        // 選んでいる通話が空いていればそれで、使っていれば空いている通話の枠でかける。
        var line = CanDialOn(ext.SelectedLine)
            ? ext.SelectedLine
            : ext.Lines.FirstOrDefault(CanDialOn);
        if (line is null)
        {
            ShowError("空いている通話の枠がありません。");
            return;
        }
        ext.SelectedLine = line;
        _outgoing[line] = destination;
        UpdateButtons();
        Run($"{ext.Number} から {destination} への発信", async () =>
        {
            try
            {
                var task = OffUi(() => line.Model.Dial(destination));
                ShowInfo($"{ext.Number}（{line.Title}）から {destination} へ発信した。");
                if (!await task)
                {
                    ShowError($"{destination} につながらなかった: {line.Model.LastEndReason}");
                }
            }
            finally
            {
                _outgoing.Remove(line);
            }
        });
    }

    private void OnAnswer(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } ext)
        {
            return;
        }
        // 選んでいる通話が鳴っていればそれに、でなければ鳴っている通話に出る。
        var line = ext.SelectedLine.Model.State == CallState.RingingIn
            ? ext.SelectedLine
            : ext.Lines.FirstOrDefault(l => l.Model.State == CallState.RingingIn);
        if (line is null)
        {
            ShowError("鳴っている着信がありません。");
            return;
        }
        ext.SelectedLine = line;
        Run("応答", async () =>
        {
            var ends = line.Model.EndCount;
            await OffUi(() => line.Model.AnswerAsync());
            // 出られなかった（音声の準備に失敗した・行き違いで切れた）なら、応答したとは言わない。
            if (line.Model.EndCount == ends) ShowInfo($"{ext.Number}（{line.Title}）で応答した。");
            else ShowError($"{ext.Number}（{line.Title}）で応答できなかった: {line.Model.LastEndReason}");
        });
    }

    private void OnHangup(object sender, RoutedEventArgs e)
    {
        if (SelectedLine is { } line)
        {
            Run("切断", async () =>
            {
                await OffUi(() => line.Model.HangupAsync());
                ShowInfo($"{line.Model.Number}（{line.Title}）を切った。");
            });
        }
    }

    private void OnHold(object sender, RoutedEventArgs e)
    {
        if (SelectedLine is not { } line)
        {
            return;
        }
        if (line.Model.State == CallState.Holding)
        {
            Run("保留の解除", async () =>
            {
                await OffUi(() => line.Model.ResumeAsync());
                ShowInfo($"{line.Model.Number}（{line.Title}）の保留を解いた。");
            });
        }
        else
        {
            Run("保留", async () =>
            {
                await OffUi(() => line.Model.HoldAsync());
                ShowInfo($"{line.Model.Number}（{line.Title}）を保留にした。");
            });
        }
    }

    private void OnTransfer(object sender, RoutedEventArgs e)
    {
        if (SelectedLine is not { } line)
        {
            return;
        }
        var destination = AddressBook.ToDestination(DestinationBox.Text);   // 手で入れた番号の「-」などを取る
        if (destination.Length == 0)
        {
            ShowError("転送先を、発信先の欄に入れてください。");
            return;
        }
        Run("転送", async () =>
        {
            ShowInfo($"{destination} への転送を頼んでいます…");
            var ok = await OffUi(() => line.Model.TransferAsync(destination));
            if (ok)
            {
                ShowInfo($"相手が {destination} への転送を受け付けた。");
            }
            else
            {
                ShowError($"相手が {destination} への転送を受け付けなかった。");
            }
        });
    }

    private void OnAttendedTransfer(object sender, RoutedEventArgs e)
    {
        if (Selected is not { } ext || HeldPartner(ext) is not { } held)
        {
            ShowError("取次ぎは、1 つの通話を保留にして、別の通話で話しているときにできます。");
            return;
        }
        var talking = ext.SelectedLine;
        Run("取次ぎ", async () =>
        {
            ShowInfo($"{held.Title} の相手と {talking.Title} の相手をつないでいます…");
            var ok = await OffUi(() => held.Model.AttendedTransferAsync(talking.Model));
            if (ok)
            {
                ShowInfo("取次ぎを相手が受け付けた。");
            }
            else
            {
                ShowError("取次ぎを相手が受け付けなかった。");
            }
        });
    }

    /// <summary>取次ぎの相手: 選んでいる通話が話していて、ほかに保留にしている通話があれば、その通話。</summary>
    private static LineItem? HeldPartner(PhoneItem ext) =>
        ext.SelectedLine.Model.State is CallState.InCall or CallState.Held
            ? ext.Lines.FirstOrDefault(l => !ReferenceEquals(l, ext.SelectedLine) && l.Model.State == CallState.Holding)
            : null;

    private void OnKey(object sender, RoutedEventArgs e)
    {
        var key = (string)((Button)sender).Content;
        if (SelectedLine is { IsConnected: true } line)
        {
            Run($"DTMF「{key}」の送信", async () =>
            {
                await OffUi(() => line.Model.SendDtmfAsync(key));
                ShowInfo($"DTMF「{key}」を送った。");
            });
            return;
        }
        DestinationBox.AppendText(key);
        DestinationBox.CaretIndex = DestinationBox.Text.Length;
    }

    /// <summary>表示窓をこれより狭くしない（相手の番号や音声の様子が読めなくなる）。足りなければ、ボタンを表示窓の下に回す。</summary>
    private const double MinDisplayWidth = 260;

    /// <summary>
    /// 操作のボタン（発信〜テスト音声）を、幅が足りれば表示窓の右に、足りなければ表示窓の下に並べる（2026-12-21）。
    /// 持ち主の画面（広い窓）では右に並べて高さを詰め、1240 幅の窓でアドレス帳を出しているときなどは、前のように下に並べる。
    /// </summary>
    private void OnDisplayRowSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        // この Grid の幅は、ボタンをどちらに置いても同じ（親の幅いっぱい）。
        var beside = e.NewSize.Width >= MinDisplayWidth + 6 + ActionButtons.Width;
        if (beside == (Grid.GetRow(ActionButtons) == 0)) return;

        Grid.SetRow(ActionButtons, beside ? 0 : 1);
        Grid.SetColumn(ActionButtons, beside ? 2 : 0);
        Grid.SetColumnSpan(ActionButtons, beside ? 1 : 3);
        ActionButtons.Margin = beside ? new Thickness(0) : new Thickness(-2, 2, 0, 0);
        ActionGap.Width = new GridLength(beside ? 6 : 0);
        ActionColumn.Width = new GridLength(beside ? ActionButtons.Width : 0);
    }

    private void OnBackspace(object sender, RoutedEventArgs e)
    {
        var text = DestinationBox.Text;
        if (text.Length > 0)
        {
            DestinationBox.Text = text.Substring(0, text.Length - 1);
            DestinationBox.CaretIndex = DestinationBox.Text.Length;
        }
    }

    /// <summary>
    /// エンジンの操作を、画面のスレッドでなく裏のスレッドで動かす。
    /// SIPSorcery は答えを待つ間スレッドを止めることがあり、エンジンの待ち合わせが画面のスレッドに戻ろうとして詰まることもあるため。
    /// </summary>
    private static Task OffUi(Func<Task> work) => Task.Run(work);

    private static Task<T> OffUi<T>(Func<Task<T>> work) => Task.Run(work);

    /// <summary>操作を動かし、失敗したらわけを下の帯に出す。</summary>
    private async void Run(string what, Func<Task> action)
    {
        try
        {
            await action();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            ShowError($"{what}ができなかった: {Reason(ex)}");
        }
        UpdateButtons();
    }

    // ---- 画面の読み直し ----

    private void RefreshAll()
    {
        var ringing = false;
        CheckDevice();
        if (_ticks % SurveyEvery == 0) Survey();
        // BLF の点滅は、0.4 秒ごとに点いたり消えたりする（読み直しは 0.2 秒ごと）。
        var blinkOn = _ticks++ / 2 % 2 == 0;
        foreach (var ext in _phones)
        {
            if (ext.Refresh(ToneName, blinkOn, NameOf) is { } newlyRinging)
            {
                // 着信。選んでいる電話機が空いていれば、鳴っている電話機と通話を前に出す。
                // 電話機の設定を直している途中なら、選ぶ電話機は替えない（2026-12-23 のレビュー。
                // 前は、入れかけの設定が、鳴った電話機の設定で上書きされた）。
                var kept = false;
                if (Selected is null || Selected.Lines.All(l => l.State == CallState.Idle) || ReferenceEquals(Selected, ext))
                {
                    kept = !ReferenceEquals(Selected, ext) && IsEditingPhone;
                    if (!kept)
                    {
                        PhoneList.SelectedItem = ext;
                    }
                    if (!ext.SelectedLine.IsConnected)
                    {
                        ext.SelectedLine = newlyRinging;
                    }
                }
                ShowInfo($"電話機 {ext.Number} に着信（{newlyRinging.Remote}）。"
                    + (kept ? "電話機の設定を直している途中なので、選ぶ電話機は替えていない。" : ""));
            }
            ringing |= ext.Lines.Any(l => l.State == CallState.RingingIn);
        }

        Title = ringing ? "着信 — Kodama" : "Kodama";
        UpdateRinger(ringing);
        RefreshTrace();
        // 通話が終わった（または電話機を外した）ら、テスト音声も止める。
        if (_testLine is { } test && (!test.IsConnected || !_phones.Any(x => x.Lines.Contains(test))))
        {
            StopTestVoice($"通話が終わったので、テスト音声を止めた（{test.Model.Number} の{test.Title}）。");
        }
        ApplyAudioPorts();
        UpdateCallTones();
        MicMeter.Value = _device is null ? 0 : Math.Max(0, 60 + _device.MicLevelDb);
        UpdateButtons();
    }

    /// <summary>聞こえた音の高さを、どの電話機の音か（保留音か）にする。</summary>
    private string ToneName(int? hz)
    {
        if (hz is null)
        {
            return "音なし";
        }
        if (hz == Tones.HoldHz)
        {
            return $"保留音（{hz} Hz）";
        }
        var who = _phones.FirstOrDefault(x => x.Model.ToneHz == hz);
        return who is null ? $"{hz} Hz" : $"電話機 {who.Number} の音（{hz} Hz）";
    }

    private void UpdateButtons()
    {
        var line = SelectedLine;
        var state = line?.Model.State;
        var ext = Selected;
        DialButton.IsEnabled = ext is not null && ext.Lines.Any(CanDialOn);
        AnswerButton.IsEnabled = ext is not null && ext.Lines.Any(l => l.Model.State == CallState.RingingIn);
        HangupButton.IsEnabled = state is not null and not CallState.Idle;
        HoldButton.IsEnabled = state is CallState.InCall or CallState.Holding or CallState.Held;
        HoldButton.Content = state == CallState.Holding ? "解除" : "保留";
        TransferButton.IsEnabled = HoldButton.IsEnabled;
        AttendedButton.IsEnabled = ext is not null && HeldPartner(ext) is not null;
        RemoveButton.IsEnabled = ext is not null;
        UpdateAddressButtons();
        TestVoiceButton.IsEnabled = !_makingTestVoice && (_testLine is not null || line is { IsConnected: true });
        TestVoiceButton.Content = _makingTestVoice ? "作っています…" : _testLine is null ? "テスト音声" : "テスト音声を止める";
        if (_testLine is null)
        {
            TestVoiceButton.ClearValue(BackgroundProperty);
        }
        else
        {
            TestVoiceButton.Background = TestVoiceOn;
        }
        KeyHint.Text = line is { IsConnected: true }
            ? "通話中なので、押すと DTMF を送ります。"
            : "押すと、発信先の欄に入ります。";
    }

    // ---- 記録 ----

    private void AddEvent(PhoneEvent e)
    {
        _events.Add(e);
        while (_events.Count > MaxShownEvents)
        {
            _events.RemoveAt(0);
        }
        EventList.ScrollIntoView(e);
    }

    /// <summary>SIP のやり取りの記録を、前に出したものの続きから足す。</summary>
    private void RefreshTrace()
    {
        var all = _engine.SipTrace;
        if (all.Count == 0 || ReferenceEquals(all[all.Count - 1], _lastTrace))
        {
            return;
        }
        var start = 0;
        if (_lastTrace is not null)
        {
            for (var i = all.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(all[i], _lastTrace))
                {
                    start = i + 1;
                    break;
                }
            }
        }
        for (var i = start; i < all.Count; i++)
        {
            _trace.Add(all[i]);
        }
        while (_trace.Count > MaxShownTrace)
        {
            _trace.RemoveAt(0);
        }
        _lastTrace = all[all.Count - 1];
        if (TraceList.SelectedItem is null)
        {
            TraceList.ScrollIntoView(_lastTrace);
        }
    }

    private void OnTraceSelected(object sender, SelectionChangedEventArgs e) =>
        TraceText.Text = (TraceList.SelectedItem as SipTraceEntry)?.Message ?? "";

    // ---- 下の帯 ----

    /// <summary>
    /// 例外のわけを 1 行にする。.NET Framework の ArgumentException は、文のあとに改行と「パラメーター名: …」を付けるので、それを外す。
    /// </summary>
    private static string Reason(Exception ex)
    {
        var text = ex.Message;
        var newline = text.IndexOfAny(new[] { '\r', '\n' });
        return newline < 0 ? text : text.Substring(0, newline);
    }

    private static readonly Brush TestVoiceOn = new SolidColorBrush(Color.FromRgb(0xCF, 0xE3, 0xFF));

    private static readonly Brush ErrorBrush = new SolidColorBrush(Color.FromRgb(0xB4, 0x23, 0x18));

    private void ShowInfo(string text)
    {
        StatusText.Foreground = (Brush)FindResource("Ink");
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";
    }

    private void ShowError(string text)
    {
        StatusText.Foreground = ErrorBrush;
        StatusText.Text = $"{DateTime.Now:HH:mm:ss}  {text}";
    }

    // ---- 終わり ----

    protected override async void OnClosing(CancelEventArgs e)
    {
        if (_closed)
        {
            base.OnClosing(e);
            return;
        }
        // Asterisk の設定のタブで、保存していない直しがあれば、捨ててよいかを先に尋ねる。
        if (!ConfirmDiscardConfig("閉じます"))
        {
            e.Cancel = true;
            return;
        }
        // 通話を切り、SIP サーバーの登録を取り消してから閉じる。
        e.Cancel = true;
        _timer.Stop();
        _ringer.Dispose();
        _tonePlayer.Dispose();
        DisposeTerminal();
        DisposeAi();
        DisposeConfig();
        IsEnabled = false;
        ShowInfo("片付けています…");
        try
        {
            var engine = _engine;
            await OffUi(() => engine.DisposeAsync().AsTask()).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (TimeoutException)
        {
            // 片付けが終わらなくても、閉じる。
        }
        _device?.Dispose();
        _device = null;
        _closed = true;
        Close();
    }
}
