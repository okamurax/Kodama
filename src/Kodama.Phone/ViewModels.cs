using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using Kodama.Core;
using Kodama.Core.Audio;

namespace Kodama.Phone;

/// <summary>画面に出す値の入れ物の土台。値が変わったら画面に知らせる。</summary>
public abstract class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>ほかの値から計算する値が変わったことを、画面に知らせる。</summary>
    protected void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>状態を、画面の言葉と色にする。</summary>
public static class StateLook
{
    public static string Text(CallState state) => state switch
    {
        CallState.Idle => "待ち受け",
        CallState.Dialing => "発信中",
        CallState.RingingOut => "呼び出し中",
        CallState.RingingIn => "着信",
        CallState.InCall => "通話中",
        CallState.Holding => "保留中",
        CallState.Held => "相手が保留",
        _ => state.ToString(),
    };

    public static Brush Fill(CallState state) => state switch
    {
        CallState.Idle => Brushes_.Idle,
        CallState.Dialing or CallState.RingingOut => Brushes_.Calling,
        CallState.RingingIn => Brushes_.Ringing,
        CallState.InCall => Brushes_.Talking,
        CallState.Holding => Brushes_.Holding,
        CallState.Held => Brushes_.Held,
        _ => Brushes_.Idle,
    };

    public static string Registration(RegistrationState state, string? error) => state switch
    {
        RegistrationState.None => "SIP サーバーなし（直接つなぐ）",
        RegistrationState.Registering => "SIP サーバーに登録中…",
        RegistrationState.Registered => "SIP サーバーに登録済み",
        RegistrationState.Failed => "登録できない: " + error,
        _ => state.ToString(),
    };

    public static Brush RegistrationBrush(RegistrationState state) => state switch
    {
        RegistrationState.Registered => Brushes_.Talking,
        RegistrationState.Registering => Brushes_.Calling,
        RegistrationState.Failed => Brushes_.Error,
        _ => Brushes_.Muted,
    };

    /// <summary>
    /// BLF キーのランプの色。ビジネスフォンと同じく、空きは消灯、使用中は点灯（赤）、呼び出し中は点滅（赤）。
    /// 購読できていないときは灰色。blinkOn は、点滅の「点いている」側か。
    /// </summary>
    public static Brush Lamp(BlfState state, bool blinkOn) => state switch
    {
        BlfState.InUse => Brushes_.LampOn,
        BlfState.Ringing => blinkOn ? Brushes_.LampOn : Brushes_.LampOff,
        BlfState.Idle => Brushes_.LampOff,
        _ => Brushes_.LampUnknown,
    };

    /// <summary>「sip:102@127.0.0.1:5060」を「102@127.0.0.1:5060」にする（画面では sip: は要らない）。</summary>
    public static string Party(string? uri) =>
        uri is null ? "" : uri.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) ? uri.Substring(4) : uri;

    private static class Brushes_
    {
        public static readonly Brush Idle = Freeze("#E6E8EC");
        public static readonly Brush Calling = Freeze("#BFD4FF");
        public static readonly Brush Ringing = Freeze("#FFC46B");
        public static readonly Brush Talking = Freeze("#9FE0B0");
        public static readonly Brush Holding = Freeze("#FFE38A");
        public static readonly Brush Held = Freeze("#D9C8FF");
        public static readonly Brush Error = Freeze("#F5A3A3");
        public static readonly Brush Muted = Freeze("#C9CDD4");
        public static readonly Brush LampOn = Freeze("#E5484D");
        public static readonly Brush LampOff = Freeze("#F4F5F7");
        public static readonly Brush LampUnknown = Freeze("#B8BEC6");

        private static Brush Freeze(string color)
        {
            var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
            brush.Freeze();
            return brush;
        }
    }
}

/// <summary>画面の電話機 1 台。</summary>
public sealed class PhoneItem : Observable
{
    private string _registrationText = "";
    private Brush _registrationBrush = Brushes.Transparent;
    private string _summary = "";
    private Brush _summaryBrush = Brushes.Transparent;
    private LineItem _selectedLine;

    public PhoneItem(Core.Phone model)
    {
        Model = model;
        Lines = new ObservableCollection<LineItem>(model.Lines.Select(l => new LineItem(l)));
        _selectedLine = Lines[0];
        _selectedLine.IsSelected = true;
    }

    /// <summary>BLF キー（足した順）。</summary>
    public ObservableCollection<BlfItem> BlfKeys { get; } = new();

    /// <summary>BLF キーを足せるか（BLF は SIP サーバーが知らせるので、登録する電話機だけ）。</summary>
    public bool CanUseBlf => Model.Account is not null;

    /// <summary>BLF の欄に出す案内。</summary>
    public string BlfHint => CanUseBlf
        ? "見張る番号（内線番号やパーク保留の置き場）を足すと、ランプで様子が分かる。押すとかける。右クリックで外す。"
        : "BLF は、SIP サーバーに登録した電話機で使えます。";

    public Core.Phone Model { get; }
    public string Number => Model.Number;
    public string Uri => StateLook.Party(Model.Uri);
    public string Tone => $"識別トーン {Model.ToneHz} Hz";
    public string AccountText => Model.Account is null ? "" : Model.Account.ToString();

    /// <summary>
    /// SIP サーバーのアカウント（サーバー・ユーザー・パスワード）。パスワードも隠さず出す（2026-12-21 持ち主の判断:
    /// 試験と設定に使う道具なので、何かあったときに目で確かめられるように）。登録しない電話機なら空。
    /// </summary>
    public string AccountDetail => Model.Account is not { } a ? "" : $"SIP サーバー {a.Server}　ユーザー {a.User}　パスワード {a.Password}";

    /// <summary>一覧に出すパスワード（登録しない電話機なら空）。</summary>
    public string PasswordText => Model.Account is not { } a ? "" : "パスワード " + a.Password;
    public ObservableCollection<LineItem> Lines { get; }

    public string RegistrationText { get => _registrationText; private set => Set(ref _registrationText, value); }
    public Brush RegistrationBrush { get => _registrationBrush; private set => Set(ref _registrationBrush, value); }

    /// <summary>一覧に出す、いちばん目立たせたい通話の状態（着信 → 通話 → 保留 → …の順）。</summary>
    public string Summary { get => _summary; private set => Set(ref _summary, value); }
    public Brush SummaryBrush { get => _summaryBrush; private set => Set(ref _summaryBrush, value); }

    /// <summary>操作の対象にしている通話。</summary>
    public LineItem SelectedLine
    {
        get => _selectedLine;
        set
        {
            if (ReferenceEquals(_selectedLine, value))
            {
                return;
            }
            _selectedLine.IsSelected = false;
            value.IsSelected = true;
            Set(ref _selectedLine, value);
        }
    }

    /// <summary>
    /// エンジンの今の様子を読み直す（画面のスレッドから呼ぶ）。
    /// 新しく鳴り始めた通話があれば、それを返す。
    /// </summary>
    public LineItem? Refresh(Func<int?, string> toneName, bool blinkOn, Func<string?, string?>? nameOf = null)
    {
        LineItem? newlyRinging = null;
        foreach (var line in Lines)
        {
            if (line.Refresh(toneName, nameOf))
            {
                newlyRinging ??= line;
            }
        }
        RefreshBlf(blinkOn);
        RegistrationText = StateLook.Registration(Model.Registration, Model.RegistrationError);
        RegistrationBrush = StateLook.RegistrationBrush(Model.Registration);

        var top = Lines.OrderBy(l => Priority(l.State)).First();
        var busy = Lines.Count(l => l.State != CallState.Idle);
        Summary = busy > 1 ? $"{StateLook.Text(top.State)} ほか {busy - 1}" : StateLook.Text(top.State);
        SummaryBrush = StateLook.Fill(top.State);
        return newlyRinging;
    }

    /// <summary>BLF キーの並びをエンジンに合わせ、ランプを読み直す。</summary>
    private void RefreshBlf(bool blinkOn)
    {
        var keys = Model.BlfKeys;
        for (var i = BlfKeys.Count - 1; i >= 0; i--)
        {
            if (!keys.Contains(BlfKeys[i].Model))
            {
                BlfKeys.RemoveAt(i);
            }
        }
        foreach (var key in keys)
        {
            if (!BlfKeys.Any(b => ReferenceEquals(b.Model, key)))
            {
                BlfKeys.Add(new BlfItem(key));
            }
        }
        foreach (var item in BlfKeys)
        {
            item.Refresh(blinkOn);
        }
    }

    private static int Priority(CallState state) => state switch
    {
        CallState.RingingIn => 0,
        CallState.InCall => 1,
        CallState.Held => 2,
        CallState.Holding => 3,
        CallState.RingingOut => 4,
        CallState.Dialing => 5,
        _ => 9,
    };
}

/// <summary>画面の BLF キー 1 つ。</summary>
public sealed class BlfItem : Observable
{
    private BlfState _state = BlfState.Unknown;
    private string _stateText = BlfKey.Text(BlfState.Unknown);
    private Brush _lamp = StateLook.Lamp(BlfState.Unknown, true);
    private string _toolTip = "";

    public BlfItem(BlfKey model)
    {
        Model = model;
        Refresh(true);
    }

    public BlfKey Model { get; }
    public string Target => Model.Target;
    public BlfState State { get => _state; private set => Set(ref _state, value); }
    public string StateText { get => _stateText; private set => Set(ref _stateText, value); }
    public Brush Lamp { get => _lamp; private set => Set(ref _lamp, value); }
    public string ToolTip { get => _toolTip; private set => Set(ref _toolTip, value); }

    public void Refresh(bool blinkOn)
    {
        var state = Model.State;
        State = state;
        StateText = BlfKey.Text(state);
        Lamp = StateLook.Lamp(state, blinkOn);
        ToolTip = state == BlfState.Unknown && Model.Error is { } error
            ? $"{Target} の様子を購読できていない: {error}"
            : $"{Target}: {StateText}。押すと {Target} にかける（右クリックで外す）";
    }
}

/// <summary>画面の通話 1 つ。</summary>
public sealed class LineItem : Observable
{
    private CallState _state = CallState.Idle;
    private string _stateText = StateLook.Text(CallState.Idle);
    private Brush _stateBrush = StateLook.Fill(CallState.Idle);
    private string _remote = "";
    private string _endReason = "";
    private string _duration = "";
    private string _audio = "";
    private string _receivedDtmf = "";
    private bool _isSelected;
    private DateTime? _talkingSince;

    public LineItem(Line model)
    {
        Model = model;
    }

    public Line Model { get; }
    public string Title => $"通話 {Model.Index + 1}";

    public CallState State { get => _state; private set => Set(ref _state, value); }
    public string StateText { get => _stateText; private set => Set(ref _stateText, value); }
    public Brush StateBrush { get => _stateBrush; private set => Set(ref _stateBrush, value); }
    public string Remote { get => _remote; private set => Set(ref _remote, value); }
    public string EndReason { get => _endReason; private set => Set(ref _endReason, value); }

    /// <summary>通話が始まってからの時間（mm:ss）。通話していなければ空。</summary>
    public string Duration { get => _duration; private set => Set(ref _duration, value); }

    /// <summary>音声の様子を 1 行にしたもの。</summary>
    public string Audio { get => _audio; private set => Set(ref _audio, value); }

    /// <summary>この通話が受けた DTMF（古い順）。</summary>
    public string ReceivedDtmf { get => _receivedDtmf; private set => Set(ref _receivedDtmf, value); }

    public bool IsSelected { get => _isSelected; set => Set(ref _isSelected, value); }

    public bool IsConnected => State is CallState.InCall or CallState.Holding or CallState.Held;

    /// <summary>
    /// エンジンの今の様子を読み直す。この通話が新しく鳴り始めたら true。
    /// nameOf は相手の URI から名前を引く（アドレス帳）。名前が分かれば「名前（相手）」と出す。
    /// </summary>
    public bool Refresh(Func<int?, string> toneName, Func<string?, string?>? nameOf = null)
    {
        var before = State;
        var state = Model.State;
        State = state;
        StateText = StateLook.Text(state);
        StateBrush = StateLook.Fill(state);
        var party = StateLook.Party(Model.RemoteParty);
        var name = party.Length == 0 ? null : nameOf?.Invoke(Model.RemoteParty);
        Remote = name is null ? party : $"{name}（{party}）";
        EndReason = Model.LastEndReason ?? "";

        var connected = state is CallState.InCall or CallState.Holding or CallState.Held;
        if (connected && _talkingSince is null)
        {
            _talkingSince = DateTime.Now;
        }
        else if (!connected)
        {
            _talkingSince = null;
        }
        Duration = _talkingSince is { } since ? FormatDuration(DateTime.Now - since) : "";
        Audio = Describe(Model.Audio, toneName);
        ReceivedDtmf = Model.ReceivedDtmf;
        return state == CallState.RingingIn && before != CallState.RingingIn;
    }

    /// <summary>通話の長さ（1 時間までは「分:秒」、越えたら「時:分:秒」）。</summary>
    private static string FormatDuration(TimeSpan length) =>
        length.TotalHours < 1 ? length.ToString(@"mm\:ss") : $"{(int)length.TotalHours}:{length:mm\\:ss}";

    private static string Describe(AudioStatus? audio, Func<int?, string> toneName)
    {
        if (audio is null)
        {
            return "";
        }
        var heard = audio.HeardToneHz is null ? "音なし" : toneName(audio.HeardToneHz);
        return $"聞こえる音: {heard}（{audio.HeardLevelDb:0} dB）　受けた {audio.PacketsReceived}・抜け {audio.PacketsLost}・ジッタ {audio.JitterMs:0.0} ms";
    }
}
