using System.Diagnostics; // .NET Framework 4.8 では、Polyfill の TaskCompletionSource（引数なし）がここにある。
using System.Net;
using System.Net.Sockets;
using System.Xml;
using System.Xml.Linq;
using SIPSorcery.SIP;

namespace Kodama.Core;

/// <summary>
/// BLF キーのランプの状態。言い方は Asterisk の hint の状態（<c>core show hints</c> の Idle・Ringing・InUse）に合わせる。
/// </summary>
public enum BlfState
{
    /// <summary>まだ分からない（購読できていない・SIP サーバーがまだ知らせてこない）。</summary>
    Unknown,

    /// <summary>空き（Idle）。ランプは消える。</summary>
    Idle,

    /// <summary>呼び出し中（Ringing）。見張っている相手が鳴っている。ランプは点滅する。</summary>
    Ringing,

    /// <summary>使用中（InUse）。通話中・発信中・保留中。パーク保留の置き場なら、通話が置かれている。ランプは点く。</summary>
    InUse,
}

/// <summary>
/// BLF（Busy Lamp Field）キー 1 つ。SIP サーバーに、ある番号（内線やパーク保留の置き場）の様子を購読し、
/// 知らせ（NOTIFY）に合わせてランプの状態を変える。
/// SIP では SUBSCRIBE と NOTIFY の dialog イベント（RFC 4235）。Asterisk では、見張られる番号に hint が要る。
/// 購読できなかったとき・SIP サーバーが購読を終えたときは、間を置いて購読し直す。
/// どのメソッドも、どのスレッドから呼んでもよい。
/// </summary>
public sealed class BlfKey
{
    /// <summary>購読の期限として頼む長さ（秒）。期限の前に、購読し直す。</summary>
    public const int ExpirySeconds = 600;

    /// <summary>購読できなかったとき、やり直すまでの長さ。</summary>
    private static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(30);

    /// <summary>SUBSCRIBE の答えを待つ長さ。</summary>
    private static readonly TimeSpan AnswerTimeout = TimeSpan.FromSeconds(10);

    /// <summary>購読の取り消しの答えを待つ長さ。</summary>
    private static readonly TimeSpan UnsubscribeTimeout = TimeSpan.FromSeconds(1);

    /// <summary>1 回の購読で、認証などで頼み直す回数の上限。</summary>
    private const int MaxTries = 4;

    private const string DialogInfoNamespace = "urn:ietf:params:xml:ns:dialog-info";

    private readonly PhoneEngine _engine;
    private readonly SIPTransport _transport;
    private readonly SipAccount _account;
    private readonly Task<IPEndPoint> _server;
    private readonly object _lock = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly List<(Func<BlfState, bool> Match, TaskCompletionSource<BlfState> Tcs)> _waiters = new();
    private readonly Queue<string> _oldCallIds = new();
    private TaskCompletionSource<bool> _wake = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task _run = Task.CompletedTask;

    // 購読のダイアログ（Call-ID・タグ・CSeq）。購読し直すときは、新しく作る。
    private string _callId = CallProperties.CreateNewCallId();
    private string _fromTag = CallProperties.CreateNewTag();
    private string? _toTag;
    private int _cseq;
    private int _remoteCSeq = -1;
    private bool _subscribed;

    private BlfState _state = BlfState.Unknown;
    private string? _error;

    internal BlfKey(PhoneEngine engine, Phone owner, SIPTransport transport, SipAccount account, Task<IPEndPoint> server, string target)
    {
        _engine = engine;
        Owner = owner;
        _transport = transport;
        _account = account;
        _server = server;
        Target = target;
    }

    /// <summary>このキーを持つ電話機。</summary>
    public Phone Owner { get; }

    /// <summary>見張る番号（内線番号やパーク保留の置き場の番号）。</summary>
    public string Target { get; }

    /// <summary>ランプの状態。</summary>
    public BlfState State
    {
        get { lock (_lock) { return _state; } }
    }

    /// <summary>購読できていないわけ（購読できていれば null）。</summary>
    public string? Error
    {
        get { lock (_lock) { return _error; } }
    }

    /// <summary>購読できているか。</summary>
    public bool IsSubscribed
    {
        get { lock (_lock) { return _subscribed; } }
    }

    /// <summary>ランプの状態が変わるたびに呼ばれる（キー・前の状態・今の状態）。</summary>
    public event Action<BlfKey, BlfState, BlfState>? StateChanged;

    /// <summary>状態を画面などに出すときの言葉。</summary>
    public static string Text(BlfState state) => state switch
    {
        BlfState.Idle => "空き",
        BlfState.Ringing => "呼び出し中",
        BlfState.InUse => "使用中",
        _ => "不明",
    };

    /// <summary>ランプの状態が条件に合うまで待つ。時間までに合わなければ TimeoutException。</summary>
    public async Task<BlfState> WaitForStateAsync(Func<BlfState, bool> match, TimeSpan timeout, CancellationToken cancel = default)
    {
        if (match == null)
        {
            throw new ArgumentNullException(nameof(match));
        }
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        TaskCompletionSource<BlfState> tcs;
        lock (_lock)
        {
            if (match(_state))
            {
                return _state;
            }
            tcs = new TaskCompletionSource<BlfState>(TaskCreationOptions.RunContinuationsAsynchronously);
            _waiters.Add((match, tcs));
        }
        try
        {
            return await tcs.Task.WaitAsync(timeout, cancel).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException(
                $"電話機 {Owner.Number} の BLF {Target} が {timeout.TotalSeconds:0.#} 秒待っても望む状態にならなかった（今は {State}" +
                (Error is { } error ? $"。{error}" : "") + "）。");
        }
        finally
        {
            lock (_lock) { _waiters.RemoveAll(w => w.Tcs == tcs); }
        }
    }

    /// <summary>ランプの状態がこれになるまで待つ。</summary>
    public Task<BlfState> WaitForStateAsync(BlfState state, TimeSpan timeout, CancellationToken cancel = default) =>
        WaitForStateAsync(s => s == state, timeout, cancel);

    // ---- 購読 ----

    internal void Start() => _run = Task.Run(RunAsync);

    /// <summary>購読をやめる。購読できていれば、取り消し（期限 0 の SUBSCRIBE）を送って、答えを少し待つ。</summary>
    internal async Task StopAsync()
    {
        if (_stop.IsCancellationRequested)
        {
            return;
        }
        _stop.Cancel();
        try
        {
            await _run.ConfigureAwait(false);
        }
        catch
        {
            // 片付けの途中の失敗は無視する。
        }
        bool subscribed;
        lock (_lock) { subscribed = _subscribed; }
        if (subscribed && _server.Status == TaskStatus.RanToCompletion)
        {
            try
            {
                await SubscribeAsync(_server.Result, 0, UnsubscribeTimeout).ConfigureAwait(false);
            }
            catch
            {
                // 片付けの途中の失敗は無視する。
            }
        }
        lock (_lock) { _subscribed = false; }
        SetState(BlfState.Unknown, null);
    }

    private async Task RunAsync()
    {
        IPEndPoint server;
        try
        {
            // 場所が分かるのを待つ。やめるように言われたら、待つのもやめる（2026-12-21 のレビュー。前は打ち切れず、StopAsync が終わらなかった）。
            var stopped = Task.Delay(Timeout.Infinite, _stop.Token);
            if (await Task.WhenAny(_server, stopped).ConfigureAwait(false) != _server)
            {
                return;
            }
            server = await _server.ConfigureAwait(false);
        }
        catch (Exception)
        {
            if (!_stop.IsCancellationRequested)
            {
                Fail($"SIP サーバーの場所（{_account.Server}）が分からない", retry: false);
            }
            return;
        }
        var token = _stop.Token;
        while (!token.IsCancellationRequested)
        {
            TaskCompletionSource<bool> wake;
            lock (_lock)
            {
                wake = _wake = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            int? granted;
            try
            {
                granted = await SubscribeAsync(server, ExpirySeconds, AnswerTimeout).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Fail($"購読を頼めなかった（{ex.Message}）", retry: true);
                granted = null;
            }
            if (token.IsCancellationRequested)
            {
                return;
            }
            // 期限の 8 割で購読し直す。購読できなかったときは、間を置いてやり直す。
            var next = granted is { } seconds
                ? TimeSpan.FromSeconds(Math.Max(1, seconds * 0.8))
                : RetryDelay;
            try
            {
                await Task.WhenAny(Task.Delay(next, token), wake.Task).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>
    /// SUBSCRIBE を送り、答えまで扱う（認証・期限が短すぎるとの答え・知らない購読との答え）。
    /// 購読できたら、SIP サーバーが認めた期限（秒）を返す。できなければ null（わけは Error）。
    /// </summary>
    private async Task<int?> SubscribeAsync(IPEndPoint server, int expires, TimeSpan answerTimeout)
    {
        var request = BuildSubscribe(expires);
        for (var tries = 1; ; tries++)
        {
            var response = await SendAsync(request, server, answerTimeout).ConfigureAwait(false);
            if (expires == 0)
            {
                return response is { StatusCode: >= 200 and <= 299 } ? 0 : null;
            }
            if (response == null)
            {
                Fail("SIP サーバーから答えが無い", retry: true);
                return null;
            }
            var status = response.Status;
            if (response.StatusCode is >= 200 and <= 299)
            {
                bool first;
                lock (_lock)
                {
                    _toTag ??= response.Header.To?.ToTag;
                    first = !_subscribed;
                    _subscribed = true;
                    _error = null;
                }
                var granted = response.Header.Expires > 0 ? (int)Math.Min(response.Header.Expires, int.MaxValue) : expires;
                if (first)
                {
                    _engine.Log(Owner.Number, $"BLF {Target}: 購読した（期限 {granted} 秒）");
                }
                return granted;
            }
            if (tries >= MaxTries)
            {
                Fail($"{(int)status} {response.ReasonPhrase}", retry: true);
                return null;
            }
            if (status is SIPResponseStatusCodesEnum.Unauthorised or SIPResponseStatusCodesEnum.ProxyAuthenticationRequired
                && response.Header.HasAuthenticationHeader)
            {
                request = request.DuplicateAndAuthenticate(response.Header.AuthenticationHeaders, _account.User, _account.Password);
                lock (_lock) { _cseq = Math.Max(_cseq, request.Header.CSeq); }
                continue;
            }
            if (status == SIPResponseStatusCodesEnum.IntervalTooBrief && response.Header.MinExpires > 0)
            {
                expires = (int)Math.Min(response.Header.MinExpires, int.MaxValue);
                request = BuildSubscribe(expires);
                continue;
            }
            if (status == SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist)
            {
                // SIP サーバーが購読を忘れた（再起動など）。新しく購読し直す。
                Renew();
                request = BuildSubscribe(expires);
                continue;
            }
            Fail($"{(int)status} {response.ReasonPhrase}", retry: true);
            return null;
        }
    }

    private SIPRequest BuildSubscribe(int expires)
    {
        var target = SIPURI.ParseSIPURI($"sip:{Target}@{_account.Server}");
        var from = SIPURI.ParseSIPURI($"sip:{_account.User}@{_account.Server}");
        lock (_lock)
        {
            var request = SIPRequest.GetRequest(
                SIPMethodsEnum.SUBSCRIBE, target,
                new SIPToHeader(null, target.CopyOf(), _toTag),
                new SIPFromHeader(null, from, _fromTag));
            request.Header.CallId = _callId;
            request.Header.CSeq = ++_cseq;
            request.Header.Expires = expires;
            request.Header.Event = "dialog";
            request.Header.Accept = "application/dialog-info+xml";
            request.Header.Contact = new List<SIPContactHeader> { SIPContactHeader.GetDefaultSIPContactHeader(SIPSchemesEnum.sip) };
            return request;
        }
    }

    private async Task<SIPResponse?> SendAsync(SIPRequest request, IPEndPoint server, TimeSpan answerTimeout)
    {
        var answer = new TaskCompletionSource<SIPResponse?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var transaction = new SIPNonInviteTransaction(_transport, request, new SIPEndPoint(SIPProtocolsEnum.udp, server));
        transaction.NonInviteTransactionFinalResponseReceived += (_, _, _, response) =>
        {
            answer.TrySetResult(response);
            return Task.FromResult(SocketError.Success);
        };
        transaction.NonInviteTransactionFailed += (_, _) => answer.TrySetResult(null);
        transaction.SendRequest();
        var done = await Task.WhenAny(answer.Task, Task.Delay(answerTimeout)).ConfigureAwait(false);
        return done == answer.Task ? answer.Task.Result : null;
    }

    /// <summary>新しい購読にする（Call-ID とタグを作り直す）。前の Call-ID の知らせは、受けても無視する。</summary>
    private void Renew()
    {
        lock (_lock)
        {
            _oldCallIds.Enqueue(_callId);
            while (_oldCallIds.Count > 8)
            {
                _oldCallIds.Dequeue();
            }
            _callId = CallProperties.CreateNewCallId();
            _fromTag = CallProperties.CreateNewTag();
            _toTag = null;
            _remoteCSeq = -1;
            _subscribed = false;
        }
    }

    /// <summary>SIP サーバーの場所がまだ分からない（分かるまで、電話機が引き直す）。購読できないわけだけを出す。</summary>
    internal void ServerUnknown(string why)
    {
        if (!_stop.IsCancellationRequested)
        {
            Fail(why, retry: true);
        }
    }

    private void Fail(string why, bool retry)
    {
        bool changed;
        lock (_lock)
        {
            changed = _error != why;
            _error = why;
        }
        // 次は新しい購読として頼む（前の購読が SIP サーバーに残っていても、期限で消える）。
        Renew();
        if (changed)
        {
            _engine.Log(Owner.Number, $"BLF {Target}: 購読できなかった（{why}）" +
                (retry ? $"。{RetryDelay.TotalSeconds:0} 秒ごとにやり直す" : ""));
        }
        SetState(BlfState.Unknown, why);
    }

    // ---- 知らせ（NOTIFY） ----

    /// <summary>この Call-ID の知らせが、このキーのもの（今か前の購読）か。</summary>
    internal bool Matches(string callId)
    {
        lock (_lock) { return callId == _callId || _oldCallIds.Contains(callId); }
    }

    /// <summary>届いた知らせを扱う（返事は電話機がもう返している）。</summary>
    internal void OnNotify(SIPRequest notify)
    {
        string subscriptionState;
        lock (_lock)
        {
            if (notify.Header.CallId != _callId || notify.Header.CSeq <= _remoteCSeq)
            {
                return; // 前の購読の知らせか、同じ知らせの再送。
            }
            _remoteCSeq = notify.Header.CSeq;
            _toTag ??= notify.Header.From?.FromTag;
            subscriptionState = notify.Header.SubscriptionState ?? "";
        }

        var body = notify.Body;
        if (!string.IsNullOrWhiteSpace(body))
        {
            var state = ParseDialogInfo(body);
            if (state is { } s)
            {
                SetState(s, null);
            }
            else
            {
                _engine.Log(Owner.Number, $"BLF {Target}: 知らせの中身（dialog-info）が読めなかった");
            }
        }

        if (subscriptionState.TrimStart().StartsWith("terminated", StringComparison.OrdinalIgnoreCase))
        {
            if (_stop.IsCancellationRequested)
            {
                return;
            }
            _engine.Log(Owner.Number, $"BLF {Target}: SIP サーバーが購読を終えた（{subscriptionState.Trim()}）。購読し直す");
            Renew();
            SetState(BlfState.Unknown, null);
            TaskCompletionSource<bool> wake;
            lock (_lock) { wake = _wake; }
            wake.TrySetResult(true);
        }
    }

    /// <summary>
    /// dialog-info（RFC 4235）の中身を、ランプの状態にする。読めなければ null。
    /// ・confirmed の dialog がある → 使用中（保留中も使用中）
    /// ・早い段階（trying・proceeding・early）の dialog がある → 着信側（recipient）なら呼び出し中、発信側なら使用中
    /// ・dialog が無いか、どれも terminated → 空き
    /// </summary>
    public static BlfState? ParseDialogInfo(string body)
    {
        XDocument doc;
        try
        {
            doc = XDocument.Parse(body);
        }
        catch (XmlException)
        {
            return null;
        }
        var root = doc.Root;
        if (root == null || root.Name.LocalName != "dialog-info")
        {
            return null;
        }
        var ringing = false;
        var inUse = false;
        foreach (var dialog in root.Elements().Where(e => e.Name.LocalName == "dialog"))
        {
            var state = dialog.Elements().FirstOrDefault(e => e.Name.LocalName == "state")?.Value.Trim().ToLowerInvariant() ?? "";
            var direction = ((string?)dialog.Attribute("direction") ?? "").Trim().ToLowerInvariant();
            switch (state)
            {
                case "confirmed":
                    inUse = true;
                    break;
                case "trying" or "proceeding" or "early":
                    if (direction == "recipient")
                    {
                        ringing = true;
                    }
                    else
                    {
                        inUse = true;
                    }
                    break;
            }
        }
        // 鳴っていて、ほかの通話もしている（通話中の着信）ときは、鳴っていることを先に見せる。
        return ringing ? BlfState.Ringing : inUse ? BlfState.InUse : BlfState.Idle;
    }

    private void SetState(BlfState state, string? error)
    {
        BlfState before;
        List<TaskCompletionSource<BlfState>> done = new();
        lock (_lock)
        {
            before = _state;
            _state = state;
            if (error != null)
            {
                _error = error;
            }
            if (before == state)
            {
                return;
            }
            foreach (var w in _waiters.Where(w => w.Match(state)).ToList())
            {
                _waiters.Remove(w);
                done.Add(w.Tcs);
            }
        }
        foreach (var tcs in done)
        {
            tcs.TrySetResult(state);
        }
        if (state != BlfState.Unknown)
        {
            _engine.Log(Owner.Number, $"BLF {Target}: {Text(state)}");
        }
        try
        {
            StateChanged?.Invoke(this, before, state);
        }
        catch (Exception)
        {
            // 見ている側の失敗で、購読を止めない。
        }
    }
}
