using System.Diagnostics; // .NET Framework 4.8 では、Polyfill の TaskCompletionSource（引数なし）がここにある。
using System.Net;
using Kodama.Core.Audio;
using SIPSorcery.SIP;
using SIPSorcery.SIP.App;

namespace Kodama.Core;

/// <summary>
/// 電話機 1 台。自分の SIP のポートを 1 つ持ち、通話の枠（保留中も含めて、同時に持てる通話）を 1 つ以上持つ。
/// 発信・応答・切断などは通話（<see cref="Lines"/>）ごとにできる。この型の同じ名前のメソッドは、通話 1 への近道。
/// どのメソッドも、どのスレッドから呼んでもよい。
/// </summary>
public sealed class Phone : IAsyncDisposable
{
    /// <summary>電話機の番号に使える長さの上限。</summary>
    public const int MaxNumberLength = 32;

    /// <summary>電話機 1 台に持てる通話の数の上限。</summary>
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

    /// <summary>INVITE（Call-ID）ごとの判断。受ける通話の番号。話し中で断るなら -1。</summary>
    private readonly Dictionary<string, int> _inviteDecisions = new(StringComparer.Ordinal);
    private readonly Queue<string> _inviteOrder = new();
    private int _toneHz;
    private int _disposed;

    private readonly SIPRegistrationUserAgent? _registration;
    private readonly List<TaskCompletionSource<bool>> _registrationWaiters = new();
    private readonly TaskCompletionSource _unregistered = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private RegistrationState _registrationState;
    private string? _registrationError;

    /// <summary>SIP サーバーの場所（IP アドレスとポート）。登録を始めるときに調べる。BLF の購読でも使う。</summary>
    private readonly TaskCompletionSource<IPEndPoint> _serverEndPoint = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly List<BlfKey> _blfKeys = new();

    /// <summary>外した BLF キー（最近のもの）。あとから届く知らせに、知らない購読と返さないため。</summary>
    private readonly Queue<BlfKey> _removedBlfKeys = new();

    /// <summary>SIP サーバーのアカウント。SIP サーバーに登録しない電話機なら null。</summary>
    public SipAccount? Account { get; }

    /// <summary>SIP サーバーへの登録の状態。</summary>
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
    /// SIP サーバーへの登録の結果が出るまで待つ。登録できたら true、できなかったら false（わけは RegistrationError）。
    /// 時間までに結果が出なければ TimeoutException。アカウントの無い電話機では InvalidOperationException。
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
                    throw new InvalidOperationException($"電話機 {Number} には SIP サーバーのアカウントが無いので、登録しません。");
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
            throw new TimeoutException($"電話機 {Number} の SIP サーバーへの登録の結果が、{timeout.TotalSeconds:0.#} 秒待っても出ません。");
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
            throw new ArgumentException("SIP サーバーの場所は、ホスト名か IP アドレス（ポートを付けるなら「ホスト:ポート」）で書いてください。", nameof(account));
        }
        if (!IsValidNumber(account.User))
        {
            throw new ArgumentException($"SIP サーバーのユーザー名に使えるのは、英数字と * # . _ + - を 1〜{MaxNumberLength} 字です。", nameof(account));
        }
        if (account.Password == null || account.Password.Length > SipAccount.MaxPasswordLength)
        {
            throw new ArgumentException($"SIP サーバーのパスワードは {SipAccount.MaxPasswordLength} 字までです。", nameof(account));
        }
        if (account.ExpirySeconds is < SipAccount.MinExpirySeconds or > SipAccount.MaxExpirySeconds)
        {
            throw new ArgumentException(
                $"登録の期限は {SipAccount.MinExpirySeconds}〜{SipAccount.MaxExpirySeconds} 秒です。", nameof(account));
        }
    }

    /// <summary>電話機の番号。</summary>
    public string Number { get; }

    /// <summary>SIP を待ち受けている UDP のポート。</summary>
    public int Port { get; }

    /// <summary>この電話機へ直接かけるときの URI（sip:番号@アドレス:ポート）。</summary>
    public string Uri { get; }

    /// <summary>通話の枠（1 つ以上）。Lines[0] が通話 1。</summary>
    public IReadOnlyList<Line> Lines => _lines;

    /// <summary>待ち受け中の通話の枠のうち、番号のいちばん若いもの。どれも使っていれば null。</summary>
    public Line? FreeLine => Array.Find(_lines, l => l.State == CallState.Idle);

    /// <summary>
    /// この電話機が通話で送る識別トーンの高さ（Hz）。Tones.Table のどれか。次の通話から効く。
    /// 相手の電話機は、この高さの音が聞こえるかで、この電話機の音が届いているかを確かめる。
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

    /// <summary>電話機の番号に使える字か（英数字と * # . _ + - を 1〜32 字）。</summary>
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

    internal Phone(PhoneEngine engine, string number, int port, int toneHz, int lines, SipAccount? account = null)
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
                $"電話機 {number} の SIP のポート（{new IPEndPoint(engine.BindAddress, port)}）を開けません。ほかで使われていないか確かめてください。", ex);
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
            // SIP サーバーに登録する。期限の前の登録し直しと、失敗したときのやり直しは、SIPRegistrationUserAgent がする。
            _registrationState = RegistrationState.Registering;
            _registration = new SIPRegistrationUserAgent(
                _transport, account.User, account.Password, account.Server, account.ExpirySeconds,
                RegisterTimeoutSeconds, RegisterRetrySeconds, RegisterAttempts, true, true);
            _registration.RegistrationSuccessful += (_, _) =>
                SetRegistration(RegistrationState.Registered, null, $"SIP サーバーに登録した（{account}）");
            _registration.RegistrationFailed += (_, response, error) => OnRegistrationFailed(response, error, false);
            _registration.RegistrationTemporaryFailure += (_, response, error) => OnRegistrationFailed(response, error, true);
            _registration.RegistrationRemoved += (_, _) => _unregistered.TrySetResult();
            _engine.Log(Number, $"SIP サーバーに登録を頼む（{account}）");
            _ = StartRegistrationAsync(account);
        }
    }

    /// <summary>
    /// SIP サーバーの場所（IP アドレスとポート）を先に調べてから、登録を始める。
    /// SIPRegistrationUserAgent に名前を引かせると、SIP の答えを処理するスレッドを止めて待つので、
    /// 電話機が多いときに全体が遅くなる。場所を渡しておけば、引かない。
    /// </summary>
    private async Task StartRegistrationAsync(SipAccount account)
    {
        // 引けなければ、引けるまで間を置いてやり直す（2026-12-23 のレビュー。前は 1 回で諦めたので、
        // ネットワークがつながる前に起動すると、電話機を足し直すまで登録できなかった）。
        var unknown = $"SIP サーバーの場所（{account.Server}）が分からない";
        IPEndPoint endPoint;
        while (true)
        {
            try
            {
                endPoint = await ResolveServerAsync(account.Server, _engine.BindAddress.AddressFamily, _engine.LookupHost).ConfigureAwait(false);
                break;
            }
            catch (Exception ex)
            {
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
                SetRegistration(RegistrationState.Failed, unknown,
                    $"SIP サーバーに登録できなかった（SIP サーバーの場所 {account.Server} が分からない: {ex.Message}）。{RegisterRetrySeconds} 秒ごとにやり直す");
                foreach (var key in BlfKeys)
                {
                    key.ServerUnknown(unknown);
                }
                // 片付けると _serverEndPoint が取り消されるので、待つのもそこで終わる。
                await Task.WhenAny(Task.Delay(TimeSpan.FromSeconds(RegisterRetrySeconds)), _serverEndPoint.Task).ConfigureAwait(false);
                if (Volatile.Read(ref _disposed) != 0)
                {
                    return;
                }
            }
        }
        if (Volatile.Read(ref _disposed) != 0)
        {
            // 引いている間に片付けられた。待っている BLF キーを放す（2026-12-21 のレビュー。前は何も入れずに抜けたので、BLF の片付けが終わらなかった）。
            _serverEndPoint.TrySetCanceled();
            return;
        }
        if (Registration == RegistrationState.Failed)
        {
            SetRegistration(RegistrationState.Registering, null, $"SIP サーバーの場所が分かったので、登録を頼む（{account}）");
        }
        _serverEndPoint.TrySetResult(endPoint);
        try
        {
            _registration!.OutboundProxy = new SIPEndPoint(SIPProtocolsEnum.udp, endPoint);
            _registration.Start();
        }
        catch (Exception ex)
        {
            SetRegistration(RegistrationState.Failed, ex.Message, $"SIP サーバーに登録できなかった（{ex.Message}）");
        }
    }

    /// <summary>
    /// この URI の宛先が、この電話機の SIP サーバーか。違う相手には、パスワードで認証に答えない・転送されない
    /// （2026-12-23 のレビュー。前は、通話の相手に REFER で好きな宛先へ発信させられ、その宛先に認証の答えも渡した）。
    /// </summary>
    internal bool IsOwnServer(SIPURI? uri)
    {
        // maddr は「ホストでなくここへ送れ」、? のあとは「この見出しを付けろ」（Route で送り先を替えられる）の意味。
        if (Account is not { } account || uri == null || string.IsNullOrEmpty(uri.Host)
            || uri.Parameters?.Has("maddr") == true || uri.Headers?.Has("Route") == true)
        {
            return false;
        }
        if (string.Equals(WithPort(uri.Host), WithPort(account.Server), StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        // アカウントは名前、URI は IP アドレスで書いてあるとき。
        return _serverEndPoint.Task.Status == TaskStatus.RanToCompletion
            && NetFx.TryParseIPEndPoint(WithPort(uri.Host), out var target)
            && target.Equals(_serverEndPoint.Task.Result);
    }

    /// <summary>「ホスト」に、省かれたポート（5060）を足す。</summary>
    private static string WithPort(string hostPort) =>
        hostPort.LastIndexOf(':') > hostPort.LastIndexOf(']') ? hostPort : hostPort + ":5060";

    /// <summary>「ホスト」「ホスト:ポート」を、IP アドレスとポートにする（ポートを省けば 5060）。</summary>
    internal static async Task<IPEndPoint> ResolveServerAsync(
        string server, System.Net.Sockets.AddressFamily family, Func<string, Task<IPAddress[]>> lookup)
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
        var addresses = await lookup(host).ConfigureAwait(false);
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
            : string.IsNullOrWhiteSpace(error) ? "SIP サーバーから答えが無い" : error;
        SetRegistration(RegistrationState.Failed, why,
            $"SIP サーバーに登録できなかった（{why}）" + (willRetry ? "。あとでやり直す" : ""));
    }

    // ---- BLF ----

    /// <summary>電話機 1 台に足せる BLF キーの数の上限。</summary>
    public const int MaxBlfKeys = 32;

    /// <summary>BLF キー（足した順）。</summary>
    public IReadOnlyList<BlfKey> BlfKeys
    {
        get { lock (_lock) { return _blfKeys.ToArray(); } }
    }

    /// <summary>この番号を見張る BLF キー。無ければ null。</summary>
    public BlfKey? FindBlf(string target)
    {
        lock (_lock) { return _blfKeys.FirstOrDefault(k => k.Target == target); }
    }

    /// <summary>
    /// BLF キーを 1 つ足し、target（内線番号やパーク保留の置き場の番号）の様子を SIP サーバーに購読する（SUBSCRIBE）。
    /// SIP サーバーに登録する電話機でだけ使える（BLF は、SIP サーバーが知らせるもの）。
    /// SIP サーバーの側では、見張られる番号に hint が要る（Asterisk の extensions.conf の <c>exten => 202,hint,PJSIP/202</c>）。
    /// </summary>
    public BlfKey AddBlf(string target)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException($"電話機 {Number}");
        }
        if (Account is not { } account)
        {
            throw new InvalidOperationException(
                $"電話機 {Number} は SIP サーバーに登録しないので、BLF キーを足せません（BLF は、SIP サーバーが知らせるもの）。");
        }
        if (!IsValidNumber(target))
        {
            throw new ArgumentException(
                $"BLF で見張る番号に使えるのは、英数字と * # . _ + - を 1〜{MaxNumberLength} 字です。", nameof(target));
        }
        BlfKey key;
        lock (_lock)
        {
            if (_blfKeys.Exists(k => k.Target == target))
            {
                throw new InvalidOperationException($"電話機 {Number} には、{target} の BLF キーがもうあります。");
            }
            if (_blfKeys.Count >= MaxBlfKeys)
            {
                throw new InvalidOperationException($"電話機 1 台に足せる BLF キーは {MaxBlfKeys} までです。");
            }
            key = new BlfKey(_engine, this, _transport, account, _serverEndPoint.Task, target);
            _blfKeys.Add(key);
        }
        _engine.Log(Number, $"BLF {target}: キーを足した（購読を頼む）");
        key.Start();
        return key;
    }

    /// <summary>BLF キーを外す（購読を取り消す）。その番号のキーが無ければ false。</summary>
    public async Task<bool> RemoveBlfAsync(string target)
    {
        BlfKey? key;
        lock (_lock)
        {
            key = _blfKeys.FirstOrDefault(k => k.Target == target);
            if (key == null)
            {
                return false;
            }
            _blfKeys.Remove(key);
            _removedBlfKeys.Enqueue(key);
            while (_removedBlfKeys.Count > MaxBlfKeys)
            {
                _removedBlfKeys.Dequeue();
            }
        }
        await key.StopAsync().ConfigureAwait(false);
        _engine.Log(Number, $"BLF {target}: キーを外した");
        return true;
    }

    /// <summary>BLF の知らせ（Event: dialog の NOTIFY）。購読しているキーに渡す。知らない購読なら 481。</summary>
    private async Task OnBlfNotifyAsync(SIPRequest request)
    {
        var callId = request.Header.CallId ?? "";
        BlfKey? key;
        bool removed;
        lock (_lock)
        {
            key = _blfKeys.FirstOrDefault(k => k.Matches(callId));
            removed = key == null && _removedBlfKeys.Any(k => k.Matches(callId));
        }
        if (key == null && !removed)
        {
            await SendResponseAsync(request, SIPResponseStatusCodesEnum.CallLegTransactionDoesNotExist).ConfigureAwait(false);
            return;
        }
        await SendResponseAsync(request, SIPResponseStatusCodesEnum.Ok).ConfigureAwait(false);
        key?.OnNotify(request);
    }

    private static bool IsDialogEvent(string? eventHeader) =>
        eventHeader != null
        && eventHeader.Split(';')[0].Trim().Equals("dialog", StringComparison.OrdinalIgnoreCase);

    // ---- 通話 1 への近道 ----

    /// <summary>通話 1 の状態。</summary>
    public CallState State => _lines[0].State;

    /// <summary>通話 1 の、今の（または最後の）通話の相手。まだ無ければ null。</summary>
    public string? RemoteParty => _lines[0].RemoteParty;

    /// <summary>通話 1 の、最後の通話・発信・着信が終わったわけ。まだ無ければ null。</summary>
    public string? LastEndReason => _lines[0].LastEndReason;

    /// <summary>通話 1 の、今の（または最後の）通話の音声の様子。まだ通話していなければ null。</summary>
    public AudioStatus? Audio => _lines[0].Audio;

    /// <summary>通話 1 の、今の（または最後の）通話で受けた DTMF。</summary>
    public string ReceivedDtmf => _lines[0].ReceivedDtmf;

    /// <summary>通話 1 の状態が変わるたびに呼ばれる（電話機・前の状態・今の状態）。</summary>
    public event Action<Phone, CallState, CallState>? StateChanged;

    /// <summary>通話 1 で発信する（<see cref="Line.Dial"/>）。</summary>
    public Task<bool> Dial(string destination) => _lines[0].Dial(destination);

    /// <summary>通話 1 で鳴っている着信に出る。</summary>
    public Task AnswerAsync() => _lines[0].AnswerAsync();

    /// <summary>通話 1 を切る。</summary>
    public Task HangupAsync() => _lines[0].HangupAsync();

    /// <summary>通話 1 の通話を保留にする。</summary>
    public Task HoldAsync() => _lines[0].HoldAsync();

    /// <summary>通話 1 の保留を解く。</summary>
    public Task ResumeAsync() => _lines[0].ResumeAsync();

    /// <summary>通話 1 の通話の相手を、ほかの発信先へ転送する（ブラインド転送）。</summary>
    public Task<bool> TransferAsync(string destination, TimeSpan? timeout = null, CancellationToken cancel = default) =>
        _lines[0].TransferAsync(destination, timeout, cancel);

    /// <summary>通話 1 の通話で DTMF を送る。</summary>
    public Task SendDtmfAsync(string digits, CancellationToken cancel = default) => _lines[0].SendDtmfAsync(digits, cancel);

    /// <summary>通話 1 の通話で、この並びの DTMF が届くまで待つ。</summary>
    public Task<string> WaitForDtmfAsync(string digits, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForDtmfAsync(digits, timeout, cancel);

    /// <summary>通話 1 の状態が条件に合うまで待つ。</summary>
    public Task<CallState> WaitForStateAsync(
        Func<CallState, bool> match, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForStateAsync(match, timeout, cancel);

    /// <summary>通話 1 の状態がこれになるまで待つ。</summary>
    public Task<CallState> WaitForStateAsync(
        CallState state, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForStateAsync(state, timeout, cancel);

    /// <summary>通話 1 で、この高さのトーンが聞こえるまで待つ（null なら、聞こえなくなるまで）。</summary>
    public Task<AudioStatus?> WaitForToneAsync(int? hz, TimeSpan timeout, CancellationToken cancel = default) =>
        _lines[0].WaitForToneAsync(hz, timeout, cancel);

    /// <summary>通話 1 で、相手の電話機の識別トーンが聞こえるまで待つ。</summary>
    public Task<AudioStatus?> WaitToHearAsync(Phone other, TimeSpan timeout, CancellationToken cancel = default) =>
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
    /// 新しい INVITE を、どの通話が受けるかを、Call-ID ごとに 1 回だけ決める。
    /// 同じ INVITE は、どの通話の SIPUserAgent にも、電話機の受け取りにも届く。別々のときの状態で別々に決めると、
    /// 断ったのに受ける・2 つの通話で受ける、ということが起きるので、先に見たところの決めたとおりにする。
    /// asker がこの INVITE を受ける通話なら true。asker が null なら、どれかの通話が受けるとき true。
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
                    index = Array.FindIndex(_lines, l => l.State == CallState.Idle);
                }
                RememberInvite(callId, index);
            }
            return asker == null ? index >= 0 : index == asker.Index;
        }
    }

    /// <summary>受けると決めた INVITE を、やはり断る（受ける準備の間に、その通話が使われた）。</summary>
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
    /// 電話機に届いた要求。SIPUserAgent が返事をしない INVITE に、ここで返事をする。
    /// ・空いている通話の枠が無いときの新しい INVITE（SIPUserAgent は通話中の INVITE に何も返さない）→ 話し中（486）。
    /// ・こちらに無い通話の続きの INVITE（もう切った通話への保留・解除など）→ 481。
    /// ・こちらに無い通話を引き継ぐ INVITE（Replaces）→ 481。
    /// BLF の知らせ（Event: dialog の NOTIFY）も、ここで受けて BLF キーに渡す。
    /// OPTIONS（SIP サーバーが電話機の生き死にを確かめる。Asterisk の qualify）には 200 OK を返す。
    /// </summary>
    private Task OnTransportRequest(SIPEndPoint local, SIPEndPoint remote, SIPRequest request)
    {
        if (request.Method == SIPMethodsEnum.NOTIFY && IsDialogEvent(request.Header.Event))
        {
            return OnBlfNotifyAsync(request);
        }
        if (request.Method == SIPMethodsEnum.OPTIONS)
        {
            return AnswerOptionsAsync(request);
        }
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
        // 受けると決めた通話に、この INVITE が本当に届くかを見張る（SIPUserAgent が黙って無視することがある）。
        int index;
        lock (_lock) { index = _inviteDecisions.GetValueOrDefault(callId, -1); }
        if (index >= 0)
        {
            _lines[index].WatchInvite(request);
        }
        return Task.CompletedTask;
    }

    /// <summary>通話が受け損ねた INVITE に、今は出られないと返す。</summary>
    internal void RejectUnavailable(SIPRequest invite)
    {
        lock (_lock) { RememberInvite(invite.Header.CallId ?? "", -1); }
        _ = SendResponseAsync(invite, SIPResponseStatusCodesEnum.TemporarilyUnavailable);
    }

    /// <summary>電話機が受け付ける要求の種類（OPTIONS の答えの Allow）。</summary>
    internal const string AllowedMethods = "INVITE, ACK, CANCEL, BYE, OPTIONS, REFER, NOTIFY, PRACK, UPDATE";

    /// <summary>
    /// OPTIONS に 200 OK を返す。答えないと、Asterisk は電話機を「つながらない（Unavailable）」とみなし、着信を送らなくなる。
    /// </summary>
    private async Task AnswerOptionsAsync(SIPRequest request)
    {
        try
        {
            var response = SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.Ok, null);
            response.Header.Allow = AllowedMethods;
            response.Header.Accept = "application/sdp";
            await _transport.SendResponseAsync(response).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _engine.Log(Number, $"OPTIONS に答えられなかった: {ex.Message}");
        }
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
        // SIP サーバーの名前をまだ引いているなら、その答えを待っている BLF キーを放す（2026-12-21 のレビュー。
        // 前は、名前を引き終える前に BLF のある電話機を外すと、BLF の片付けが SIP サーバーの場所をいつまでも待った）。
        _serverEndPoint.TrySetCanceled();
        try
        {
            await Task.WhenAll(_lines.Select(l => l.DisposeLineAsync())).ConfigureAwait(false);
        }
        catch
        {
            // 片付けの途中の失敗は無視する。
        }
        BlfKey[] keys;
        lock (_lock)
        {
            keys = _blfKeys.ToArray();
            _blfKeys.Clear();
        }
        await Task.WhenAll(keys.Select(k => k.StopAsync())).ConfigureAwait(false);
        if (_registration != null)
        {
            // 登録を取り消す（登録できていたときだけ、SIP サーバーの答えを少し待つ）。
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
                waiter.TrySetException(new ObjectDisposedException(nameof(Phone)));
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
