using System.Net;
using SIPSorcery.Media;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;
using SIPSorceryMedia.Abstractions;

namespace Kodama.Core;

/// <summary>
/// 内線 1 台（電話機 1 台）。自分の SIP のポートを 1 つ持ち、発信・応答・切断ができる。
/// 今は回線 1 本（同時に 1 通話）。
/// </summary>
public sealed class Extension : IAsyncDisposable
{
    private readonly PhoneEngine _engine;
    private readonly SIPTransport _transport;
    private readonly SIPUserAgent _ua;
    private readonly object _lock = new();
    private readonly List<(Func<ExtensionState, bool> Match, TaskCompletionSource<ExtensionState> Tcs)> _waiters = new();

    private ExtensionState _state = ExtensionState.Idle;
    private SIPServerUserAgent? _pendingIncoming;
    private string? _currentCallId;
    private bool _disposed;

    /// <summary>内線番号。</summary>
    public string Number { get; }

    /// <summary>SIP を待ち受けている UDP のポート。</summary>
    public int Port { get; }

    /// <summary>この内線へ直接かけるときの URI（sip:番号@アドレス:ポート）。</summary>
    public string Uri { get; }

    /// <summary>今の（または最後の）通話の相手。まだ無ければ null。</summary>
    public string? RemoteParty { get; private set; }

    /// <summary>最後の通話・発信・着信が終わったわけ。まだ無ければ null。</summary>
    public string? LastEndReason { get; private set; }

    /// <summary>状態が変わるたびに呼ばれる（内線・前の状態・今の状態）。</summary>
    public event Action<Extension, ExtensionState, ExtensionState>? StateChanged;

    public ExtensionState State
    {
        get { lock (_lock) { return _state; } }
    }

    internal Extension(PhoneEngine engine, string number, int port)
    {
        _engine = engine;
        Number = number;

        _transport = new SIPTransport();
        var channel = new SIPUDPChannel(new IPEndPoint(engine.BindAddress, port));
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
        _ua.ClientCallRinging += (_, resp) =>
        {
            _engine.Log(Number, $"発信: 相手が鳴っている（{(int)resp.Status} {resp.ReasonPhrase}）");
            SetStateIf(ExtensionState.Dialing, ExtensionState.RingingOut);
        };
        _ua.ClientCallAnswered += (_, _) =>
        {
            _engine.Log(Number, "発信: 相手が出た");
            SetState(ExtensionState.InCall);
        };
        _ua.ClientCallFailed += (_, error, resp) =>
        {
            var reason = resp != null ? $"{(int)resp.Status} {resp.ReasonPhrase}" : error;
            End($"発信がつながらなかった（{reason}）");
        };
        _ua.ServerCallCancelled += (_, _) =>
        {
            lock (_lock) { _pendingIncoming = null; }
            End("着信: 相手が出る前に切った");
        };
        _ua.OnCallHungup += _ => End("相手が切った");
    }

    /// <summary>
    /// 発信する。発信先は、同じエンジンの内線番号か SIP の URI。
    /// すぐ戻る。戻り値の Task は、相手が出たら true、つながらなければ false で終わる。
    /// </summary>
    public Task<bool> Dial(string destination)
    {
        ThrowIfDisposed();
        var uri = _engine.ResolveDestination(destination);

        lock (_lock)
        {
            if (_state != ExtensionState.Idle)
            {
                throw new InvalidOperationException($"内線 {Number} は待ち受け中ではないので発信できません（今は {_state}）。");
            }
            RemoteParty = uri;
            LastEndReason = null;
        }
        _engine.Log(Number, $"発信: {uri}");
        SetState(ExtensionState.Dialing);

        return DialCore(uri);
    }

    private async Task<bool> DialCore(string uri)
    {
        try
        {
            var ok = await _ua.Call(uri, Number, null, CreateMediaSession()).ConfigureAwait(false);
            if (!ok)
            {
                End("発信がつながらなかった");
            }
            return ok;
        }
        catch (Exception ex)
        {
            End($"発信で失敗した（{ex.Message}）");
            return false;
        }
    }

    /// <summary>鳴っている着信に出る。</summary>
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

        var ok = await _ua.Answer(uas, CreateMediaSession()).ConfigureAwait(false);
        if (ok)
        {
            _engine.Log(Number, "着信に出た");
            SetState(ExtensionState.InCall);
        }
        else
        {
            End("着信に出られなかった");
        }
    }

    /// <summary>
    /// 切る。通話中なら切断、発信中なら取り消し、着信中なら断る（話し中で返す）。待ち受け中なら何もしない。
    /// </summary>
    public Task HangupAsync()
    {
        ThrowIfDisposed();
        ExtensionState state;
        SIPServerUserAgent? uas;
        lock (_lock)
        {
            state = _state;
            uas = _pendingIncoming;
            _pendingIncoming = null;
        }

        switch (state)
        {
            // 先にわけを記録する（SIPSorcery は、自分で切ったときも OnCallHungup などを呼ぶ）。
            case ExtensionState.InCall:
                End("自分で切った");
                _ua.Hangup();
                break;
            case ExtensionState.Dialing:
            case ExtensionState.RingingOut:
                End("発信を取り消した");
                _ua.Cancel();
                break;
            case ExtensionState.RingingIn:
                End("着信を断った");
                uas?.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
                break;
        }
        return Task.CompletedTask;
    }

    /// <summary>
    /// 状態が条件に合うまで待つ（もう合っていればすぐ戻る）。時間切れなら TimeoutException。
    /// </summary>
    public async Task<ExtensionState> WaitForStateAsync(
        Func<ExtensionState, bool> match, TimeSpan timeout, CancellationToken cancel = default)
    {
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
        bool busy;
        lock (_lock)
        {
            busy = _state != ExtensionState.Idle;
        }

        if (busy)
        {
            // 2 本目の着信は RejectIfBusy が断る（ここでは何もしない）。
            return;
        }

        var uas = ua.AcceptCall(invite);
        lock (_lock)
        {
            _currentCallId = invite.Header.CallId;
            _pendingIncoming = uas;
            RemoteParty = from;
            LastEndReason = null;
        }
        uas.Progress(SIPResponseStatusCodesEnum.Ringing, null, null, null, null);
        _engine.Log(Number, $"着信: {from}");
        SetState(ExtensionState.RingingIn);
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

    private void End(string reason)
    {
        lock (_lock)
        {
            if (_state == ExtensionState.Idle)
            {
                return;
            }
            LastEndReason = reason;
            _currentCallId = null;
        }
        _engine.Log(Number, reason);
        SetState(ExtensionState.Idle);
    }

    private void SetStateIf(ExtensionState expected, ExtensionState next)
    {
        lock (_lock)
        {
            if (_state != expected)
            {
                return;
            }
        }
        SetState(next);
    }

    private void SetState(ExtensionState next)
    {
        ExtensionState prev;
        List<TaskCompletionSource<ExtensionState>>? done = null;
        lock (_lock)
        {
            prev = _state;
            if (prev == next)
            {
                return;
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
        StateChanged?.Invoke(this, prev, next);
    }

    private void ThrowIfDisposed()
    {
        if (_disposed)
        {
            throw new ObjectDisposedException($"内線 {Number}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }
        try
        {
            await HangupAsync().ConfigureAwait(false);
        }
        catch
        {
            // 片付けの途中の失敗は無視する。
        }
        _disposed = true;
        _ua.Dispose();
        _transport.Shutdown();
    }
}
