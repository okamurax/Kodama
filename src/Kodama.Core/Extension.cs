using System.Net;
using Kodama.Core.Audio;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace Kodama.Core;

/// <summary>
/// 内線 1 台（電話機 1 台）。自分の SIP のポートを 1 つ持ち、発信・応答・切断ができる。
/// 今は回線 1 本（同時に 1 通話）。どのメソッドも、どのスレッドから呼んでもよい。
/// </summary>
public sealed class Extension : IAsyncDisposable
{
    /// <summary>内線番号に使える長さの上限。</summary>
    public const int MaxNumberLength = 32;

    private readonly PhoneEngine _engine;
    private readonly SIPTransport _transport;
    private readonly SIPUserAgent _ua;
    private readonly object _lock = new();
    private readonly object _dialLock = new();
    private readonly List<(Func<ExtensionState, bool> Match, TaskCompletionSource<ExtensionState> Tcs)> _waiters = new();

    private ExtensionState _state = ExtensionState.Idle;
    private SIPServerUserAgent? _pendingIncoming;
    private string? _currentCallId;

    /// <summary>
    /// 着信の呼び出し（180）を相手が確かめる（PRACK）のが済んだら終わる。相手が確かめない方式なら null。
    /// 済む前に応答すると、SIPSorcery が応答（200 OK）を送り損ねることがある（鳴った瞬間に出たとき）。
    /// </summary>
    private TaskCompletionSource? _prackDone;

    /// <summary>応答の前に、呼び出しの確認（PRACK）を待つ長さの上限（ミリ秒）。</summary>
    private const int PrackWaitMs = 1000;

    /// <summary>覚えておく INVITE の判断の数（再送に同じ答えを返すため）。</summary>
    private const int MaxRememberedInvites = 64;
    private readonly Dictionary<string, bool> _inviteDecisions = new(StringComparer.Ordinal);
    private readonly Queue<string> _inviteOrder = new();
    private string? _remoteParty;
    private string? _lastEndReason;
    private DialAttempt? _dial;
    private CallAudio? _audio;
    private int _toneHz;
    private Task _lastDial = Task.CompletedTask;

    /// <summary>発信 1 回ぶん。取り消しの頼みを、発信を進めている側へ伝える。</summary>
    private sealed class DialAttempt(SIPCallDescriptor descriptor)
    {
        /// <summary>この発信の中身。SIPUserAgent の知らせがどの発信のものかを、これで見分ける。</summary>
        public SIPCallDescriptor Descriptor { get; } = descriptor;
        public volatile bool CancelRequested;
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private int _disposed;

    /// <summary>内線番号。</summary>
    public string Number { get; }

    /// <summary>SIP を待ち受けている UDP のポート。</summary>
    public int Port { get; }

    /// <summary>この内線へ直接かけるときの URI（sip:番号@アドレス:ポート）。</summary>
    public string Uri { get; }

    /// <summary>今の（または最後の）通話の相手。まだ無ければ null。</summary>
    public string? RemoteParty
    {
        get { lock (_lock) { return _remoteParty; } }
    }

    /// <summary>最後の通話・発信・着信が終わったわけ。まだ無ければ null。</summary>
    public string? LastEndReason
    {
        get { lock (_lock) { return _lastEndReason; } }
    }

    /// <summary>
    /// この内線が通話で送る識別トーンの高さ（Hz）。Tones.Table のどれか。次の通話から効く。
    /// 相手の内線は、この高さの音が聞こえるかで、この内線の音が届いているかを確かめる。
    /// </summary>
    public int ToneHz
    {
        get { lock (_lock) { return _toneHz; } }
        set
        {
            if (!Tones.IsValid(value))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, "識別トーンに使える高さは " + string.Join("・", Tones.Table) + " Hz です。");
            }
            lock (_lock) { _toneHz = value; }
        }
    }

    /// <summary>今の（または最後の）通話の音声の様子。まだ通話していなければ null。</summary>
    public AudioStatus? Audio
    {
        get
        {
            CallAudio? audio;
            lock (_lock) { audio = _audio; }
            return audio?.Status;
        }
    }

    /// <summary>
    /// この高さの識別トーンが聞こえるまで待つ（hz が null なら、どのトーンも聞こえなくなるまで）。
    /// 時間切れなら TimeoutException。
    /// </summary>
    public async Task<AudioStatus?> WaitForToneAsync(int? hz, TimeSpan timeout, CancellationToken cancel = default)
    {
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        if (hz is { } wanted && !Tones.IsValid(wanted))
        {
            throw new ArgumentOutOfRangeException(
                nameof(hz), hz, "識別トーンに使える高さは " + string.Join("・", Tones.Table) + " Hz です。");
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var status = Audio;
            if (status?.HeardToneHz == hz)
            {
                return status;
            }
            if (clock.Elapsed >= timeout)
            {
                var heard = status?.HeardToneHz is { } h ? $"{h} Hz" : "なし";
                throw new TimeoutException(
                    $"内線 {Number} で {timeout.TotalSeconds:0.#} 秒待っても、" +
                    (hz is { } w ? $"{w} Hz のトーンが聞こえなかった" : "トーンが消えなかった") +
                    $"（今聞こえているトーン: {heard}、受けた RTP: {status?.PacketsReceived ?? 0}、送った音: {status?.FramesSent ?? 0}）。");
            }
            await Task.Delay(20, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>相手の内線の識別トーンが聞こえるまで待つ（相手の音が届いていることの確認）。</summary>
    public Task<AudioStatus?> WaitToHearAsync(Extension other, TimeSpan timeout, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(other);
        return WaitForToneAsync(other.ToneHz, timeout, cancel);
    }

    /// <summary>状態が変わるたびに呼ばれる（内線・前の状態・今の状態）。</summary>
    public event Action<Extension, ExtensionState, ExtensionState>? StateChanged;

    public ExtensionState State
    {
        get { lock (_lock) { return _state; } }
    }

    /// <summary>内線番号に使える字か（英数字と * # . _ + - を 1〜32 字）。</summary>
    public static bool IsValidNumber(string? number)
    {
        if (string.IsNullOrEmpty(number) || number.Length > MaxNumberLength)
        {
            return false;
        }
        foreach (var c in number)
        {
            var ok = c is (>= '0' and <= '9') or (>= 'A' and <= 'Z') or (>= 'a' and <= 'z')
                or '*' or '#' or '.' or '_' or '+' or '-';
            if (!ok)
            {
                return false;
            }
        }
        return true;
    }

    internal Extension(PhoneEngine engine, string number, int port, int toneHz)
    {
        _engine = engine;
        Number = number;
        _toneHz = toneHz;

        // 先にポートを取る（取れなければ、ここで例外になり、何も残らない）。
        var channel = new SIPUDPChannel(new IPEndPoint(engine.BindAddress, port));
        _transport = new SIPTransport();
        _transport.AddSIPChannel(channel);
        Port = channel.Port;
        Uri = $"sip:{number}@{new IPEndPoint(engine.BindAddress, Port)}";

        _transport.SIPRequestInTraceEvent += (_, remote, req) => _engine.Trace(Number, false, remote.ToString(), req.ToString());
        _transport.SIPRequestOutTraceEvent += (_, remote, req) => _engine.Trace(Number, true, remote.ToString(), req.ToString());
        _transport.SIPResponseInTraceEvent += (_, remote, resp) => _engine.Trace(Number, false, remote.ToString(), resp.ToString());
        _transport.SIPResponseOutTraceEvent += (_, remote, resp) =>
        {
            _engine.Trace(Number, true, remote.ToString(), resp.ToString());
            if (resp.Header.CSeqMethod == SIPMethodsEnum.PRACK)
            {
                // PRACK に返事をした = 呼び出しの確認が済んだ。
                TaskCompletionSource? done;
                lock (_lock) { done = resp.Header.CallId == _currentCallId ? _prackDone : null; }
                done?.TrySetResult();
            }
        };
        _transport.SIPTransportRequestReceived += RejectIfBusy;

        _ua = new SIPUserAgent(_transport, null);
        _ua.OnIncomingCall += OnIncomingCall;
        _ua.ClientCallTrying += (_, _) => _engine.Log(Number, "発信: 相手が受け付けた（100 Trying）");
        _ua.ClientCallRinging += (uac, resp) =>
        {
            if (IsCurrentDial(uac) && TryTransition(ExtensionState.RingingOut, ExtensionState.Dialing))
            {
                _engine.Log(Number, $"発信: 相手が鳴っている（{(int)resp.Status} {resp.ReasonPhrase}）");
            }
        };
        _ua.ClientCallAnswered += (uac, _) =>
        {
            // 取り消したのと行き違いで相手が出たときは、DialCore が切る。
            if (IsCurrentDial(uac) && TryTransition(ExtensionState.InCall, ExtensionState.Dialing, ExtensionState.RingingOut))
            {
                _engine.Log(Number, "発信: 相手が出た");
            }
        };
        _ua.ClientCallFailed += (uac, error, resp) =>
        {
            var reason = resp != null ? $"{(int)resp.Status} {resp.ReasonPhrase}" : error;
            if (IsCurrentDial(uac))
            {
                End($"発信がつながらなかった（{reason}）", ExtensionState.Dialing, ExtensionState.RingingOut);
            }
        };
        _ua.ServerCallCancelled += (_, _) =>
        {
            lock (_lock) { _pendingIncoming = null; }
            End("着信: 相手が出る前に切った", ExtensionState.RingingIn);
        };
        _ua.OnCallHungup += _ => End("相手が切った", ExtensionState.InCall);
    }

    /// <summary>
    /// 発信する。発信先は、同じエンジンの内線番号か SIP の URI。
    /// すぐ戻る。戻り値の Task は、相手が出たら true、つながらなければ false で終わる。
    /// 発信先が分からない・待ち受け中でないときは、発信せずに例外を出す。
    /// </summary>
    public Task<bool> Dial(string destination)
    {
        ThrowIfDisposed();
        var uri = _engine.ResolveDestination(destination, this);

        var attempt = new DialAttempt(new SIPCallDescriptor(
            Number, null, uri, $"<{Uri}>", $"<{uri}>", null, null, null,
            SIPCallDirection.Out, "application/sdp", null, null));
        Task previous;
        Task<bool> result;
        // 状態の切り替えと、発信の順番の登録を、ひとまとめにする（同時に呼ばれても 1 回だけ始まる）。
        lock (_dialLock)
        {
            lock (_lock)
            {
                if (_state != ExtensionState.Idle)
                {
                    throw new InvalidOperationException($"内線 {Number} は待ち受け中ではないので発信できません（今は {_state}）。");
                }
                _remoteParty = uri;
                _lastEndReason = null;
                _currentCallId = null;
                _dial = attempt;
            }
            if (!TryTransition(ExtensionState.Dialing, ExtensionState.Idle))
            {
                throw new InvalidOperationException($"内線 {Number} は待ち受け中ではないので発信できません。");
            }
            previous = _lastDial;
            result = DialCore(uri, attempt, previous);
            _lastDial = result;
        }
        _engine.Log(Number, $"発信: {uri}");
        return result;
    }

    private async Task<bool> DialCore(string uri, DialAttempt attempt, Task previous)
    {
        // 呼んだ側をすぐ返す。
        await Task.Yield();
        try
        {
            // 前の発信の後始末（取り消しなど）が終わるのを待つ。SIPUserAgent は発信を重ねられない。
            try
            {
                await previous.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
            if (attempt.CancelRequested)
            {
                return false;
            }

            if (_ua.IsCallActive)
            {
                // こちらは待ち受けから発信を始めたのに、SIPUserAgent には前の通話が残っている。片付けてから発信する。
                _engine.Log(Number, "発信: SIPUserAgent に残っていた前の通話を片付けた");
                try
                {
                    _ua.Hangup();
                }
                catch (Exception)
                {
                }
            }
            var audio = CreateAudio();
            var call = _ua.Call(attempt.Descriptor, audio.Session);

            // 取り消しを頼まれたら、効くまで繰り返す。
            // SIPUserAgent.Cancel は、発信の準備が済む前に呼ぶと失敗する（例外を出す）ので、済むのを待って呼び直す。
            while (!call.IsCompleted)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return false;
                }
                if (!attempt.CancelRequested)
                {
                    await Task.WhenAny(call, attempt.Cancelled.Task).ConfigureAwait(false);
                    continue;
                }

                var sent = false;
                try
                {
                    _ua.Cancel();
                    sent = true;
                }
                catch (Exception)
                {
                }
                await Task.WhenAny(call, Task.Delay(sent ? 1000 : 20)).ConfigureAwait(false);
            }

            var ok = await call.ConfigureAwait(false);
            if (ok && attempt.CancelRequested)
            {
                // 取り消したのと行き違いで相手が出た。通話は要らないので切る。
                _engine.Log(Number, "発信: 取り消したあとで相手が出たので切る");
                _ua.Hangup();
                audio.Stop();
                return false;
            }
            if (!ok)
            {
                audio.Stop();
                End(attempt, "発信がつながらなかった");
            }
            return ok;
        }
        catch (Exception ex)
        {
            End(attempt, $"発信で失敗した（{ex.Message}）");
            return false;
        }
    }

    /// <summary>
    /// SIPUserAgent の知らせが、今の発信のものか。
    /// 取り消した前の発信の知らせ（487 など）は、次の発信を始めたあとに届くことがある。それで次の発信を終わらせない。
    /// </summary>
    private bool IsCurrentDial(ISIPClientUserAgent? uac)
    {
        var descriptor = uac?.CallDescriptor;
        lock (_lock) { return _dial != null && ReferenceEquals(_dial.Descriptor, descriptor); }
    }

    /// <summary>この発信がまだ今の発信なら、待ち受けに戻す。</summary>
    private void End(DialAttempt attempt, string reason)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(_dial, attempt))
            {
                return;
            }
        }
        End(reason, ExtensionState.Dialing, ExtensionState.RingingOut);
    }

    /// <summary>鳴っている着信に出る。出られる着信が無ければ例外を出す。</summary>
    public async Task AnswerAsync()
    {
        ThrowIfDisposed();
        SIPServerUserAgent? uas;
        TaskCompletionSource? prackDone;
        lock (_lock)
        {
            uas = _pendingIncoming;
            if (_state != ExtensionState.RingingIn || uas == null)
            {
                throw new InvalidOperationException($"内線 {Number} に、出られる着信がありません（今は {_state}）。");
            }
            _pendingIncoming = null;
            prackDone = _prackDone;
        }

        // 呼び出しの確認が済むのを待ってから出る（ふつうは一瞬。相手が確かめてこなければ、待つのをやめて出る）。
        if (prackDone != null)
        {
            await Task.WhenAny(prackDone.Task, Task.Delay(PrackWaitMs)).ConfigureAwait(false);
        }

        bool ok;
        var audio = CreateAudio();
        try
        {
            ok = await _ua.Answer(uas, audio.Session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            audio.Stop();
            End($"着信に出られなかった（{ex.Message}）", ExtensionState.RingingIn);
            return;
        }

        if (!ok)
        {
            audio.Stop();
            End("着信に出られなかった", ExtensionState.RingingIn);
        }
        else if (TryTransition(ExtensionState.InCall, ExtensionState.RingingIn))
        {
            _engine.Log(Number, "着信に出た");
        }
        else
        {
            // 出るのと行き違いで終わっていた。
            _ua.Hangup();
            audio.Stop();
        }
    }

    /// <summary>
    /// 切る。通話中なら切断、発信中なら取り消し、着信中なら断る（話し中で返す）。待ち受け中なら何もしない。
    /// </summary>
    public Task HangupAsync()
    {
        ThrowIfDisposed();
        HangupCore();
        return Task.CompletedTask;
    }

    private void HangupCore()
    {
        // 先にわけを記録して状態を戻す（SIPSorcery は、自分で切ったときも OnCallHungup などを呼ぶ）。
        // 状態を変えられた呼び出しだけが SIP を送るので、同時に呼ばれても 1 回だけ切る。
        if (End("自分で切った", ExtensionState.InCall))
        {
            _ua.Hangup();
        }
        else if (!CancelDial() && End("着信を断った", ExtensionState.RingingIn))
        {
            SIPServerUserAgent? uas;
            lock (_lock)
            {
                uas = _pendingIncoming;
                _pendingIncoming = null;
            }
            uas?.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
        }
    }

    /// <summary>発信中なら、待ち受けに戻して、発信を進めている側に取り消しを頼む。</summary>
    private bool CancelDial()
    {
        DialAttempt? attempt;
        lock (_lock)
        {
            if (_state is not (ExtensionState.Dialing or ExtensionState.RingingOut))
            {
                return false;
            }
            attempt = _dial;
        }
        if (!End("発信を取り消した", ExtensionState.Dialing, ExtensionState.RingingOut))
        {
            return false;
        }
        if (attempt != null)
        {
            attempt.CancelRequested = true;
            attempt.Cancelled.TrySetResult();
        }
        return true;
    }

    /// <summary>
    /// 状態が条件に合うまで待つ（もう合っていればすぐ戻る）。時間切れなら TimeoutException。
    /// </summary>
    public async Task<ExtensionState> WaitForStateAsync(
        Func<ExtensionState, bool> match, TimeSpan timeout, CancellationToken cancel = default)
    {
        ArgumentNullException.ThrowIfNull(match);
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }

        TaskCompletionSource<ExtensionState> tcs;
        lock (_lock)
        {
            if (match(_state))
            {
                return _state;
            }
            tcs = new TaskCompletionSource<ExtensionState>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, tcs));
        }

        try
        {
            return await tcs.Task.WaitAsync(timeout, cancel).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"内線 {Number} が {timeout.TotalSeconds:0.#} 秒待っても望む状態にならなかった（今は {State}）。");
        }
        finally
        {
            lock (_lock) { _waiters.RemoveAll(w => w.Tcs == tcs); }
        }
    }

    /// <summary>状態がこれになるまで待つ。</summary>
    public Task<ExtensionState> WaitForStateAsync(
        ExtensionState state, TimeSpan timeout, CancellationToken cancel = default) =>
        WaitForStateAsync(s => s == state, timeout, cancel);

    /// <summary>
    /// 新しい INVITE を受けるか（true）、話し中で断るか（false）を、Call-ID ごとに 1 回だけ決める。
    /// 同じ INVITE は、SIPUserAgent の知らせ（OnIncomingCall）と、トランスポートの知らせ（RejectIfBusy）の
    /// 両方に届く。別々のときの状態で別々に決めると、断ったのに受けることがあるので、先に見たほうの決めたとおりにする。
    /// </summary>
    private bool DecideInvite(string callId)
    {
        lock (_lock)
        {
            if (_inviteDecisions.TryGetValue(callId, out var decided))
            {
                return decided;
            }
            var accept = _state == ExtensionState.Idle && Volatile.Read(ref _disposed) == 0;
            RememberInvite(callId, accept);
            return accept;
        }
    }

    private void RememberInvite(string callId, bool accept)
    {
        lock (_lock)
        {
            if (!_inviteDecisions.ContainsKey(callId))
            {
                _inviteOrder.Enqueue(callId);
                while (_inviteOrder.Count > MaxRememberedInvites)
                {
                    _inviteDecisions.Remove(_inviteOrder.Dequeue());
                }
            }
            _inviteDecisions[callId] = accept;
        }
    }

    private void OnIncomingCall(SIPUserAgent ua, SIPRequest invite)
    {
        var from = invite.Header.From?.FromURI?.ToString() ?? "(不明)";
        var callId = invite.Header.CallId ?? "";

        if (!DecideInvite(callId))
        {
            // 話し中。486 は RejectIfBusy が返す（ここでは何もしない）。
            return;
        }

        // 受けると決めたあとで、自分で発信を始めていたら、断る。
        // 相手が「呼び出しを確かめる（100rel）」と言っているか。
        var reliable = invite.ToString().Contains("100rel", StringComparison.OrdinalIgnoreCase) && ua.PrackSupported;
        bool idle;
        lock (_lock)
        {
            idle = _state == ExtensionState.Idle;
            if (idle)
            {
                _currentCallId = callId;
                _prackDone = reliable
                    ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
                    : null;
            }
        }
        if (!idle)
        {
            RememberInvite(callId, false);
            _ = SendBusyAsync(invite, from);
            return;
        }

        SIPServerUserAgent uas;
        try
        {
            uas = ua.AcceptCall(invite);
        }
        catch (Exception ex)
        {
            lock (_lock) { _currentCallId = null; }
            _engine.Log(Number, $"着信: {from}（受けられなかった: {ex.Message}）");
            return;
        }

        lock (_lock)
        {
            if (_state != ExtensionState.Idle)
            {
                // 受ける準備の間に、自分で発信を始めていた。
                uas.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
                return;
            }
            _pendingIncoming = uas;
            _remoteParty = from;
            _lastEndReason = null;
        }
        if (!TryTransition(ExtensionState.RingingIn, ExtensionState.Idle))
        {
            lock (_lock) { _pendingIncoming = null; }
            uas.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
            return;
        }
        _engine.Log(Number, $"着信: {from}");
        uas.Progress(SIPResponseStatusCodesEnum.Ringing, null, null, null, null);
    }

    /// <summary>
    /// 回線は 1 本。待ち受け中でないときに来た別の通話の INVITE は、話し中（486）で断る。
    /// SIPUserAgent は通話中の新しい INVITE に何も返さない（OnIncomingCall も呼ばない）ので、ここで返す。
    /// </summary>
    private Task RejectIfBusy(SIPEndPoint local, SIPEndPoint remote, SIPRequest request)
    {
        if (request.Method != SIPMethodsEnum.INVITE || !string.IsNullOrEmpty(request.Header.To?.ToTag))
        {
            return Task.CompletedTask;
        }
        if (DecideInvite(request.Header.CallId ?? ""))
        {
            return Task.CompletedTask;
        }
        return SendBusyAsync(request, request.Header.From?.FromURI?.ToString() ?? "(不明)");
    }

    private async Task SendBusyAsync(SIPRequest request, string from)
    {
        try
        {
            _engine.Log(Number, $"着信: {from}（話し中なので断った）");
            var busy = SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.BusyHere, null);
            await _transport.SendResponseAsync(busy).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _engine.Log(Number, $"着信: {from}（断る返事を送れなかった: {ex.Message}）");
        }
    }
    /// <summary>
    /// 通話 1 本ぶんの音声を作る。識別トーンを送り、受けた音を調べる。前の通話の音声は止める。
    /// </summary>
    private CallAudio CreateAudio()
    {
        int tone;
        lock (_lock) { tone = _toneHz; }
        var audio = new CallAudio(tone, _engine.NewRecordingPath(Number));

        CallAudio? previous;
        lock (_lock)
        {
            previous = _audio;
            _audio = audio;
        }
        previous?.Stop();
        return audio;
    }
    /// <summary>
    /// 状態が from のどれかなら、待ち受けに戻してわけを記録する。戻したら true。
    /// </summary>
    private bool End(string reason, params ExtensionState[] from)
    {
        lock (_lock)
        {
            if (Array.IndexOf(from, _state) < 0)
            {
                return false;
            }
            _lastEndReason = reason;
            _currentCallId = null;
        }
        if (!TryTransition(ExtensionState.Idle, from))
        {
            return false;
        }
        CallAudio? audio;
        lock (_lock) { audio = _audio; }
        audio?.Stop();
        _engine.Log(Number, reason);
        return true;
    }

    /// <summary>状態が from のどれかなら next に変える。変えたら true。</summary>
    private bool TryTransition(ExtensionState next, params ExtensionState[] from)
    {
        ExtensionState prev;
        List<TaskCompletionSource<ExtensionState>>? done = null;
        lock (_lock)
        {
            prev = _state;
            if (prev == next || Array.IndexOf(from, prev) < 0)
            {
                return false;
            }
            _state = next;
            foreach (var w in _waiters)
            {
                if (w.Match(next))
                {
                    (done ??= new()).Add(w.Tcs);
                }
            }
        }

        if (done != null)
        {
            foreach (var tcs in done)
            {
                tcs.TrySetResult(next);
            }
        }
        try
        {
            StateChanged?.Invoke(this, prev, next);
        }
        catch (Exception ex)
        {
            // 聞き手の失敗で電話を止めない。
            _engine.Log(Number, $"StateChanged の聞き手が失敗した（{ex.Message}）");
        }
        return true;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException($"内線 {Number}");
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return ValueTask.CompletedTask;
        }
        try
        {
            HangupCore();
        }
        catch
        {
            // 片付けの途中の失敗は無視する。
        }
        CallAudio? last;
        lock (_lock) { last = _audio; }
        last?.Stop();
        _ua.Dispose();
        _transport.Shutdown();
        return ValueTask.CompletedTask;
    }
}
