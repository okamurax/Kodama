using System.Net;
using System.Net.Sockets;
using System.Windows;
using System.Windows.Controls;
using Kodama.Core;
using Kodama.Core.Audio;

namespace Kodama.Phone;

/// <summary>
/// 動いている間に変わるもの（この PC の IP アドレス・マイクとスピーカー）を見張る（2026-12-23 のレビュー。
/// 前は起動したときに 1 回調べるだけで、アドレスが変わっても、ヘッドセットが抜けても気づかなかった）。
/// </summary>
public partial class MainWindow
{
    /// <summary>何回の読み直し（0.2 秒ごと）に 1 回調べるか。</summary>
    private const int SurveyEvery = 10;

    private bool _surveying;

    /// <summary>この PC の IP アドレスと音声の機器を調べ直し、変わっていれば合わせる。調べるのは裏のスレッド。</summary>
    private async void Survey()
    {
        if (_surveying) return;
        _surveying = true;
        try
        {
            var (addresses, mics, speakers) = await Task.Run(() =>
                (LocalAddresses(), TryList(SoundDevice.Microphones), TryList(SoundDevice.Speakers)));
            if (_closed || !_timer.IsEnabled) return;
            if (mics is not null && speakers is not null) ApplyDevices(mics, speakers);
            if (addresses is not null) await ApplyAddresses(addresses);
        }
        finally
        {
            _surveying = false;
        }
    }

    /// <summary>機器の一覧。数えている間に抜き差しされたなど、調べられなければ null（次にまた調べる）。</summary>
    private static IReadOnlyList<(int Number, string Name)>? TryList(Func<IReadOnlyList<(int Number, string Name)>> list)
    {
        try
        {
            return list();
        }
        catch (Exception)
        {
            return null;
        }
    }

    // ---- 待ち受けるアドレス ----

    private BindWatch _bindWatch;
    private IReadOnlyList<IPAddress> _addresses = Array.Empty<IPAddress>();

    /// <summary>待ち受けるアドレスを変えてよいか尋ねている（この間に、こちらで足し直さない）。</summary>
    private bool _askingBind;

    /// <summary>アドレスが戻ったのに足し直せないでいることを、もう知らせたか。</summary>
    private bool _returnDelayShown;

    private async Task ApplyAddresses(IReadOnlyList<IPAddress> addresses)
    {
        if (_rebinding) return;
        var newlyLost = _bindWatch.Update(addresses);
        _addresses = addresses;
        FillBindAddresses();
        if (newlyLost)
        {
            _returnDelayShown = false;
            ShowError($"待ち受けるアドレス {_bindWatch.Current} が、この PC から無くなった（発着信できない）。"
                + "戻れば、電話機を自動で足し直す。アドレスが変わったのなら、上の「待ち受けるアドレス」で選び直してください。");
        }
        if (!_bindWatch.ShouldReturn || _askingBind || _replacingPhone) return;

        var address = _bindWatch.Wanted;
        var busy = _outgoing.Count > 0 || _phones.Any(p => p.Lines.Any(l => l.Model.State != CallState.Idle));
        if (busy)
        {
            if (!_returnDelayShown) ShowInfo($"待ち受けるアドレス {address} が戻った。通話が終わったら、電話機を足し直す。");
            _returnDelayShown = true;
            return;
        }
        if (!CanListen(address)) return;   // 付いたばかりで、まだ使えない。次に調べたときにやり直す。
        _returnDelayShown = false;
        await Rebind(address, $"待ち受けるアドレス {address} が戻ったので、待ち受け直した");
    }

    /// <summary>このアドレスでポートを開けるか。電話機を外してから「開けない」とならないように、先に確かめる。</summary>
    private static bool CanListen(IPAddress address)
    {
        try
        {
            using var socket = new UdpClient(new IPEndPoint(address, 0));
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }

    // ---- マイクとスピーカー ----

    /// <summary>使う人が選んだ機器の名前（null は既定の機器）。抜けている間は既定の機器を使い、つながったら戻す。</summary>
    private string? _wantedMic;
    private string? _wantedSpeaker;

    /// <summary>機器を開けなくなって、マイクとスピーカーを使うのをやめた。使える機器がつながったら、また使う。</summary>
    private bool _resumeVoice;

    /// <summary>最近、機器を開き直した時刻（すぐまた止まる機器を、いつまでも開き直さないように数える）。</summary>
    private readonly Queue<TimeSpan> _reopened = new();
    private const int MaxReopens = 3;
    private static readonly TimeSpan ReopenWindow = TimeSpan.FromSeconds(60);

    /// <summary>機器の一覧が変わっていたら、欄を作り直す。使っている機器が変わったら、開き直す。</summary>
    private void ApplyDevices(IReadOnlyList<(int Number, string Name)> mics, IReadOnlyList<(int Number, string Name)> speakers)
    {
        if (MicBox.IsDropDownOpen || SpeakerBox.IsDropDownOpen) return;
        if (SameItems(MicBox, mics) && SameItems(SpeakerBox, speakers)) return;

        var changes = RefillDevices(mics, speakers);
        if (_device is not null)
        {
            if (changes.Length > 0) ReopenDevice(changes);
        }
        else if (_resumeVoice)
        {
            VoiceBox.IsChecked = true;   // OnVoiceChanged が機器を開く（開けなければ印を外す）
            if (_device is not null) ShowInfo("音声の機器がつながったので、マイクとスピーカーをまた使う。");
            else _resumeVoice = true;
        }
        else if (changes.Length > 0)
        {
            ShowInfo(changes);
        }
    }

    /// <summary>使っている機器が止まっていたら（抜けたなど）、一覧を読み直して開き直す。</summary>
    private void CheckDevice()
    {
        if (_device?.Problem is not { } problem) return;
        var mics = TryList(SoundDevice.Microphones);
        var speakers = TryList(SoundDevice.Speakers);
        var changes = mics is null || speakers is null ? "" : RefillDevices(mics, speakers);
        ReopenDevice(changes.Length > 0 ? changes : $"{problem}ので、開き直した。");
    }

    private void ReopenDevice(string message)
    {
        var now = _clock.Elapsed;
        while (_reopened.Count > 0 && now - _reopened.Peek() > ReopenWindow) _reopened.Dequeue();
        StopDevice();
        if (_reopened.Count >= MaxReopens)
        {
            _reopened.Clear();
            VoiceBox.IsChecked = false;
            _resumeVoice = true;
            ShowError("音声の機器が何度も止まるので、マイクとスピーカーを使うのをやめた（識別トーンを送る）。機器を確かめて、印を付け直してください。");
            return;
        }
        _reopened.Enqueue(now);
        if (StartDevice()) ShowError(message);
        else _resumeVoice = true;   // わけは StartDevice が出している
    }

    /// <summary>
    /// 機器の欄を今の一覧で作り直す。選んだ機器が無ければ既定の機器にし、つながったら戻す。
    /// 選んでいるものが変わったなら、知らせる文を返す（変わらなければ空）。
    /// </summary>
    private string RefillDevices(IReadOnlyList<(int Number, string Name)> mics, IReadOnlyList<(int Number, string Name)> speakers)
    {
        _fillingDevices = true;
        var messages = new List<string>();
        Refill(MicBox, mics, _wantedMic, messages);
        Refill(SpeakerBox, speakers, _wantedSpeaker, messages);
        _fillingDevices = false;
        UseSelectedSpeakerForTones(reopen: true);
        return string.Join(" ", messages.Distinct());
    }

    private static void Refill(ComboBox box, IReadOnlyList<(int Number, string Name)> devices, string? wanted, List<string> messages)
    {
        var before = SelectedDeviceName(box);
        box.Items.Clear();
        foreach (var (number, name) in devices)
        {
            box.Items.Add(new ComboBoxItem { Content = name, Tag = number });
        }
        var items = box.Items.Cast<ComboBoxItem>().ToList();
        box.SelectedItem = items.FirstOrDefault(i => wanted is not null && wanted.Equals(i.Content)) ?? items.FirstOrDefault();
        var after = SelectedDeviceName(box);
        if (before == after) return;
        messages.Add(after is null
            ? $"「{before}」が外れたので、既定の機器に切り替えた。つなぎ直せば元に戻す。"
            : $"「{after}」がつながったので、元に戻した。");
    }

    private static bool SameItems(ComboBox box, IReadOnlyList<(int Number, string Name)> devices) =>
        box.Items.Cast<ComboBoxItem>().Select(i => ((int)i.Tag, (string)i.Content)).SequenceEqual(devices);

    /// <summary>選んでいる機器の名前。既定の機器なら null。</summary>
    private static string? SelectedDeviceName(ComboBox box) =>
        box.SelectedItem is ComboBoxItem { Tag: int and not SoundDevice.DefaultDevice, Content: string name } ? name : null;

    /// <summary>着信音と呼出音も、選んだスピーカーで鳴らす。機器が変わったなら、鳴っている途中の音も鳴らし直す。</summary>
    private void UseSelectedSpeakerForTones(bool reopen)
    {
        var device = SpeakerBox.SelectedItem is ComboBoxItem { Tag: int s } ? s : SoundDevice.DefaultDevice;
        _ringer.Device = device;
        _tonePlayer.Device = device;
        _ringerFailed = false;
        if (!reopen) return;
        _ringer.Reopen();
        if (_callTone == CallTone.Ringback) _tonePlayer.Play(CallTones.Ringback(), loop: true);
    }
}
