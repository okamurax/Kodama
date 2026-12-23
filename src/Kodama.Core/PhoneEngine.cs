using System.Collections.Concurrent;
using System.Net;
using Kodama.Core.Audio;
using SIPSorcery.SIP;

namespace Kodama.Core;

/// <summary>
/// 電話のエンジン。電話機をいくつも持つ。人間の UI も AI の API も、この上に載せる。
/// </summary>
public sealed class PhoneEngine : IAsyncDisposable
{
    /// <summary>発信先の文字列の長さの上限。</summary>
    public const int MaxDestinationLength = 256;

    /// <summary>SIP サーバーの名前から IP アドレスを引く方法（ふだんは DNS。テストで、引けないときを試すために替える）。</summary>
    public Func<string, Task<IPAddress[]>> LookupHost { get; set; } = Dns.GetHostAddressesAsync;

    /// <summary>残しておく記録の件数の上限（起きたこと・SIP のやり取りのそれぞれ）。越えたら古いものから捨てる。</summary>
    public int MaxLogEntries { get; }

    private readonly ConcurrentDictionary<string, Phone> _phones = new(StringComparer.Ordinal);
    // 足すのと古いものを捨てるのを、ひとまとめにする（読む側に、上限を越えた数が見えないように）。
    private readonly Queue<PhoneEvent> _events = new();
    private readonly Queue<SipTraceEntry> _sipTrace = new();
    private int _disposed;
    private int _created;
    private int _recordingSerial;
    private string? _recordingDirectory;

    /// <summary>
    /// 受けた音を録音する WAV のファイルを置くフォルダ。null なら録音しない（既定）。次の通話から効く。
    /// フォルダが無ければ作る。
    /// </summary>
    public string? RecordingDirectory
    {
        get => Volatile.Read(ref _recordingDirectory);
        set
        {
            if (value != null)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    throw new ArgumentException("録音のフォルダが空です。", nameof(value));
                }
                value = Path.GetFullPath(value);
                Directory.CreateDirectory(value);
            }
            Volatile.Write(ref _recordingDirectory, value);
        }
    }

    /// <summary>録音のファイルの場所を決める（録音しないなら null）。名前は「日時-通し番号-電話機-rx.wav」。</summary>
    internal string? NewRecordingPath(string number)
    {
        var dir = RecordingDirectory;
        if (dir == null)
        {
            return null;
        }
        // 電話機の番号の * と # は、ファイルの名前に使えないので置き換える。
        var safe = new string(number.Select(c => NetFx.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-' ? c : '_').ToArray());
        var serial = Interlocked.Increment(ref _recordingSerial);
        return Path.Combine(dir, $"{DateTime.Now:yyyyMMdd-HHmmss}-{serial:0000}-{safe}-rx.wav");
    }

    /// <summary>電話機が SIP を待ち受けるアドレス。既定はこの PC の中だけ（127.0.0.1）。</summary>
    public IPAddress BindAddress { get; }

    public PhoneEngine(IPAddress? bindAddress = null, int maxLogEntries = 10_000)
    {
        if (maxLogEntries < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(maxLogEntries), maxLogEntries, "記録の上限は 1 以上です。");
        }
        BindAddress = bindAddress ?? IPAddress.Loopback;
        MaxLogEntries = maxLogEntries;
    }

    public IReadOnlyCollection<Phone> Phones => _phones.Values.ToArray();

    /// <summary>どの電話機のものも合わせた、起きたことの記録（古い順）。</summary>
    public IReadOnlyList<PhoneEvent> Events
    {
        get { lock (_events) { return _events.ToArray(); } }
    }

    /// <summary>どの電話機のものも合わせた、SIP のやり取りの記録（古い順）。</summary>
    public IReadOnlyList<SipTraceEntry> SipTrace
    {
        get { lock (_sipTrace) { return _sipTrace.ToArray(); } }
    }

    /// <summary>記録が 1 件増えるたびに呼ばれる。</summary>
    public event Action<PhoneEvent>? EventLogged;

    /// <summary>
    /// 電話機を 1 台足す。port が 0 なら、空いているポートを OS が選ぶ。
    /// 番号が使えない字・同じ番号がもうある・ポートが取れないときは、足さずに例外を出す。
    /// </summary>
    public Phone AddPhone(string number, int port = 0, int lines = 1, SipAccount? account = null)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(GetType().FullName);
        }
        if (!Phone.IsValidNumber(number))
        {
            throw new ArgumentException(
                $"電話機の番号に使えるのは、英数字と * # . _ + - を 1〜{Phone.MaxNumberLength} 字です。", nameof(number));
        }
        if (port is < 0 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "ポートは 0〜65535 です。");
        }
        if (_phones.ContainsKey(number))
        {
            throw new InvalidOperationException($"電話機 {number} はもうあります。");
        }

        // 識別トーンは、足した順に表から割り当てる（表を使い切ったら、初めに戻る）。
        var tone = Tones.Table[(Interlocked.Increment(ref _created) - 1) % Tones.Table.Count];
        if (lines < 1 || lines > Phone.MaxLines)
        {
            throw new ArgumentOutOfRangeException(nameof(lines), lines, $"通話の数は 1〜{Phone.MaxLines} です。");
        }
        if (account != null)
        {
            Phone.ValidateAccount(account);
        }
        var ext = new Phone(this, number, port, tone, lines, account);
        if (!_phones.TryAdd(number, ext))
        {
            ext.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new InvalidOperationException($"電話機 {number} はもうあります。");
        }
        Log(number, $"電話機を用意した（{ext.Uri}）");
        return ext;
    }

    /// <summary>電話機を 1 台外す（通話があれば切る）。その番号の電話機が無ければ false。</summary>
    public async Task<bool> RemovePhoneAsync(string number)
    {
        if (number == null || !_phones.TryRemove(number, out var ext))
        {
            return false;
        }
        await ext.DisposeAsync().ConfigureAwait(false);
        Log(number, "電話機を外した");
        return true;
    }

    public Phone? Find(string number) =>
        number != null && _phones.TryGetValue(number, out var ext) ? ext : null;

    /// <summary>
    /// 発信先を SIP の URI にする。このエンジンの電話機の番号なら、その電話機へ直接つなぐ URI にする。
    /// 「sip:」で始まるものと「@」を含むものは、SIP の URI として読めれば、そのまま使う。
    /// 分からない発信先は例外にする（ArgumentException か InvalidOperationException）。
    /// </summary>
    internal string ResolveDestination(string destination, Phone caller)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException("発信先が空です。", nameof(destination));
        }

        destination = destination.Trim();
        if (destination.Length > MaxDestinationLength)
        {
            throw new ArgumentException($"発信先が長すぎます（{MaxDestinationLength} 字まで）。", nameof(destination));
        }
        foreach (var c in destination)
        {
            if (char.IsControl(c) || char.IsWhiteSpace(c))
            {
                throw new ArgumentException("発信先に空白や制御文字は使えません。", nameof(destination));
            }
        }

        var isAddress = destination.StartsWith("sip:", StringComparison.OrdinalIgnoreCase)
            || destination.StartsWith("sips:", StringComparison.OrdinalIgnoreCase) || destination.Contains('@');
        if (caller.Account is { } account && !isAddress)
        {
            // SIP サーバーに登録している電話機は、番号への発信を SIP サーバーに任せる（このエンジンの電話機の番号でも、SIP サーバーを通す）。
            if (!Phone.IsValidNumber(destination))
            {
                throw new ArgumentException(
                    $"発信先「{destination}」は番号として読めません（英数字と * # . _ + - を 1〜{Phone.MaxNumberLength} 字）。",
                    nameof(destination));
            }
            return $"sip:{destination}@{account.Server}";
        }

        if (_phones.TryGetValue(destination, out var ext))
        {
            if (ReferenceEquals(ext, caller))
            {
                throw new InvalidOperationException($"電話機 {destination} から自分自身にはかけられません。");
            }
            return ext.Uri;
        }

        if (destination.StartsWith("sips:", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("sips:（TLS）の発信先には、まだ対応していません。", nameof(destination));
        }
        var isUri = destination.StartsWith("sip:", StringComparison.OrdinalIgnoreCase);
        if (!isUri && !destination.Contains('@'))
        {
            throw new InvalidOperationException(
                $"発信先「{destination}」が分かりません（このエンジンの電話機の番号でも SIP の URI でもない）。");
        }

        var text = isUri ? destination : "sip:" + destination;
        if (!TryParseUri(text, out var uri) || string.IsNullOrEmpty(uri.Host) || !IsValidHostPort(uri.Host))
        {
            throw new ArgumentException($"発信先「{destination}」は SIP の URI として読めません。", nameof(destination));
        }
        return text;
    }

    private static bool TryParseUri(string text, out SIPURI uri)
    {
        try
        {
            return SIPURI.TryParse(text, out uri!) && uri != null;
        }
        catch (Exception)
        {
            uri = null!;
            return false;
        }
    }

    /// <summary>「ホスト」か「ホスト:ポート」（IPv6 は [..] か [..]:ポート）で、ポートが 1〜65535 か。</summary>
    internal static bool IsValidHostPort(string hostPort)
    {
        string host;
        string? port = null;
        if (hostPort.StartsWith('['))
        {
            var close = hostPort.IndexOf(']');
            if (close < 0)
            {
                return false;
            }
            host = hostPort[1..close];
            var rest = hostPort[(close + 1)..];
            if (rest.Length > 0)
            {
                if (rest[0] != ':')
                {
                    return false;
                }
                port = rest[1..];
            }
            if (!IPAddress.TryParse(host, out _))
            {
                return false;
            }
        }
        else
        {
            var colon = hostPort.LastIndexOf(':');
            host = colon < 0 ? hostPort : hostPort[..colon];
            if (colon >= 0)
            {
                port = hostPort[(colon + 1)..];
            }
            var kind = host.Length == 0 ? UriHostNameType.Unknown : Uri.CheckHostName(host);
            if (kind is not (UriHostNameType.Dns or UriHostNameType.IPv4))
            {
                return false;
            }
            // 数字と点だけなら、4 つ組の IPv4 だけを認める
            // （「127.0.0.256」「1.2.3」「999」を、名前として引いたり、省いた形の IPv4 として読んだりしない）。
            if (host.All(c => c is '.' or (>= '0' and <= '9')))
            {
                var parts = host.Split('.');
                if (parts.Length != 4 || parts.Any(p => p.Length is 0 or > 3 || int.Parse(p) > 255))
                {
                    return false;
                }
            }
        }

        if (port == null)
        {
            return true;
        }
        if (port.Length is 0 or > 5)
        {
            return false;
        }
        foreach (var c in port)
        {
            if (c is < '0' or > '9')
            {
                return false;
            }
        }
        return int.Parse(port) is >= 1 and <= 65535;
    }

    internal void Log(string phone, string text)
    {
        PhoneEvent ev;
        lock (_events)
        {
            // 時刻も中で取る（同時に書かれても、並びが時刻の順になる）。
            ev = new PhoneEvent(DateTimeOffset.Now, phone, text);
            _events.Enqueue(ev);
            while (_events.Count > MaxLogEntries)
            {
                _events.Dequeue();
            }
        }
        try
        {
            EventLogged?.Invoke(ev);
        }
        catch (Exception)
        {
            // 聞き手の失敗で電話を止めない。
        }
    }

    internal void Trace(string phone, bool sent, string remote, string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        var summary = end < 0 ? message : message[..end];
        lock (_sipTrace)
        {
            // 時刻も中で取る（同時に書かれても、並びが時刻の順になる）。
            _sipTrace.Enqueue(new SipTraceEntry(DateTimeOffset.Now, phone, sent, remote, summary, message));
            while (_sipTrace.Count > MaxLogEntries)
            {
                _sipTrace.Dequeue();
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        foreach (var ext in _phones.Values)
        {
            await ext.DisposeAsync().ConfigureAwait(false);
        }
        _phones.Clear();
    }
}
