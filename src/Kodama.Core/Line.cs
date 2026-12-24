using System.Diagnostics; // .NET Framework 4.8 では、Polyfill の TaskCompletionSource（引数なし）がここにある。
using System.Net;
using Kodama.Core.Audio;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace Kodama.Core;

/// <summary>
/// 電話機が持つ通話の枠 1 つ（同時に 1 通話）。発信・応答・切断、保留と解除、DTMF の送り受け、転送ができる。
/// SIP のポートは電話機のものを、ほかの通話と分け合う。どのメソッドも、どのスレッドから呼んでもよい。
/// </summary>
public sealed class Line
{
    /// <summary>この通話を持つ電話機。</summary>
    public Phone Owner { get; }

    /// <summary>通話の番号（0 が通話 1）。</summary>
    public int Index { get; }

    private readonly PhoneEngine _engine;
    private readonly SIPTransport _transport;
    private readonly SIPUserAgent _ua;
    private readonly object _lock = new();
    private readonly object _dialLock = new();
    private readonly List<(Func<CallState, bool> Match, TaskCompletionSource<CallState> Tcs)> _waiters = new();

    private CallState _state = CallState.Idle;
    private SIPServerUserAgent? _pendingIncoming;
    private string? _currentCallId;

    /// <summary>
    /// 着信の呼び出し（180）を相手が確かめる（PRACK）のが済んだら終わる。相手が確かめない方式なら null。
    /// 済む前に応答すると、SIPSorcery が応答（200 OK）を送り損ねることがある（鳴った瞬間に出たとき）。
    /// </summary>
    private TaskCompletionSource? _prackDone;

    /// <summary>応答の前に、呼び出しの確認（PRACK）を待つ長さの上限（ミリ秒）。</summary>
    private const int PrackWaitMs = 1000;


    private string? _remoteParty;
    private string? _lastEndReason;
    private CallEndCause _lastEndCause;
    private int _endCount;
    private DialAttempt? _dial;
    private CallAudio? _audio;
    private IAudioPort? _audioPort;
    private Task _lastDial = Task.CompletedTask;

    /// <summary>つながっている状態（通話中・保留にしている・保留にされている）。</summary>
    private static readonly CallState[] Connected =
        [CallState.InCall, CallState.Holding, CallState.Held];

    /// <summary>1 回に送れる DTMF の数の上限。</summary>
    public const int MaxDtmfLength = 64;

    /// <summary>覚えておく、受けた DTMF の数の上限（越えたら古いものから捨てる）。</summary>
    public const int MaxReceivedDtmf = 256;

    private const string DtmfKeys = DtmfBuffer.Keys;

    private readonly object _holdLock = new();
    private readonly SemaphoreSlim _dtmfGate = new(1, 1);
    private readonly DtmfBuffer _dtmfReceived = new(MaxReceivedDtmf);
    private bool _localHold;
    private bool _remoteHold;

    /// <summary>保留にしている間に、相手から「保留でない」再 INVITE が来た。済んだら、保留を出し直す。</summary>
    private bool _reassertHold;

    /// <summary>転送を頼んで、相手が通話を引き取るのを待っている（転送を頼んだ側）。</summary>
    private bool _transferPending;

    /// <summary>取次ぎ転送で、いっしょに渡すもう一方の通話（転送を頼んだ側）。無ければ null。</summary>
    private Line? _transferPartner;

    /// <summary>転送を頼まれて、転送先へかけている（転送を頼まれた側）。元の通話の Call-ID。無ければ null。</summary>
    private string? _transferFromCallId;

    /// <summary>転送先へかけている間に、元の相手が切った。</summary>
    private bool _transferOriginGone;

    /// <summary>転送先へかけている間に、自分で切った。転送先への発信の結果が出たら、残りを片付ける。</summary>
    private bool _hangupAfterTransfer;

    /// <summary>転送先につながらず、元の相手の保留を解く再 INVITE の返事を待っている（済んだら、元の通話を片付ける）。無ければ null。</summary>
    private UnholdWait? _unholdWait;

    /// <summary>元の相手の保留を解く再 INVITE 1 回ぶん。</summary>
    private sealed class UnholdWait(string? callId)
    {
        public string? CallId { get; } = callId;

        /// <summary>再 INVITE の CSeq（まだ送っていなければ -1）。</summary>
        public int CSeq { get; set; } = -1;

        public TaskCompletionSource Answered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private const string TransferDone = "転送が済んだ（相手が通話を引き取った）";

    /// <summary>発信 1 回ぶん。取り消しの頼みを、発信を進めている側へ伝える。</summary>
    private sealed class DialAttempt(SIPCallDescriptor descriptor)
    {
        /// <summary>この発信の中身。SIPUserAgent の知らせがどの発信のものかを、これで見分ける。</summary>
        public SIPCallDescriptor Descriptor { get; } = descriptor;
        public volatile bool CancelRequested;
        public readonly TaskCompletionSource Cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    private int _disposed;

    /// <summary>送った BYE の数（片付けるとき、切断が出ていくのを待つのに使う）。</summary>
    private int _byesSent;

    /// <summary>送った CANCEL の数（片付けるとき、発信の取り消しが出ていくのを待つのに使う）。</summary>
    private int _cancelsSent;

    /// <summary>片付けるとき、切断（BYE）が出ていくのを待つ長さの上限（ミリ秒）。</summary>
    private const int DisposeFlushMs = 1000;

    /// <summary>
    /// 片付けるとき、発信の取り消し（CANCEL）が出ていくのを待つ長さの上限（ミリ秒）。
    /// CANCEL は相手の仮の応答（100 Trying など）を受けてからでないと送れないので、BYE より長く待つ。
    /// </summary>
    private const int DisposeCancelMs = 3000;

    /// <summary>電話機の番号。</summary>
    public string Number => Owner.Number;

    /// <summary>この電話機へ直接かけるときの URI（sip:番号@アドレス:ポート）。</summary>
    public string Uri => Owner.Uri;

    private void Log(string text) => _engine.Log(Owner.Number, Index == 0 ? text : $"通話 {Index + 1}: {text}");

    /// <summary>この通話が、この Call-ID の通話を持っているか。</summary>
    internal bool HasDialog(string? callId) => callId != null && _ua.Dialogue?.CallId == callId;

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

    /// <summary>最後の通話・発信・着信が終わったわけの種類。まだ終わっていなければ None。</summary>
    public CallEndCause LastEndCause
    {
        get { lock (_lock) { return _lastEndCause; } }
    }

    /// <summary>通話・発信・着信が終わった回数（終わるたびに 1 増える。終わったことを見落とさないために使う）。</summary>
    public int EndCount
    {
        get { lock (_lock) { return _endCount; } }
    }

    /// <summary>
    /// 通話の音の出入り口（マイクとスピーカーなど）。付けると、識別トーンの代わりにここから読んだ音を送り、受けた音をここへ渡す。
    /// null なら識別トーンを送る（既定）。通話の途中でも付け替えられ、次の通話にも引き継ぐ。
    /// </summary>
    public IAudioPort? AudioPort
    {
        get { lock (_lock) { return _audioPort; } }
        set
        {
            lock (_lock)
            {
                _audioPort = value;
                if (_audio != null)
                {
                    _audio.Port = value;
                }
            }
        }
    }

    /// <summary>
    /// この通話で送った音の波形（直近の 10 秒ほど。画面の波形メーター用）。通話が変わっても同じものを使い続ける。
    /// 識別トーン・保留音・音の出入り口（マイクなど）の音のうち、実際に送ったもの。何も送っていない間は 0。
    /// </summary>
    public WaveHistory SentWave { get; } = new();

    /// <summary>この通話で受けた音の波形（RTP を復号したもの）。何も届いていない間は 0。</summary>
    public WaveHistory ReceivedWave { get; } = new();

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
    /// この高さのトーン（識別トーンか、保留音 Tones.HoldHz）が聞こえるまで待つ
    /// （hz が null なら、どのトーンも聞こえなくなるまで）。
    /// 時間切れなら TimeoutException。
    /// </summary>
    public async Task<AudioStatus?> WaitForToneAsync(int? hz, TimeSpan timeout, CancellationToken cancel = default)
    {
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        if (hz is { } wanted && !Tones.IsDetectable(wanted))
        {
            throw new ArgumentOutOfRangeException(
                nameof(hz), hz, "当てられる高さは " + string.Join("・", Tones.Detectable) + " Hz です。");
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
                    $"電話機 {Number} で {timeout.TotalSeconds:0.#} 秒待っても、" +
                    (hz is { } w ? $"{w} Hz のトーンが聞こえなかった" : "トーンが消えなかった") +
                    $"（今聞こえているトーン: {heard}、受けた RTP: {status?.PacketsReceived ?? 0}、送った音: {status?.FramesSent ?? 0}）。");
            }
            await Task.Delay(20, cancel).ConfigureAwait(false);
        }
    }

    /// <summary>相手の電話機の識別トーンが聞こえるまで待つ（相手の音が届いていることの確認）。</summary>
    public Task<AudioStatus?> WaitToHearAsync(Phone other, TimeSpan timeout, CancellationToken cancel = default)
    {
        if (other is null)
        {
            throw new ArgumentNullException(nameof(other));
        }
        return WaitForToneAsync(other.ToneHz, timeout, cancel);
    }

    /// <summary>状態が変わるたびに呼ばれる（電話機・前の状態・今の状態）。</summary>
    public event Action<Line, CallState, CallState>? StateChanged;

    public CallState State
    {
        get { lock (_lock) { return _state; } }
    }

    internal Line(PhoneEngine engine, Phone owner, SIPTransport transport, int index)
    {
        _engine = engine;
        Owner = owner;
        Index = index;
        _transport = transport;

        // 通話ごとの見張り（SIP のやり取りの記録は、電話機がまとめて取る）。
        _transport.SIPRequestInTraceEvent += (_, _, req) => OnDialogRequest(req);
        _transport.SIPRequestOutTraceEvent += (_, _, req) =>
        {
            if (req.Method == SIPMethodsEnum.BYE)
            {
                Interlocked.Increment(ref _byesSent);
            }
            else if (req.Method == SIPMethodsEnum.CANCEL)
            {
                Interlocked.Increment(ref _cancelsSent);
            }
            else if (req.Method == SIPMethodsEnum.INVITE)
            {
                lock (_lock)
                {
                    if (_unholdWait is { } wait && wait.CallId == req.Header.CallId)
                    {
                        wait.CSeq = req.Header.CSeq;
                    }
                }
            }
        };
        _transport.SIPResponseInTraceEvent += (_, _, resp) => OnInviteAnswer(resp);
        _transport.SIPResponseOutTraceEvent += (_, _, resp) =>
        {
            if (resp.Header.CSeqMethod == SIPMethodsEnum.PRACK)
            {
                // PRACK に返事をした = 呼び出しの確認が済んだ。
                TaskCompletionSource? done;
                lock (_lock) { done = resp.Header.CallId == _currentCallId ? _prackDone : null; }
                done?.TrySetResult();
            }
        };
        _ua = new SIPUserAgent(_transport, null);
        _ua.OnIncomingCall += OnIncomingCall;
        _ua.ClientCallTrying += (_, _) => Log("発信: 相手が受け付けた（100 Trying）");
        _ua.ClientCallRinging += (uac, resp) =>
        {
            if (IsCurrentDial(uac) && TryTransition(CallState.RingingOut, CallState.Dialing))
            {
                Log($"発信: 相手が鳴っている（{(int)resp.Status} {resp.ReasonPhrase}）");
            }
        };
        _ua.ClientCallAnswered += (uac, _) =>
        {
            // 取り消したのと行き違いで相手が出たときは、DialCore が切る。
            if (IsCurrentDial(uac) && TryTransition(CallState.InCall, CallState.Dialing, CallState.RingingOut))
            {
                Log("発信: 相手が出た");
            }
        };
        _ua.ClientCallFailed += (uac, error, resp) =>
        {
            var reason = resp != null ? $"{(int)resp.Status} {resp.ReasonPhrase}" : error;
            if (IsCurrentDial(uac))
            {
                End($"発信がつながらなかった（{reason}）", CallEndCause.Failed, CallState.Dialing, CallState.RingingOut);
            }
        };
        _ua.OnCallHungup += _ =>
        {
            bool transferred;
            lock (_lock) { transferred = _transferPending; }
            End(transferred ? TransferDone : "相手が切った", transferred ? CallEndCause.Transferred : CallEndCause.Remote, Connected);
        };
        _ua.OnTransferRequested += OnTransferRequested;
        _ua.OnTransferCallDescriptorCreated += (descriptor, _) =>
        {
            // 転送先への発信は、この電話機からのものと名乗る（SIPUserAgent に任せると、名無しになる）。
            if (descriptor != null)
            {
                var account = Owner.Account;
                descriptor.Username = account?.User ?? Number;
                descriptor.Password = PasswordFor(descriptor.Uri);
                descriptor.From = $"<{account?.Uri ?? Uri}>";
            }
        };
        _ua.OnTransferToTargetSuccessful += OnTransferSucceeded;
        _ua.OnTransferToTargetFailed += OnTransferFailed;
        _ua.OnTransferNotify += OnTransferNotify;
        SIPRequest? replacing = null;
        _ua.OnAttendedTransferRequested += invite => replacing = invite;
        _ua.OnAttendedTransferAccepted += _ => OnCallReplaced(replacing);
        _ua.ServerCallCancelled += (_, _) =>
        {
            lock (_lock) { _pendingIncoming = null; }
            End("着信: 相手が出る前に切った", CallEndCause.Remote, CallState.RingingIn);
        };
    }

    /// <summary>
    /// 発信する。発信先は、同じエンジンの電話機の番号か SIP の URI。
    /// すぐ戻る。戻り値の Task は、相手が出たら true、つながらなければ false で終わる。
    /// 発信先が分からない・待ち受け中でないときは、発信せずに例外を出す。
    /// </summary>
    public Task<bool> Dial(string destination)
    {
        ThrowIfDisposed();
        var uri = _engine.ResolveDestination(destination, Owner);

        // SIP サーバーに登録している電話機は、SIP サーバーのユーザーとして名乗り、認証を求められたらパスワードで答える。
        var account = Owner.Account;
        var attempt = new DialAttempt(new SIPCallDescriptor(
            account?.User ?? Number, PasswordFor(uri), uri, $"<{account?.Uri ?? Uri}>", $"<{uri}>", null, null, null,
            SIPCallDirection.Out, "application/sdp", null, null));
        Task previous;
        Task<bool> result;
        // 状態の切り替えと、発信の順番の登録を、ひとまとめにする（同時に呼ばれても 1 回だけ始まる）。
        lock (_dialLock)
        {
            lock (_lock)
            {
                if (_state != CallState.Idle)
                {
                    throw new InvalidOperationException($"電話機 {Number} は待ち受け中ではないので発信できません（今は {_state}）。");
                }
                _remoteParty = uri;
                _lastEndReason = null;
                _currentCallId = null;
                _dial = attempt;
            }
            if (!TryTransition(CallState.Dialing, CallState.Idle))
            {
                throw new InvalidOperationException($"電話機 {Number} は待ち受け中ではないので発信できません。");
            }
            previous = _lastDial;
            result = DialCore(uri, attempt, previous);
            _lastDial = result;
        }
        Log($"発信: {uri}");
        return result;
    }

    /// <summary>この宛先で認証を求められたときに使うパスワード。自分の SIP サーバーでなければ渡さない（null）。</summary>
    private string? PasswordFor(string? uri) =>
        SIPURI.TryParse(uri, out var target) && Owner.IsOwnServer(target) ? Owner.Account?.Password : null;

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

            if (_ua.Dialogue != null)
            {
                // こちらは待ち受けから発信を始めたのに、SIPUserAgent には前の通話が残っている。片付けてから発信する。
                Log("発信: SIPUserAgent に残っていた前の通話を片付けた");
                ClearUa();
            }
            var audio = CreateAudio();
            var call = _ua.Call(attempt.Descriptor, audio.Session);

            // 取り消しを頼まれたら、効くまで繰り返す。
            // SIPUserAgent.Cancel は、発信の準備が済む前に呼ぶと失敗する（例外を出す）ので、済むのを待って呼び直す。
            // 電話機を片付けている（外す・終了する）ときも、取り消し（CANCEL）は送ってから抜ける（2026-12-21 のレビュー。
            // 前は片付けの印を見てすぐ抜けていたので CANCEL が出ず、相手は鳴り続けた）。片付けの中では 1 回送れば足り、送れないままなら決まった長さで諦める。
            var cancelSent = false;
            var disposedClock = (System.Diagnostics.Stopwatch?)null;
            while (!call.IsCompleted)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    disposedClock ??= System.Diagnostics.Stopwatch.StartNew();
                    if (cancelSent || disposedClock.ElapsedMilliseconds > DisposeCancelMs)
                    {
                        return false;
                    }
                }
                if (!attempt.CancelRequested)
                {
                    await Task.WhenAny(call, attempt.Cancelled.Task, Task.Delay(100)).ConfigureAwait(false);
                    continue;
                }

                var sent = false;
                try
                {
                    _ua.Cancel();
                    sent = true;
                    cancelSent = true;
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
                Log("発信: 取り消したあとで相手が出たので切る");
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
        End(reason, CallEndCause.Failed, CallState.Dialing, CallState.RingingOut);
    }

    /// <summary>鳴っている着信に出る。出られる着信が無ければ例外を出す。</summary>
    public async Task AnswerAsync()
    {
        ThrowIfDisposed();
        SIPServerUserAgent? uas;
        TaskCompletionSource? prackDone;
        string? callId;
        lock (_lock)
        {
            uas = _pendingIncoming;
            callId = _currentCallId;
            if (_state != CallState.RingingIn || uas == null)
            {
                throw new InvalidOperationException($"電話機 {Number} に、出られる着信がありません（今は {_state}）。");
            }
            _pendingIncoming = null;
            prackDone = _prackDone;
        }

        // 呼び出しの確認が済むのを待ってから出る（ふつうは一瞬。相手が確かめてこなければ、待つのをやめて出る）。
        if (prackDone != null)
        {
            await Task.WhenAny(prackDone.Task, Task.Delay(PrackWaitMs)).ConfigureAwait(false);
        }

        // 音声の準備（録音のファイル・RTP のポート）も失敗しうる。失敗したら、着信を断って待ち受けに戻す
        // （2026-12-23 のレビュー。前はそのまま例外を出し、鳴ったまま、出ることも断ることもできなくなった）。
        bool ok;
        CallAudio? audio = null;
        try
        {
            audio = CreateAudio();
            ok = await _ua.Answer(uas, audio.Session).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            audio?.Stop();
            AnswerFailed(uas, callId, $"着信に出られなかった（{ex.Message}）");
            return;
        }

        if (!ok)
        {
            audio.Stop();
            AnswerFailed(uas, callId, "着信に出られなかった");
        }
        else if (TryTransition(CallState.InCall, CallState.RingingIn))
        {
            Log("着信に出た");
        }
        else
        {
            // 出るのと行き違いで終わっていた。
            _ua.Hangup();
            audio.Stop();
        }
    }

    /// <summary>出られなかった着信を終わらせる。相手にまだ最後の答えを返していなければ断る（返さないと、相手は鳴らし続ける）。</summary>
    private void AnswerFailed(SIPServerUserAgent uas, string? callId, string reason)
    {
        bool current;
        lock (_lock) { current = _currentCallId == callId; }
        if (current)
        {
            End(reason, CallEndCause.Failed, CallState.RingingIn);
        }
        try
        {
            if (uas.ClientTransaction.TransactionFinalResponse == null)
            {
                uas.Reject(SIPResponseStatusCodesEnum.InternalServerError, null);
            }
        }
        catch (Exception ex)
        {
            Log($"出られなかった着信を断れなかった（{ex.Message}）");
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

    /// <summary>転送先への発信を取り消す（準備が済む前だと失敗するので、少し置いてやり直す）。</summary>
    private void CancelTransferCall(int tries)
    {
        try
        {
            _ua.Cancel();
        }
        catch (Exception)
        {
            if (tries < 20)
            {
                _ = Task.Run(async () =>
                {
                    await Task.Delay(20).ConfigureAwait(false);
                    bool still;
                    lock (_lock) { still = _hangupAfterTransfer; }
                    if (still)
                    {
                        CancelTransferCall(tries + 1);
                    }
                });
            }
        }
    }

    /// <summary>
    /// SIPUserAgent に残っている通話を片付ける。相手が先に切った通話（終わった印が付いたまま残る）は、
    /// SIPUserAgent.Hangup では片付かず、次の発信が断られるので、いったん通話中に戻してから切る。
    /// callId を渡したら、その通話が残っているときだけ片付ける。
    /// </summary>
    private void ClearUa(string? callId = null)
    {
        try
        {
            var dialogue = _ua.Dialogue;
            if (dialogue == null || (callId != null && dialogue.CallId != callId))
            {
                return;
            }
            if (dialogue.DialogueState != SIPDialogueStateEnum.Confirmed)
            {
                dialogue.DialogueState = SIPDialogueStateEnum.Confirmed;
            }
            _ua.Hangup();
        }
        catch (Exception)
        {
        }
    }

    private void HangupCore()
    {
        // 先にわけを記録して状態を戻す（SIPSorcery は、自分で切ったときも OnCallHungup などを呼ぶ）。
        // 状態を変えられた呼び出しだけが SIP を送るので、同時に呼ばれても 1 回だけ切る。
        bool transferring;
        lock (_lock) { transferring = _transferFromCallId != null; }
        if (End("自分で切った", CallEndCause.Local, Connected))
        {
            if (transferring)
            {
                // 転送先へかけている間は、SIPUserAgent.Hangup が効かない（かけている途中の発信を見てしまう）。
                // 転送先への発信を取り消し、その結果が出たところ（OnTransferFailed・OnTransferSucceeded）で切る。
                lock (_lock) { _hangupAfterTransfer = true; }
                CancelTransferCall(0);
            }
            else
            {
                _ua.Hangup();
            }
        }
        else if (!CancelDial() && End("着信を断った", CallEndCause.Local, CallState.RingingIn))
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
            if (_state is not (CallState.Dialing or CallState.RingingOut))
            {
                return false;
            }
            attempt = _dial;
        }
        if (!End("発信を取り消した", CallEndCause.Local, CallState.Dialing, CallState.RingingOut))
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
    /// 通話を保留にする。相手には保留音（Tones.HoldHz）が聞こえ、相手の音は届かなくなる。
    /// もう保留にしていれば何もしない。つながっていなければ例外を出す。
    /// </summary>
    public Task HoldAsync()
    {
        ThrowIfDisposed();
        SetLocalHold(true);
        return Task.CompletedTask;
    }

    /// <summary>
    /// 保留を解く。保留にしていなければ何もしない。つながっていなければ例外を出す。
    /// </summary>
    public Task ResumeAsync()
    {
        ThrowIfDisposed();
        SetLocalHold(false);
        return Task.CompletedTask;
    }

    private void SetLocalHold(bool hold)
    {
        lock (_holdLock)
        {
            lock (_lock)
            {
                if (Array.IndexOf(Connected, _state) < 0)
                {
                    throw new InvalidOperationException(
                        $"電話機 {Number} は通話中ではないので、" + (hold ? "保留にできません" : "保留を解けません") + $"（今は {_state}）。");
                }
                if (_localHold == hold)
                {
                    return;
                }
            }
            try
            {
                if (hold)
                {
                    _ua.PutOnHold();
                }
                else
                {
                    _ua.TakeOffHold();
                }
            }
            catch (Exception ex)
            {
                // 行き違いで通話が終わっていた、など。
                Log((hold ? "保留にできなかった" : "保留を解けなかった") + $"（{ex.Message}）");
                return;
            }
            ApplyLocalHold(hold, hold ? "保留にした" : "保留を解いた");
        }
    }

    /// <summary>
    /// 通話の途中の要求を受けた。相手の保留は、通話の途中の INVITE（再 INVITE）の SDP の向きで知る。
    /// SIPUserAgent の知らせ（RemotePutOnHold）は使わない（両方が保留にしたときの inactive を、保留と見ない）。
    /// 返事そのものは SIPUserAgent が返す。
    /// </summary>
    private void OnDialogRequest(SIPRequest request)
    {
        if (request.Method == SIPMethodsEnum.BYE)
        {
            // 転送先へかけている間に、元の相手が切った（SIPUserAgent は、この間の切断を知らせてこない）。
            lock (_lock)
            {
                if (_transferFromCallId != null && _transferFromCallId == request.Header.CallId)
                {
                    _transferOriginGone = true;
                }
            }
            return;
        }
        var isInvite = request.Method == SIPMethodsEnum.INVITE;
        if ((!isInvite && request.Method != SIPMethodsEnum.ACK) || string.IsNullOrEmpty(request.Header.To?.ToTag))
        {
            return;
        }

        bool wasHeld;
        bool reassert;
        var remoteHold = false;
        var transferFailed = false;
        Line? failedPartner = null;
        lock (_lock)
        {
            if (Array.IndexOf(Connected, _state) < 0 || _ua.Dialogue?.CallId != request.Header.CallId)
            {
                return;
            }
            wasHeld = _remoteHold;
            if (isInvite)
            {
                remoteHold = SdpHold.IsHolding(SdpHold.DirectionOf(request.Body));
                // こちらが保留にしている間に、相手が保留でない向きを出してきた。SIPUserAgent は、こちらの保留を
                // 忘れた向きで返事をするので、やり取りが済んだら（ACK が来たら）保留を出し直す。
                // 相手も保留の向きのときは出し直さない（互いに出し直し続けないように）。
                _reassertHold = _localHold && !remoteHold;
                reassert = false;
                if (_transferPending && wasHeld && !remoteHold)
                {
                    // 転送を頼んだ相手は、転送先へかけている間こちらを保留にする。保留を解いてきたなら、
                    // 転送先につながらず、こちらとの通話に戻ってきた。
                    _transferPending = false;
                    transferFailed = true;
                    failedPartner = _transferPartner;
                    _transferPartner = null;
                }
                // 相手の保留は、受けたその場で覚える（2026-12-23。前は別のスレッドで後から覚えたので、続けて届いた
                // 「解除」が前の様子と比べて「変わっていない」とされ、遅れて覚えた「保留」だけが残ることがあった）。
                _remoteHold = remoteHold;
            }
            else
            {
                reassert = _reassertHold && _localHold;
                _reassertHold = false;
            }
        }

        if (transferFailed)
        {
            Log("転送先につながらなかった（相手が通話に戻ってきた）");
            failedPartner?.ClearTransferPending(this);
        }
        // 受け取りのスレッドを止めない。
        if (isInvite && remoteHold != wasHeld)
        {
            Log(remoteHold ? "相手が保留にした" : "相手が保留を解いた");
            _ = Task.Run(SyncHold);
        }
        else if (reassert)
        {
            _ = Task.Run(ReassertHold);
        }
    }

    private void ReassertHold()
    {
        lock (_holdLock)
        {
            lock (_lock)
            {
                if (!_localHold || Array.IndexOf(Connected, _state) < 0)
                {
                    return;
                }
            }
            try
            {
                _ua.PutOnHold();
                Log("保留を出し直した（相手が向きを変えたので）");
            }
            catch (Exception ex)
            {
                Log($"保留を出し直せなかった（{ex.Message}）");
            }
        }
    }

    /// <summary>
    /// 自分が出した再 INVITE（保留・解除）への返事を受けた。返事の向きが保留なら、相手が保留にしていると知る
    /// （こちらが保留を解いたとき、相手がまだ保留にしていれば、返事は「送るだけ」になる）。
    /// 相手が保留を解いたことは、返事からは決めない（相手の再 INVITE で知る）。
    /// </summary>
    private void OnInviteAnswer(SIPResponse response)
    {
        // 401・407 のあとは、認証を付けて送り直すので、まだ終わりではない。
        if (response.Header.CSeqMethod == SIPMethodsEnum.INVITE && response.StatusCode >= 200
            && response.Status is not (SIPResponseStatusCodesEnum.Unauthorised or SIPResponseStatusCodesEnum.ProxyAuthenticationRequired))
        {
            lock (_lock)
            {
                if (_unholdWait is { } wait && wait.CallId == response.Header.CallId && wait.CSeq == response.Header.CSeq)
                {
                    wait.Answered.TrySetResult();
                }
            }
        }
        if (response.Header.CSeqMethod != SIPMethodsEnum.INVITE
            || response.Status != SIPResponseStatusCodesEnum.Ok
            || string.IsNullOrEmpty(response.Body))
        {
            return;
        }
        lock (_lock)
        {
            // 発信の最初の返事（まだつながる前に届く）は、ここでは見ない。
            if (Array.IndexOf(Connected, _state) < 0 || _ua.Dialogue?.CallId != response.Header.CallId
                || _remoteHold || !SdpHold.IsHolding(SdpHold.DirectionOf(response.Body)))
            {
                return;
            }
            _remoteHold = true;
        }
        Log("相手が保留にしている");
        // 受け取りのスレッドを止めない。
        _ = Task.Run(SyncHold);
    }

    /// <summary>自分が保留にした・解いたことを覚え、状態と送る音を合わせる。つながっていなければ何もしない。</summary>
    private void ApplyLocalHold(bool hold, string text)
    {
        lock (_holdLock)
        {
            lock (_lock)
            {
                if (Array.IndexOf(Connected, _state) < 0)
                {
                    return;
                }
                _localHold = hold;
            }
            Log(text);
            SyncHold();
        }
    }

    /// <summary>
    /// 状態と送る音を、今の保留の様子（自分が保留にしたか・相手に保留にされたか）に合わせる。つながっていなければ何もしない。
    /// 頼まれたときの様子でなく、動くときの様子に合わせるので、いつ・何度動いても、最後は正しい状態になる。
    /// </summary>
    private void SyncHold()
    {
        lock (_holdLock)
        {
            while (true)
            {
                CallState target;
                lock (_lock)
                {
                    if (Array.IndexOf(Connected, _state) < 0)
                    {
                        return;
                    }
                    target = _localHold ? CallState.Holding
                        : _remoteHold ? CallState.Held
                        : CallState.InCall;
                    if (_audio != null)
                    {
                        _audio.Mode = _localHold ? SendMode.HoldTone : _remoteHold ? SendMode.Silent : SendMode.Tone;
                    }
                    if (_state == target)
                    {
                        return;
                    }
                }
                TryTransition(target, Connected);
            }
        }
    }

    /// <summary>
    /// 通話の相手を、ほかの発信先へ転送する（ブラインド転送。転送先が出るのを待たずに渡す）。
    /// 相手が転送を受け付けたら true、受け付けなければ false（どちらも、この時点では通話は続いている）。
    /// 受け付けたあと、相手が転送先とつながって通話を引き取ると、この電話機は待ち受けに戻る
    /// （LastEndReason は「転送が済んだ…」）。転送先が出なかった・断ったときは、相手との通話に戻る。
    /// 発信先が分からない・つながっていないときは、例外を出す。
    /// </summary>
    public async Task<bool> TransferAsync(string destination, TimeSpan? timeout = null, CancellationToken cancel = default)
    {
        ThrowIfDisposed();
        var uri = _engine.ResolveDestination(destination, Owner);
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        if (wait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        lock (_lock)
        {
            if (Array.IndexOf(Connected, _state) < 0)
            {
                throw new InvalidOperationException($"電話機 {Number} は通話中ではないので、転送できません（今は {_state}）。");
            }
            // 相手は、転送先とつながったとたんに切ってくる（返事より先に届くこともある）ので、先に印を付ける。
            _transferPending = true;
        }

        Log($"転送を頼む: {uri}");
        var ok = false;
        try
        {
            ok = await _ua.BlindTransfer(SIPURI.ParseSIPURI(uri), wait, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"転送で失敗した（{ex.Message}）");
        }
        finally
        {
            if (!ok)
            {
                lock (_lock) { _transferPending = false; }
            }
        }
        Log(ok ? "転送を相手が受け付けた" : "転送を相手が受け付けなかった");
        return ok;
    }

    /// <summary>
    /// 取次ぎ転送。この通話の相手を、同じ電話機のもう一方の通話（other）の相手とつなぐ
    /// （ふつうは、この通話を保留にして、other で転送先と話してから呼ぶ）。
    /// この通話の相手が転送を受け付けたら true、受け付けなければ false（どちらも、この時点では両方の通話は続いている）。
    /// 受け付けたあと、相手同士がつながると、両方の通話が待ち受けに戻る（LastEndReason は「転送が済んだ…」）。
    /// つながらなければ、どちらの通話も続く。
    /// </summary>
    public async Task<bool> AttendedTransferAsync(Line other, TimeSpan? timeout = null, CancellationToken cancel = default)
    {
        ThrowIfDisposed();
        if (other is null)
        {
            throw new ArgumentNullException(nameof(other));
        }
        if (ReferenceEquals(other, this) || !ReferenceEquals(other.Owner, Owner))
        {
            throw new ArgumentException("取次ぎ転送の相手は、同じ電話機のほかの通話です。", nameof(other));
        }
        var wait = timeout ?? TimeSpan.FromSeconds(10);
        if (wait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        var target = other._ua.Dialogue;
        if (Array.IndexOf(Connected, other.State) < 0 || target == null)
        {
            throw new InvalidOperationException(
                $"電話機 {Number} の通話 {other.Index + 1} は通話中ではないので、取次ぎ転送できません（今は {other.State}）。");
        }
        lock (_lock)
        {
            if (Array.IndexOf(Connected, _state) < 0)
            {
                throw new InvalidOperationException(
                    $"電話機 {Number} の通話 {Index + 1} は通話中ではないので、取次ぎ転送できません（今は {_state}）。");
            }
            _transferPending = true;
            _transferPartner = other;
        }
        other.SetTransferPending(this);

        Log($"取次ぎ転送を頼む: 通話 {other.Index + 1} の相手（{other.RemoteParty}）へ");
        var ok = false;
        try
        {
            ok = await _ua.AttendedTransfer(target, wait, cancel).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log($"取次ぎ転送で失敗した（{ex.Message}）");
        }
        finally
        {
            if (!ok)
            {
                lock (_lock)
                {
                    _transferPending = false;
                    _transferPartner = null;
                }
                other.ClearTransferPending(this);
            }
        }
        Log(ok ? "取次ぎ転送を相手が受け付けた" : "取次ぎ転送を相手が受け付けなかった");
        return ok;
    }

    /// <summary>取次ぎ転送のもう一方の通話として、相手が切ってくるのを待つ。</summary>
    private void SetTransferPending(Line partner)
    {
        lock (_lock)
        {
            if (Array.IndexOf(Connected, _state) >= 0)
            {
                _transferPending = true;
                _transferPartner = partner;
            }
        }
    }

    /// <summary>取次ぎ転送が成り立たなかった。ふつうの通話に戻す。</summary>
    private void ClearTransferPending(Line partner)
    {
        lock (_lock)
        {
            if (ReferenceEquals(_transferPartner, partner))
            {
                _transferPending = false;
                _transferPartner = null;
            }
        }
    }

    /// <summary>
    /// 通話の相手が、ほかの相手に替わった（取次ぎ転送の転送先の側。相手が、通話を引き継ぐ INVITE を送ってきた）。
    /// SIPUserAgent が、同じ音声のまま新しい通話に出て、前の通話を切る。
    /// </summary>
    private void OnCallReplaced(SIPRequest? invite)
    {
        lock (_holdLock)
        {
            lock (_lock)
            {
                if (Array.IndexOf(Connected, _state) < 0)
                {
                    return;
                }
                _remoteParty = invite?.Header.From?.FromURI?.ToString() ?? _remoteParty;
                _localHold = false;
                _remoteHold = false;
                _reassertHold = false;
                _transferPending = false;
                _dtmfReceived.Clear();
                if (_audio != null)
                {
                    _audio.Mode = SendMode.Tone;
                }
            }
            Log($"相手が替わった（取次ぎ転送）: {invite?.Header.From?.FromURI}");
            TryTransition(CallState.InCall, Connected);
        }
        // SIPUserAgent は、引き継ぎの INVITE に出る前に、前の相手を保留にする。その保留のやり取りと、新しい相手への
        // 返事が行き違うと、音の向きが「保留」のまま残り、新しい相手の音が出なくなることがある。
        // 落ち着いてから、新しい相手に「送り受けの両方」の向きを出し直して、そろえる。
        _ = Task.Run(async () =>
        {
            await Task.Delay(ReplacedSettleMs).ConfigureAwait(false);
            lock (_holdLock)
            {
                lock (_lock)
                {
                    if (Array.IndexOf(Connected, _state) < 0 || _localHold || Volatile.Read(ref _disposed) != 0)
                    {
                        return;
                    }
                }
                try
                {
                    _ua.TakeOffHold();
                }
                catch (Exception ex)
                {
                    // 行き違いで通話が終わっていた、など。
                    Log($"取次ぎ転送のあと、音の向きを出し直せなかった（{ex.Message}）");
                }
            }
        });
    }

    /// <summary>取次ぎ転送で相手が替わってから、音の向きを出し直すまでの長さ（ミリ秒）。</summary>
    private const int ReplacedSettleMs = 300;

    /// <summary>転送を頼まれた（相手から REFER が来た）。通話中なら受ける。</summary>
    private bool OnTransferRequested(SIPUserField? referTo, string? referredBy)
    {
        // SIP サーバーに登録している電話機は、その SIP サーバーを通す転送だけを受ける
        // （通話の相手に、よその宛先へ発信させられないように。2026-12-23 のレビュー）。
        // 取次ぎ転送（Replaces 付き）は、転送先の電話機を直接指すのがふつうなので受ける。どちらも、よその宛先にパスワードは使わない（PasswordFor）。
        var elsewhere = Owner.Account != null && !Owner.IsOwnServer(referTo?.URI) && referTo?.URI?.Headers?.Has("Replaces") != true;
        bool accept;
        lock (_lock)
        {
            // 自分自身への転送は受けない（自分にかけることになる）。
            accept = !elsewhere && Array.IndexOf(Connected, _state) >= 0 && _transferFromCallId == null
                && Volatile.Read(ref _disposed) == 0
                && !string.Equals(referTo?.URI?.ToString(), Uri, StringComparison.OrdinalIgnoreCase);
            if (accept)
            {
                _transferFromCallId = _ua.Dialogue?.CallId ?? "";
                _transferOriginGone = false;
            }
        }
        Log($"転送を頼まれた: {referTo?.URI}" + (accept ? "" : elsewhere ? "（自分の SIP サーバーでない宛先なので断った）" : "（今は受けられないので断った）"));
        return accept;
    }

    /// <summary>転送先につながった。これからの相手は転送先。</summary>
    private void OnTransferSucceeded(SIPUserField? target)
    {
        bool connected;
        lock (_holdLock)
        {
            lock (_lock)
            {
                connected = Array.IndexOf(Connected, _state) >= 0;
                _transferFromCallId = null;
                _transferOriginGone = false;
                _hangupAfterTransfer = false;
                if (connected)
                {
                    _remoteParty = target?.URI?.ToString() ?? _remoteParty;
                    _localHold = false;
                    _remoteHold = false;
                    _reassertHold = false;
                    _transferPending = false;
                    _dtmfReceived.Clear();
                    if (_audio != null)
                    {
                        _audio.Mode = SendMode.Tone;
                    }
                }
            }
            if (connected)
            {
                Log($"転送先につながった: {target?.URI}");
                ForgetUaHold();
                TryTransition(CallState.InCall, Connected);
                return;
            }
        }
        // 転送先へかけている間に、こちらは切っていた。転送先との通話も切る。
        Log($"転送先につながったが、もう切っていたので切る: {target?.URI}");
        try
        {
            _ua.Hangup();
        }
        catch (Exception)
        {
        }
    }

    /// <summary>転送先につながらなかったあと、元の相手の保留を解く返事を待つ長さの上限（ミリ秒）。</summary>
    private const int UnholdWaitMs = 1000;

    /// <summary>
    /// SIPUserAgent が覚えている保留の様子を消す（転送で相手が替わったとき）。SIPUserAgent は、転送先へかける間、元の相手を保留にし、
    /// つながったあともその印を残す。残っていると、新しい相手の保留・解除に「こちらも保留にしている」と返事をして、相手が保留のまま戻らない
    /// （2026-12-23。SIPSorcery 10.0.23。印を変える公開の手段は、再 INVITE を送る TakeOffHold しか無い）。
    /// </summary>
    private void ForgetUaHold()
    {
        const System.Reflection.BindingFlags any = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic;
        try
        {
            foreach (var name in new[] { nameof(SIPUserAgent.IsOnLocalHold), nameof(SIPUserAgent.IsOnRemoteHold) })
            {
                typeof(SIPUserAgent).GetProperty(name, any)!.SetValue(_ua, false);
            }
        }
        catch (Exception)
        {
            // SIPSorcery の作りが変わった。再 INVITE で直す。
        }
        if (_ua.IsOnLocalHold)
        {
            _ua.TakeOffHold();
        }
    }

    /// <summary>転送先につながらなかった。元の相手がまだいれば、その通話に戻る。</summary>
    private void OnTransferFailed(SIPUserField? target)
    {
        bool gone;
        bool hungUp;
        lock (_lock)
        {
            gone = _transferOriginGone;
            hungUp = _hangupAfterTransfer;
            _transferFromCallId = null;
            _transferOriginGone = false;
            _hangupAfterTransfer = false;
        }
        Log($"転送先につながらなかった: {target?.URI}");
        if (gone)
        {
            End("転送先につながらず、元の相手も切っていた", CallEndCause.Remote, Connected);
        }
        if (gone || hungUp)
        {
            // 元の通話を片付ける。SIPUserAgent は、このあと元の相手の保留を解こうとするので、その返事が来るのを待つ
            // （自分で切ったときは、相手に「保留が解けた→切れた」の順で届く。解ける前に切ると、相手は「転送が済んだ」と受け取る）。
            var wait = new UnholdWait(_ua.Dialogue?.CallId);
            lock (_lock) { _unholdWait = wait; }
            _ = Task.Run(async () =>
            {
                await Task.WhenAny(wait.Answered.Task, Task.Delay(UnholdWaitMs)).ConfigureAwait(false);
                // 返事への ACK が、切る（BYE）より先に出るように。
                await Task.Delay(50).ConfigureAwait(false);
                lock (_lock)
                {
                    if (ReferenceEquals(_unholdWait, wait))
                    {
                        _unholdWait = null;
                    }
                }
                ClearUa(wait.CallId);
            });
        }
    }

    /// <summary>
    /// 転送の進みの知らせ（NOTIFY）を受けた（転送を頼んだ側）。PBX は、転送先につながったかをこれで知らせる。
    /// つながったなら、こちらから切る。つながらなかったなら、通話は続く。
    /// </summary>
    private void OnTransferNotify(string? sipFrag)
    {
        var code = SipFrag.StatusOf(sipFrag);
        bool pending;
        lock (_lock) { pending = _transferPending; }
        Log($"転送の進み: {(code?.ToString() ?? "(読めない知らせ)")}");
        if (!pending || code == null)
        {
            return;
        }
        if (code is >= 200 and < 300)
        {
            if (End(TransferDone, CallEndCause.Transferred, Connected))
            {
                try
                {
                    _ua.Hangup();
                }
                catch (Exception)
                {
                }
            }
        }
        else if (code >= 300)
        {
            lock (_lock) { _transferPending = false; }
            Log($"転送先につながらなかった（{code}）。通話は続いている");
        }
    }

    /// <summary>今の（または最後の）通話で受けた DTMF（古い順。「123#」など）。</summary>
    public string ReceivedDtmf
    {
        get { lock (_lock) { return _dtmfReceived.ToString(); } }
    }

    /// <summary>DTMF に使える字か（0〜9・*・#・A〜D。小文字の a〜d も）。</summary>
    public static bool IsValidDtmf(string? digits)
    {
        if (digits is null or "" || digits.Length > MaxDtmfLength)
        {
            return false;
        }
        foreach (var c in digits)
        {
            if (DtmfKeyOf(c) < 0)
            {
                return false;
            }
        }
        return true;
    }

    private static int DtmfKeyOf(char c) =>
        DtmfKeys.IndexOf(c is >= 'a' and <= 'd' ? (char)(c - 'a' + 'A') : c);

    /// <summary>
    /// DTMF（プッシュ信号）を送る。0〜9・*・#・A〜D を 1〜64 字。送り終えたら戻る。
    /// 字がおかしければ ArgumentException、つながっていない・途中で通話が終わったら InvalidOperationException。
    /// </summary>
    public async Task SendDtmfAsync(string digits, CancellationToken cancel = default)
    {
        ThrowIfDisposed();
        if (digits is null)
        {
            throw new ArgumentNullException(nameof(digits));
        }
        if (!IsValidDtmf(digits))
        {
            throw new ArgumentException(
                $"DTMF に使えるのは 0〜9・*・#・A〜D を 1〜{MaxDtmfLength} 字です。", nameof(digits));
        }

        CallAudio? audio;
        lock (_lock)
        {
            if (Array.IndexOf(Connected, _state) < 0)
            {
                throw new InvalidOperationException($"電話機 {Number} は通話中ではないので、DTMF を送れません（今は {_state}）。");
            }
            audio = _audio;
        }
        if (audio == null)
        {
            throw new InvalidOperationException($"電話機 {Number} は通話中ではないので、DTMF を送れません。");
        }

        // 同時に頼まれても、順に送る（混ざらない）。
        await _dtmfGate.WaitAsync(cancel).ConfigureAwait(false);
        try
        {
            var upper = digits.ToUpperInvariant();
            Log($"DTMF を送る: {upper}");
            foreach (var c in digits)
            {
                try
                {
                    if (!audio.IsStopped)
                    {
                        // 1 字は最後まで送る（途中でやめると、相手に終わりが伝わらない）。やめるのは、字と字の間で。
                        cancel.ThrowIfCancellationRequested();
                        await audio.SendDtmfAsync((byte)DtmfKeyOf(c), CancellationToken.None).ConfigureAwait(false);
                        // 次の字との間を空ける（続けて同じ字を送っても、別の字として届く）。
                        await Task.Delay(60, cancel).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
                {
                }
                if (audio.IsStopped)
                {
                    throw new InvalidOperationException($"電話機 {Number} の通話が終わったので、DTMF を最後まで送れませんでした。");
                }
            }
        }
        finally
        {
            _dtmfGate.Release();
        }
    }

    /// <summary>
    /// 今の通話で受けた DTMF に、この並びが出てくるまで待つ。時間切れなら TimeoutException。
    /// </summary>
    public async Task<string> WaitForDtmfAsync(string digits, TimeSpan timeout, CancellationToken cancel = default)
    {
        if (digits is null)
        {
            throw new ArgumentNullException(nameof(digits));
        }
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        if (!IsValidDtmf(digits))
        {
            throw new ArgumentException(
                $"DTMF に使えるのは 0〜9・*・#・A〜D を 1〜{MaxDtmfLength} 字です。", nameof(digits));
        }

        var wanted = digits.ToUpperInvariant();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var got = ReceivedDtmf;
            if (got.Contains(wanted, StringComparison.Ordinal))
            {
                return got;
            }
            if (clock.Elapsed >= timeout)
            {
                throw new TimeoutException(
                    $"電話機 {Number} で {timeout.TotalSeconds:0.#} 秒待っても、DTMF「{wanted}」が届かなかった（届いたもの: 「{got}」）。");
            }
            await Task.Delay(20, cancel).ConfigureAwait(false);
        }
    }

    private void OnDtmf(CallAudio from, byte key)
    {
        lock (_lock)
        {
            if (!ReferenceEquals(from, _audio) || Array.IndexOf(Connected, _state) < 0)
            {
                // 前の通話のもの・つながっていないときのもの。
                return;
            }
            if (!_dtmfReceived.Append(key))
            {
                // フックフラッシュなど、字でないもの。
                return;
            }
        }
        Log($"DTMF を受けた: {DtmfKeys[key]}");
    }

    /// <summary>
    /// 状態が条件に合うまで待つ（もう合っていればすぐ戻る）。時間切れなら TimeoutException。
    /// </summary>
    public async Task<CallState> WaitForStateAsync(
        Func<CallState, bool> match, TimeSpan timeout, CancellationToken cancel = default)
    {
        if (match is null)
        {
            throw new ArgumentNullException(nameof(match));
        }
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }

        TaskCompletionSource<CallState> tcs;
        lock (_lock)
        {
            if (match(_state))
            {
                return _state;
            }
            tcs = new TaskCompletionSource<CallState>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, tcs));
        }

        try
        {
            return await tcs.Task.WaitAsync(timeout, cancel).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"電話機 {Number} が {timeout.TotalSeconds:0.#} 秒待っても望む状態にならなかった（今は {State}）。");
        }
        finally
        {
            lock (_lock) { _waiters.RemoveAll(w => w.Tcs == tcs); }
        }
    }

    /// <summary>状態がこれになるまで待つ。</summary>
    public Task<CallState> WaitForStateAsync(
        CallState state, TimeSpan timeout, CancellationToken cancel = default) =>
        WaitForStateAsync(s => s == state, timeout, cancel);

    /// <summary>SIPUserAgent から着信として渡された INVITE の Call-ID（最近のもの）。</summary>
    private readonly HashSet<string> _offered = new(StringComparer.Ordinal);
    private readonly Queue<string> _offeredOrder = new();
    private const int MaxRememberedOffers = 64;

    /// <summary>届くかを見張っている INVITE の Call-ID（最近のもの）。</summary>
    private readonly HashSet<string> _watched = new(StringComparer.Ordinal);
    private readonly Queue<string> _watchedOrder = new();

    /// <summary>INVITE が SIPUserAgent から渡されるのを待つ長さ（ミリ秒）。</summary>
    private const int InviteWatchMs = 300;

    /// <summary>掃除のあと、送り直された INVITE が渡されるのを待つ長さ（ミリ秒）。</summary>
    private const int InviteRetryWatchMs = 2500;

    /// <summary>
    /// 電話機がこの通話に割り当てた INVITE が、SIPUserAgent から着信として渡されるかを見張る。
    /// SIPUserAgent は、前の通話の残り（転送の行き違いなどで片付かなかったもの）があると、新しい INVITE を
    /// 黙って無視する。通話は待ち受けなのに、かけてきた相手には何も返らず、鳴りもしない。
    /// 渡されなければ、残りを片付ける（相手が送り直す INVITE で鳴る）。それでも渡されなければ、出られないと返す。
    /// </summary>
    internal void WatchInvite(SIPRequest invite)
    {
        var callId = invite.Header.CallId ?? "";
        lock (_lock)
        {
            if (_offered.Contains(callId) || !_watched.Add(callId))
            {
                return;
            }
            _watchedOrder.Enqueue(callId);
            while (_watchedOrder.Count > MaxRememberedOffers)
            {
                _watched.Remove(_watchedOrder.Dequeue());
            }
        }
        _ = Task.Run(async () =>
        {
            await Task.Delay(InviteWatchMs).ConfigureAwait(false);
            if (!Missed(callId))
            {
                return;
            }
            Log("着信を受け損ねた（前の通話の残りがあった）ので、通話を片付けた");
            try
            {
                if (_ua.IsCalling || _ua.IsRinging)
                {
                    _ua.Cancel();
                }
            }
            catch (Exception)
            {
            }
            ClearUa();
            await Task.Delay(InviteRetryWatchMs).ConfigureAwait(false);
            if (Missed(callId))
            {
                Log("着信を受けられなかった（今は出られないと返した）");
                Owner.RejectUnavailable(invite);
            }
        });

        bool Missed(string id)
        {
            lock (_lock)
            {
                return !_offered.Contains(id) && _state == CallState.Idle && Volatile.Read(ref _disposed) == 0;
            }
        }
    }

    private void OnIncomingCall(SIPUserAgent ua, SIPRequest invite)
    {
        var from = invite.Header.From?.FromURI?.ToString() ?? "(不明)";
        var callId = invite.Header.CallId ?? "";

        if (!string.IsNullOrEmpty(invite.Header.To?.ToTag) || Phone.HasReplaces(invite))
        {
            // 通話の続きの INVITE・通話を引き継ぐ INVITE は、新しい着信ではない
            // （相手の通話を持つ通話の SIPUserAgent が扱う。どの通話にも無ければ、電話機が断る）。
            return;
        }

        if (!Owner.AssignInvite(callId, this))
        {
            // ほかの通話が受ける・話し中で電話機が断る（ここでは何もしない）。
            return;
        }
        lock (_lock)
        {
            if (_offered.Add(callId))
            {
                _offeredOrder.Enqueue(callId);
                while (_offeredOrder.Count > MaxRememberedOffers)
                {
                    _offered.Remove(_offeredOrder.Dequeue());
                }
            }
        }

        // 受けると決めたあとで、自分で発信を始めていたら、断る。
        // 相手が「呼び出しを確かめる（100rel）」と言っているか。
        var reliable = invite.ToString().Contains("100rel", StringComparison.OrdinalIgnoreCase) && ua.PrackSupported;
        bool idle;
        lock (_lock)
        {
            idle = _state == CallState.Idle;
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
            Owner.RejectInvite(invite, from);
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
            Log($"着信: {from}（受けられなかった: {ex.Message}）");
            return;
        }

        lock (_lock)
        {
            if (_state != CallState.Idle)
            {
                // 受ける準備の間に、自分で発信を始めていた。
                uas.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
                return;
            }
            _pendingIncoming = uas;
            _remoteParty = from;
            _lastEndReason = null;
        }
        if (!TryTransition(CallState.RingingIn, CallState.Idle))
        {
            lock (_lock) { _pendingIncoming = null; }
            uas.Reject(SIPResponseStatusCodesEnum.BusyHere, null);
            return;
        }
        Log($"着信: {from}");
        uas.Progress(SIPResponseStatusCodesEnum.Ringing, null, null, null, null);
    }

    /// <summary>
    /// 通話 1 本ぶんの音声を作る。識別トーンを送り、受けた音を調べる。前の通話の音声は止める。
    /// </summary>
    private CallAudio CreateAudio()
    {
        var audio = new CallAudio(Owner.ToneHz, _engine.NewRecordingPath(Number), SentWave, ReceivedWave, _engine.BindAddress);
        audio.DtmfReceived += key => OnDtmf(audio, key);

        CallAudio? previous;
        lock (_lock)
        {
            audio.Port = _audioPort;
            previous = _audio;
            _audio = audio;
            _dtmfReceived.Clear();
        }
        previous?.Stop();
        return audio;
    }
    /// <summary>
    /// 状態が from のどれかなら、待ち受けに戻してわけを記録する。戻したら true。
    /// </summary>
    private bool End(string reason, CallEndCause cause, params CallState[] from)
    {
        Line? partner;
        lock (_lock)
        {
            if (Array.IndexOf(from, _state) < 0)
            {
                return false;
            }
            _lastEndReason = reason;
            _lastEndCause = cause;
            _endCount++;
            _currentCallId = null;
            _localHold = false;
            _remoteHold = false;
            _reassertHold = false;
            _transferPending = false;
            _transferFromCallId = null;
            _transferOriginGone = false;
            partner = _transferPartner;
            _transferPartner = null;
        }
        if (partner != null && reason != TransferDone)
        {
            // 取次ぎ転送が成り立つ前に、この枠の通話が終わった。もう一方の枠の通話は、ふつうの通話に戻す。
            partner.ClearTransferPending(this);
        }
        if (!TryTransition(CallState.Idle, from))
        {
            return false;
        }
        CallAudio? audio;
        lock (_lock) { audio = _audio; }
        audio?.Stop();
        Log(reason);
        return true;
    }

    /// <summary>状態が from のどれかなら next に変える。変えたら true。</summary>
    private bool TryTransition(CallState next, params CallState[] from)
    {
        CallState prev;
        List<TaskCompletionSource<CallState>>? done = null;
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
            Log($"StateChanged の聞き手が失敗した（{ex.Message}）");
        }
        return true;
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException($"電話機 {Number}");
        }
    }

    /// <summary>通話を片付ける（通話があれば切る）。通信そのものは、電話機が閉じる。</summary>
    internal async Task DisposeLineAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            bool connected, dialing;
            DialAttempt? attempt;
            Task dial;
            lock (_lock)
            {
                connected = Array.IndexOf(Connected, _state) >= 0;
                dialing = _state is CallState.Dialing or CallState.RingingOut;
                attempt = _dial;
            }
            lock (_dialLock) { dial = _lastDial; }
            var byes = Volatile.Read(ref _byesSent);
            var cancels = Volatile.Read(ref _cancelsSent);
            HangupCore();
            // 切ったすぐあとに片付けると、状態はもう待ち受けだが、取り消し（CANCEL）はまだ出ていないことがある
            // （切ると先に状態を戻し、CANCEL は DialCore があとから送る）。状態だけでなく、発信が取り消しの途中かも見る
            // （2026-12-21 の再レビュー。前は待たずに通信を閉じたので、相手は鳴り続けた）。
            dialing |= attempt is { CancelRequested: true } && !dial.IsCompleted;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            if (connected)
            {
                // 切断（BYE）は、頼んでから少し遅れて出ていく。出る前に通信を閉じると、相手は通話中のまま残る。
                while (Volatile.Read(ref _byesSent) == byes && clock.ElapsedMilliseconds < DisposeFlushMs)
                {
                    await Task.Delay(5).ConfigureAwait(false);
                }
            }
            else if (dialing)
            {
                // 発信の取り消し（CANCEL）も同じ。発信を進めている側（DialCore）が送るので、出ていくか、発信が終わるまで待つ
                // （2026-12-21 のレビュー。前は待たずに通信を閉じたので、相手は鳴り続けた）。
                while (Volatile.Read(ref _cancelsSent) == cancels && !dial.IsCompleted && clock.ElapsedMilliseconds < DisposeCancelMs)
                {
                    await Task.Delay(5).ConfigureAwait(false);
                }
            }
        }
        catch
        {
            // 片付けの途中の失敗は無視する。
        }
        CallAudio? last;
        lock (_lock) { last = _audio; }
        last?.Stop();
        _ua.Dispose();
    }
}
