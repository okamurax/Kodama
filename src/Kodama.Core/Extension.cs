using System.Diagnostics; // .NET Framework 4.8 では、Polyfill の TaskCompletionSource（引数なし）がここにある。
using System.Net;
using Kodama.Core.Audio;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace Kodama.Core;

/// <summary>
/// 内線 1 台（電話機 1 台）。自分の SIP のポートを 1 つ持ち、回線（同時にできる通話）を 1 本以上持つ。
/// 発信・応答・切断などは回線（<see cref="Lines"/>）ごとにできる。この型の同じ名前のメソッドは、回線 1 への近道。
/// どのメソッドも、どのスレッドから呼んでもよい。
/// </summary>
public sealed class Extension : IAsyncDisposable
{
    /// <summary>内線番号に使える長さの上限。</summary>
    public const int MaxNumberLength = 32;

    /// <summary>内線 1 台に持てる回線の数の上限。</summary>
    public const int MaxLines = 8;

    /// <summary>1 回に送れる DTMF の数の上限。</summary>
    public const int MaxDtmfLength = Line.MaxDtmfLength;

    /// <summary>覚えておく、受けた DTMF の数の上限（越えたら古いものから捨てる）。</summary>
    public const int MaxReceivedDtmf = Line.MaxReceivedDtmf;

    /// <summary>覚えておく INVITE の判断の数（再送に同じ答えを返すため）。</summary>
    private const int MaxRememberedInvites = 64;

    private readonly PhoneEngine _engine;
    private readonly SIPTransport _transport;
    private readonly Line[] _lines;
    private readonly object _lock = new();

    /// <summary>INVITE（Call-ID）ごとの判断。受ける回線の番号。話し中で断るなら -1。</summary>
    private readonly Dictionary<string, int> _inviteDecisions = new(StringComparer.Ordinal);
    private readonly Queue<string> _inviteOrder = new();
    private int _toneHz;
    private int _disposed;

    private readonly SIPRegistrationUserAgent? _registration;
    private readonly List<TaskCompletionSource<bool>> _registrationWaiters = new();
    private readonly TaskCompletionSource _unregistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RegistrationState _registrationState;
    private string? _registrationError;

    /// <summary>PBX のアカウント。PBX に登録しない内線なら null。</summary>
    public SipAccount? Account { get; }

    /// <summary>PBX への登録の状態。</summary>
    public RegistrationState Registration
    {
        get { lock (_lock) { return _registrationState; } }
    }

    /// <summary>登録できなかったわけ（状態が Failed のとき）。</summary>
    public string? RegistrationError
    {
        get { lock (_lock) { return _registrationError; } }
    }

    /// <summary>
    /// PBX への登録の結果が出るまで待つ。登録できたら true、できなかったら false（わけは RegistrationError）。
    /// 時間までに結果が出なければ TimeoutException。アカウントの無い内線では InvalidOperationException。
    /// </summary>
    public async Task<bool> WaitForRegistrationAsync(TimeSpan timeout, CancellationToken cancel = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
        if (timeout < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "待つ時間が負です。");
        }
        var waiter = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_lock)
        {
            switch (_registrationState)
            {
                case RegistrationState.None:
                    throw new InvalidOperationException($"内線 {Number} には PBX のアカウントが無いので、登録しません。");
                case RegistrationState.Registered:
                    return true;
                case RegistrationState.Failed:
                    return false;
            }
            _registrationWaiters.Add(waiter);
        }
        try
        {
            return await waiter.Task.WaitAsync(timeout, cancel).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            throw new TimeoutException($"内線 {Number} の PBX への登録の結果が、{timeout.TotalSeconds:0.#} 秒待っても出ません。");
        }
        finally
        {
            lock (_lock) { _registrationWaiters.Remove(waiter); }
        }
    }

    private void SetRegistration(RegistrationState state, string? error, string text)
    {
        TaskCompletionSource<bool>[] waiters;
        lock (_lock)
        {
            if (_registrationState == state && _registrationError == error)
            {
                return;
            }
            _registrationState = state;
            _registrationError = error;
            waiters = state == RegistrationState.Registering ? [] : _registrationWaiters.ToArray();
            if (waiters.Length > 0)
            {
                _registrationWaiters.Clear();
            }
        }
        _engine.Log(Number, text);
        foreach (var waiter in waiters)
        {
            waiter.TrySetResult(state == RegistrationState.Registered);
        }
    }

    /// <summary>アカウントの中身を確かめる。おかしければ ArgumentException。</summary>
    internal static void ValidateAccount(SipAccount account)  // SipAccount.Validate から呼ぶ
    {
        // ホスト名・IP アドレス・ポートに使う字だけ（空白や改行などが SIP のメッセージに混ざらないように）。
        if (string.IsNullOrWhiteSpace(account.Server) || account.Server.Length > SipAccount.MaxServerLength
            || !account.Server.All(c => NetFx.IsAsciiLetterOrDigit(c) || c is '.' or '-' or ':' or '[' or ']')
            || !PhoneEngine.IsValidHostPort(account.Server))
        {
            throw new ArgumentException("PBX の場所は、ホスト名か IP アドレス（ポートを付けるなら「ホスト:ポート」）で書いてください。", nameof(account));
        }
        if (!IsValidNumber(account.User))
        {
            throw new ArgumentException($"PBX のユーザー名に使えるのは、英数字と * # . _ + - を 1〜{MaxNumberLength} 字です。", nameof(account));
        }
        if (account.Password == null || account.Password.Length > SipAccount.MaxPasswordLength)
        {
            throw new ArgumentException($"PBX のパスワードは {SipAccount.MaxPasswordLength} 字までです。", nameof(account));
        }
        if (account.ExpirySeconds is < SipAccount.MinExpirySeconds or > SipAccount.MaxExpirySeconds)
        {
            throw new ArgumentException(
                $"登録の期限は {SipAccount.MinExpirySeconds}〜{SipAccount.MaxExpirySeconds} 秒です。", nameof(account));
        }
    }

    /// <summary>内線番号。</summary>
    public string Number { get; }

    /// <summary>SIP を待ち受けている UDP のポート。</summary>
    public int Port { get; }

    /// <summary>この内線へ直接かけるときの URI（sip:番号@アドレス:ポート）。</summary>
    public string Uri { get; }

    /// <summary>回線（1 本以上）。Lines[0] が回線 1。</summary>
    public IReadOnlyList<Line> Lines => _lines;

    /// <summary>待ち受け中の回線のうち、番号のいちばん若いもの。どれも使っていれば null。</summary>
    public Line? FreeLine => Array.Find(_lines, l => l.State == ExtensionState.Idle);

    /// <summary>
    /// この内線が通話で送る識別トーンの高さ（Hz）。Tones.Table のどれか。次の通話から効く。
    /// 相手の内線は、この高さの音が聞こえるかで、この内線の音が届いているかを確かめる。
    /// </summary>
    public int ToneHz
    {
        get => Volatile.Read(ref _toneHz);
        set
        {
            if (!Tones.IsValid(value))
            {
                throw new ArgumentOutOfRangeException(
                    nameof(value), value, "識別トーンに使える高さは " + string.Join("・", Tones.Table) + " Hz です。");
            }
            Volatile.Write(ref _toneHz, value);
        }
    }

    /// <summary>内線番号に使える字か（英数字と * # . _ + - を 1〜32 字）。</summary>
    public static bool IsValidNumber(string? number)
    {
        if (number is null or "" || number.Length > MaxNumberLength)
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

    /// <summary>DTMF に使える字か（0〜9・*・#・A〜D。小文字の a〜d も）。</summary>
    public static bool IsValidDtmf(string? digits) => Line.IsValidDtmf(digits);

    internal Extension(PhoneEngine engine, string number, int port, int toneHz, int lines, SipAccount? account = null)
    {
        _engine = engine;
        Number = number;
        _toneHz = toneHz;
        Account = account;

        // 先にポートを取る（取れなければ、ここで例外になり、何も残らない）。
        SIPUDPChannel channel;
        try
        {
            channel = new SIPUDPChannel(new IPEndPoint(engine.BindAddress, port));
        }
        catch (Exception ex) when (ex is ApplicationException or System.Net.Sockets.SocketException)
        {
            throw new InvalidOperationException(
                $"内線 {number} の SIP のポート（{new IPEndPoint(engine.BindAddress, port)}）を開けません。ほかで使われていないか確かめてください。", ex);
        }
        _transport = new SIPTransport();
        _transport.AddSIPChannel(channel);
        Port = channel.Port;
        Uri = $"sip:{number}@{new IPEndPoint(engine.BindAddress, Port)}";

        _transport.SIPRequestInTraceEvent += (_, remote, req) => _engine.Trace(Number, false, remote.ToString(), req.ToString());
        _transport.SIPRequestOutTraceEvent += (_, remote, req) => _engine.Trace(Number, true, remote.ToString(), req.ToString());
        _transport.SIPResponseInTraceEvent += (_, remote, resp) => _engine.Trace(Number, false, remote.ToString(), resp.ToString());
        _transport.SIPResponseOutTraceEvent += (_, remote, resp) => _engine.Trace(Number, true, remote.ToString(), resp.ToString());
        _transport.SIPTransportRequestReceived += OnTransportRequest;

        _lines = new Line[lines];
        for (var i = 0; i < lines; i++)
        {
            _lines[i] = new Line(engine, this, _transport, i);
        }
        _lines[0].StateChanged += (_, from, to) => StateChanged?.Invoke(this, from, to);

        if (account != null)
        {
            // PBX に登録する。期限の前の登録し直しと、失敗したときのやり直しは、SIPRegistrationUserAgent がする。
            _registrationState = RegistrationState.Registering;
            _registration = new SIPRegistrationUserAgent(
                _transport, account.User, account.Password, account.Server, account.ExpirySeconds,
                RegisterTimeoutSeconds, RegisterRetrySeconds, RegisterAttempts, true, true);
            _registration.RegistrationSuccessful += (_, _) =>
                SetRegistration(RegistrationState.Registered, null, $"PBX に登録した（{account}）");
            _registration.RegistrationFailed += (_, response, error) => OnRegistrationFailed(response, error, false);
            _registration.RegistrationTemporaryFailure += (_, response, error) => OnRegistrationFailed(response, error, true);
            _registration.RegistrationRemoved += (_, _) => _unregistered.TrySetResult();
            _engine.Log(Number, $"PBX に登録を頼む（{account}）");
            _ = StartRegistrationAsync(account);
        }
    }

    /// <summary>
    /// PBX の場所（IP アドレスとポート）を先に調べてから、登録を始める。
    /// SIPRegistrationUserAgent に名前を引かせると、SIP の答えを処理するスレッドを止めて待つので、
    /// 内線が多いときに全体が遅くなる。場所を渡しておけば、引かない。
    /// </summary>
    private async Task StartRegistrationAsync(SipAccount account)
    {
        try
        {
            var endPoint = await ResolveServerAsync(account.Server, _engine.BindAddress.AddressFamily).ConfigureAwait(false);
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }
            _registration!.OutboundProxy = new SIPEndPoint(SIPProtocolsEnum.udp, endPoint);
            _registration.Start();
        }
        catch (Exception ex)
        {
            SetRegistration(RegistrationState.Failed, $"PBX の場所（{account.Server}）が分からない",
                $"PBX に登録できなかった（PBX の場所 {account.Server} が分からない: {ex.Message}）");
        }
    }

    /// <summary>「ホスト」「ホスト:ポート」を、IP アドレスとポートにする（ポートを省けば 5060）。</summary>
    internal static async Task<IPEndPoint> ResolveServerAsync(string server, System.Net.Sockets.AddressFamily family)
    {
        const int defaultPort = 5060;
        if (NetFx.TryParseIPEndPoint(server, out var literal))
        {
            return literal.Port == 0 ? new IPEndPoint(literal.Address, defaultPort) : literal;
        }
        var host = server;
        var port = defaultPort;
        var colon = server.LastIndexOf(':');
        if (colon > 0)
        {
            host = server[..colon];
            port = int.Parse(server[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        }
        var addresses = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false);
        var address = Array.Find(addresses, a => a.AddressFamily == family)
            ?? throw new InvalidOperationException("待ち受けているアドレスと同じ種類（IPv4・IPv6）のアドレスが無い");
        return new IPEndPoint(address, port);
    }

    /// <summary>登録の答えを待つ長さ（秒）。</summary>
    private const int RegisterTimeoutSeconds = 5;

    /// <summary>登録に失敗してから、やり直すまでの長さ（秒）。</summary>
    private const int RegisterRetrySeconds = 10;

    /// <summary>登録を試す回数。</summary>
    private const int RegisterAttempts = 3;

    /// <summary>登録を取り消すのを待つ長さ（ミリ秒）。</summary>
    private const int UnregisterWaitMs = 1000;

    private void OnRegistrationFailed(SIPResponse? response, string? error, bool willRetry)
    {
        var why = response != null
            ? $"{(int)response.Status} {response.ReasonPhrase}"
            : string.IsNullOrWhiteSpace(error) ? "PBX から答えが無い" : error;
        SetRegistration(RegistrationState.Failed, why,
            $"PBX に登録できなかった（{why}）" + (willRetry ? "。あとでやり直す" : ""));
    }

    // ---- 回線 1 への近道 ----

    /// <summary>回線 1 の状態。</summary>
    public ExtensionState State => _lines[0].State;

    /// <summary>回線 1 の、今の（または最後の）通話の相手。まだ無ければ null。</summary>
    public string? RemoteParty => _lines[0].RemoteParty;

    /// <summary>回線 1 の、最後の通話・発信・着信が終わったわけ。まだ無ければ null。</summary>
    public string? LastEndReason => _lines[0].LastEndReason;

    /// <summary>回線 1 の、今の（または最後の）通話の音声の様子。まだ通話していなければ null。</summary>
    public AudioStatus? Audio => _lines[0].Audio;

    /// <summary>回線 1 の、今の（または最後の）通話で受けた DTMF。</summary>
    public string ReceivedDtmf => _lines[0].ReceivedDtmf;

    /// <summary>回線 1 の状態が変わるたびに呼ばれる（内線・前の状態・今の状態）。</summary>
    public event Action<Extension, ExtensionState, ExtensionState>? StateChanged;

    /// <summary>回線 1 で発信する（<see cref="Line.Dial"/>）。</summary>
    public Task<bool> Dial(string destination) => _lines[0].Dial(destination);

    /// <summary>回線 1 で鳴っている着信に出る。</summary>
    public Task AnswerAsync() => _lines[0].AnswerAsync();

    /// <summary>回線 1 を切る。</summary>
    public Task HangupAsync() => _lines[0].HangupAsync();

    /// <summary>回線 1 の通話を保留にする。</summary>
    public Task HoldAsync() => _lines[0].HoldAsync();

    /// <summary>回線 1 の保留を解く。</summary>
    public Task ResumeAsync() => _lines[0].ResumeAsync();

    /// <summary>回線 1 の通話の相手を、ほかの発信先へ転送する（ブラインド転送）。</summary>
    public Task<bool> TransferAsync(string destination, TimeSpan? timeout = null, CancellationToken cancel = default) =>
        _lines[0].TransferAsync(destination, timeout, cancel);

    /// <summary>回線 1 の通話で DTMF を送る。</summary>
    public Task SendDtmfAsync(string digits, CancellationToken cancel = default) => _lines[0].SendDtmfAsync(digits, cancel);

    /// <summary>回線 1 の通話で、この並びの DTMF が届くまで待つ。</summary>
    public Task<string> WaitForDtmfAsync(string digits, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForDtmfAsync(digits, timeout, cancel);

    /// <summary>回線 1 の状態が条件に合うまで待つ。</summary>
    public Task<ExtensionState> WaitForStateAsync(
        Func<ExtensionState, bool> match, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForStateAsync(match, timeout, cancel);

    /// <summary>回線 1 の状態がこれになるまで待つ。</summary>
    public Task<ExtensionState> WaitForStateAsync(
        ExtensionState state, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForStateAsync(state, timeout, cancel);

    /// <summary>回線 1 で、この高さのトーンが聞こえるまで待つ（null なら、聞こえなくなるまで）。</summary>
    public Task<AudioStatus?> WaitForToneAsync(int? hz, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForToneAsync(hz, timeout, cancel);

    /// <summary>回線 1 で、相手の内線の識別トーンが聞こえるまで待つ。</summary>
    public Task<AudioStatus?> WaitToHearAsync(Extension other, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitToHearAsync(other, timeout, cancel);

    // ---- 着信の振り分け ----

    /// <summary>INVITE に、通話を引き継ぐ頼み（Replaces）が付いているか。</summary>
    internal static bool HasReplaces(SIPRequest request) => ReplacesCallId(request) != null;

    /// <summary>INVITE の Replaces の Call-ID。無ければ null。</summary>
    internal static string? ReplacesCallId(SIPRequest request)
    {
        foreach (var raw in request.ToString().Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
            {
                // ヘッダーの終わり。
                break;
            }
            if (line.StartsWith("Replaces:", StringComparison.OrdinalIgnoreCase))
            {
                var value = line["Replaces:".Length..];
                var end = value.IndexOf(';');
                var callId = (end < 0 ? value : value[..end]).Trim();
                return callId.Length > 0 ? callId : null;
            }
        }
        return null;
    }

    /// <summary>
    /// 新しい INVITE を、どの回線が受けるかを、Call-ID ごとに 1 回だけ決める。
    /// 同じ INVITE は、どの回線の SIPUserAgent にも、内線の受け取りにも届く。別々のときの状態で別々に決めると、
    /// 断ったのに受ける・2 本の回線で受ける、ということが起きるので、先に見たところの決めたとおりにする。
    /// asker がこの INVITE を受ける回線なら true。asker が null なら、どれかの回線が受けるとき true。
    /// </summary>
    internal bool AssignInvite(string callId, Line? asker)
    {
        lock (_lock)
        {
            if (!_inviteDecisions.TryGetValue(callId, out var index))
            {
                index = -1;
                if (Volatile.Read(ref _disposed) == 0)
                {
                    index = Array.FindIndex(_lines, l => l.State == ExtensionState.Idle);
                }
                RememberInvite(callId, index);
            }
            return asker == null ? index >= 0 : index == asker.Index;
        }
    }

    /// <summary>受けると決めた INVITE を、やはり断る（受ける準備の間に、その回線が使われた）。</summary>
    internal void RejectInvite(SIPRequest invite, string from)
    {
        lock (_lock) { RememberInvite(invite.Header.CallId ?? "", -1); }
        _ = SendBusyAsync(invite, from);
    }

    private void RememberInvite(string callId, int index)
    {
        if (!_inviteDecisions.ContainsKey(callId))
        {
            _inviteOrder.Enqueue(callId);
            while (_inviteOrder.Count > MaxRememberedInvites)
            {
                _inviteDecisions.Remove(_inviteOrder.Dequeue());
            }
        }
        _inviteDecisions[callId] = index;
    }

    /// <summary>
    /// 内線に届いた要求。SIPUserAgent が返事をしない INVITE に、ここで返事をする。
    /// ・空いている回線が無いときの新しい INVITE（SIPUserAgent は通話中の INVITE に何も返さない）→ 話し中（486）。
    /// ・こちらに無い通話の続きの INVITE（もう切った通話への保留・解除など）→ 481。
    /// ・こちらに無い通話を引き継ぐ INVITE（Replaces）→ 481。
    /// </summary>
    private Task OnTransportRequest(SIPEndPoint local, SIPEndPoint remote, SIPRequest request)
    {
        if (request.Method != SIPMethodsEnum.INVITE)
        {
            return Task.CompletedTask;
        }
        var callId = request.Header.CallId ?? "";
        var from = request.Header.From?.FromURI?.ToString() ?? "(不明)";

        if (!string.IsNullOrEmpty(request.Header.To?.ToTag))
        {
            if (Array.Exists(_lines, l => l.HasDialog(callId)))
            {
                return Task.CompletedTask;
            }
            _engine.Log(Number, $"知らない通話の続きの INVITE を断った: {from}");
            return SendResponseAsync(request, SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist);
        }

        var replaces = ReplacesCallId(request);
        if (replaces != null)
        {
            if (Array.Exists(_lines, l => l.HasDialog(replaces)))
            {
                return Task.CompletedTask;
            }
            _engine.Log(Number, $"こちらに無い通話を引き継ぐ INVITE を断った: {from}");
            return SendResponseAsync(request, SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist);
        }

        if (!AssignInvite(callId, null))
        {
            return SendBusyAsync(request, from);
        }
        // 受けると決めた回線に、この INVITE が本当に届くかを見張る（SIPUserAgent が黙って無視することがある）。
        int index;
        lock (_lock) { index = _inviteDecisions.GetValueOrDefault(callId, -1); }
        if (index >= 0)
        {
            _lines[index].WatchInvite(request);
        }
        return Task.CompletedTask;
    }

    /// <summary>回線が受け損ねた INVITE に、今は出られないと返す。</summary>
    internal void RejectUnavailable(SIPRequest invite)
    {
        lock (_lock) { RememberInvite(invite.Header.CallId ?? "", -1); }
        _ = SendResponseAsync(invite, SIPResponseStatusCodesEnum.TemporarilyUnavailable);
    }

    private async Task SendResponseAsync(SIPRequest request, SIPResponseStatusCodesEnum status)
    {
        try
        {
            await _transport.SendResponseAsync(SIPResponse.GetResponse(request, status, null)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _engine.Log(Number, $"返事（{(int)status}）を送れなかった: {ex.Message}");
        }
    }

    private Task SendBusyAsync(SIPRequest request, string from)
    {
        _engine.Log(Number, $"着信: {from}（話し中なので断った）");
        return SendResponseAsync(request, SIPResponseStatusCodesEnum.BusyHere);
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        try
        {
            await Task.WhenAll(_lines.Select(l => l.DisposeLineAsync())).ConfigureAwait(false);
        }
        catch
        {
            // 片付けの途中の失敗は無視する。
        }
        if (_registration != null)
        {
            // 登録を取り消す（登録できていたときだけ、PBX の答えを少し待つ）。
            bool registered;
            TaskCompletionSource<bool>[] waiters;
            lock (_lock)
            {
                registered = _registrationState == RegistrationState.Registered;
                waiters = _registrationWaiters.ToArray();
                _registrationWaiters.Clear();
            }
            foreach (var waiter in waiters)
            {
                waiter.TrySetException(new ObjectDisposedException(nameof(Extension)));
            }
            try
            {
                _registration.Stop(registered);
                if (registered)
                {
                    await Task.WhenAny(_unregistered.Task, Task.Delay(UnregisterWaitMs)).ConfigureAwait(false);
                }
            }
            catch
            {
                // 片付けの途中の失敗は無視する。
            }
        }
        _transport.Shutdown();
    }
}
