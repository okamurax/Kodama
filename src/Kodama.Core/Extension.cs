using System.Net;
using SIPSorcery.Media;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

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
    private string? _remoteParty;
    private string? _lastEndReason;
    private DialAttempt? _dial;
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

    internal Extension(PhoneEngine engine, string number, int port)
    {
        _engine = engine;
        Number = number;

        // 先にポートを取る（取れなければ、ここで例外になり、何も残らない）。
        var channel = new SIPUDPChannel(new IPEndPoint(engine.BindAddress, port));
        _transport = new SIPTransport();
        _transport.AddSIPChannel(channel);
        Port = channel.Port;
        Uri = $"sip:{number}@{new IPEndPoint(engine.BindAddress, Port)}";

        _transport.SIPRequestInTraceEvent += (_, remote, req) => _engine.Trace(Number, false, remote.ToString(), req.ToString());
        _transport.SIPRequestOutTraceEvent += (_, remote, req) => _engine.Trace(Number, true, remote.ToString(), req.ToString());
        _transport.SIPResponseInTraceEvent += (_, remote, resp) => _engine.Trace(Number, false, remote.ToString(), resp.ToString());
        _transport.SIPResponseOutTraceEvent += (_, remote, resp) => _engine.Trace(Number, true, remote.ToString(), resp.ToString());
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

            var call = _ua.Call(attempt.Descriptor, CreateMediaSession());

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
                return false;
            }
            if (!ok)
            {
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
        lock (_lock)
        {
            uas = _pendingIncoming;
            if (_state != ExtensionState.RingingIn || uas == null)
            {
                throw new InvalidOperationException($"内線 {Number} に、出られる着信がありません（今は {_state}）。");
            }
            _pendingIncoming = null;
        }

        bool ok;
        try
        {
            ok = await _ua.Answer(uas, CreateMediaSession()).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            End($"着信に出られなかった（{ex.Message}）", ExtensionState.RingingIn);
            return;
        }

        if (!ok)
        {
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

    private void OnIncomingCall(SIPUserAgent ua, SIPRequest invite)
    {
        var from = invite.Header.From?.FromURI?.ToString() ?? "(不明)";
        var callId = invite.Header.CallId;

        // 待ち受け中のときだけ受ける。2 本目の着信は RejectIfBusy が断る（ここでは何もしない）。
        lock (_lock)
        {
            if (_state != ExtensionState.Idle || Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            // RejectIfBusy が、この INVITE を別の通話と見なさないようにする。
            _currentCallId = callId;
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

        lock (_lock)
        {
            if (_state == ExtensionState.Idle || request.Header.CallId == _currentCallId)
            {
                return Task.CompletedTask;
            }
        }

        var from = request.Header.From?.FromURI?.ToString() ?? "(不明)";
        _engine.Log(Number, $"着信: {from}（話し中なので断った）");
        var busy = SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.BusyHere, null);
        return _transport.SendResponseAsync(busy);
    }

    /// <summary>
    /// 通話 1 本ぶんの音声の出入り口を作る。今は無音を送るだけ（音声の確認は次の段で足す）。
    /// </summary>
    private static VoIPMediaSession CreateMediaSession()
    {
        var source = new AudioExtrasSource(
            new AudioEncoder(),
            new AudioSourceOptions { AudioSource = AudioSourcesEnum.Silence });
        var session = new VoIPMediaSession(new MediaEndPoints { AudioSource = source });
        session.AcceptRtpFromAny = true;
        return session;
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
        _ua.Dispose();
        _transport.Shutdown();
        return ValueTask.CompletedTask;
    }
}
