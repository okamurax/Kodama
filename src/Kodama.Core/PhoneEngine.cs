using System.Collections.Concurrent;
using System.Net;

namespace Kodama.Core;

/// <summary>
/// 電話のエンジン。内線（電話機）をいくつも持つ。人間の UI も AI の API も、この上に載せる。
/// </summary>
public sealed class PhoneEngine : IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Extension> _extensions = new();
    private readonly ConcurrentQueue<ExtensionEvent> _events = new();

    /// <summary>内線が SIP を待ち受けるアドレス。既定はこの PC の中だけ（127.0.0.1）。</summary>
    public IPAddress BindAddress { get; }

    public PhoneEngine(IPAddress? bindAddress = null)
    {
        BindAddress = bindAddress ?? IPAddress.Loopback;
    }

    public IReadOnlyCollection<Extension> Extensions => _extensions.Values.ToArray();

    /// <summary>どの内線のものも合わせた、起きたことの記録（古い順）。</summary>
    public IReadOnlyList<ExtensionEvent> Events => _events.ToArray();

    /// <summary>記録が 1 件増えるたびに呼ばれる。</summary>
    public event Action<ExtensionEvent>? EventLogged;

    private readonly ConcurrentQueue<SipTraceEntry> _sipTrace = new();

    /// <summary>どの内線のものも合わせた、SIP のやり取りの記録（古い順）。</summary>
    public IReadOnlyList<SipTraceEntry> SipTrace => _sipTrace.ToArray();

    internal void Trace(string extension, bool sent, string remote, string message)
    {
        var end = message.IndexOfAny(['\r', '\n']);
        var summary = end < 0 ? message : message[..end];
        _sipTrace.Enqueue(new SipTraceEntry(DateTimeOffset.Now, extension, sent, remote, summary, message));
    }

    /// <summary>内線を 1 台足す。port が 0 なら、空いているポートを OS が選ぶ。</summary>
    public Extension AddExtension(string number, int port = 0)
    {
        if (string.IsNullOrWhiteSpace(number))
        {
            throw new ArgumentException("内線番号が空です。", nameof(number));
        }

        var ext = new Extension(this, number, port);
        if (!_extensions.TryAdd(number, ext))
        {
            ext.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw new InvalidOperationException($"内線 {number} はもうあります。");
        }
        Log(number, $"内線を用意した（{ext.Uri}）");
        return ext;
    }

    public Extension? Find(string number) =>
        _extensions.TryGetValue(number, out var ext) ? ext : null;

    /// <summary>
    /// 発信先を SIP の URI にする。このエンジンの内線番号なら、その内線へ直接つなぐ URI にする。
    /// 「sip:」で始まるものと「@」を含むものは、そのまま使う。
    /// </summary>
    internal string ResolveDestination(string destination)
    {
        if (string.IsNullOrWhiteSpace(destination))
        {
            throw new ArgumentException("発信先が空です。", nameof(destination));
        }

        destination = destination.Trim();
        if (destination.StartsWith("sip:", StringComparison.OrdinalIgnoreCase) ||
            destination.StartsWith("sips:", StringComparison.OrdinalIgnoreCase))
        {
            return destination;
        }
        if (destination.Contains('@'))
        {
            return "sip:" + destination;
        }
        if (_extensions.TryGetValue(destination, out var ext))
        {
            return ext.Uri;
        }
        throw new InvalidOperationException(
            $"発信先「{destination}」が分かりません（このエンジンの内線番号でも SIP の URI でもない）。");
    }

    internal void Log(string extension, string text)
    {
        var ev = new ExtensionEvent(DateTimeOffset.Now, extension, text);
        _events.Enqueue(ev);
        EventLogged?.Invoke(ev);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var ext in _extensions.Values)
        {
            await ext.DisposeAsync().ConfigureAwait(false);
        }
        _extensions.Clear();
    }
}
