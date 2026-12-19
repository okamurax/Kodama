namespace Kodama.Core;

/// <summary>内線（電話機 1 台）の状態。</summary>
public enum ExtensionState
{
    /// <summary>待ち受け中。</summary>
    Idle,
    /// <summary>発信した（相手はまだ鳴っていない）。</summary>
    Dialing,
    /// <summary>発信して、相手が鳴っている（呼び出し音が聞こえる状態）。</summary>
    RingingOut,
    /// <summary>着信して鳴っている。</summary>
    RingingIn,
    /// <summary>通話中。</summary>
    InCall,
    /// <summary>通話を保留にしている（自分が保留にした。相手も保留にしていることがある）。</summary>
    Holding,
    /// <summary>相手に保留にされている。</summary>
    Held,
}

/// <summary>内線に起きたことの記録 1 件（AI と人間が、あとで流れを確かめるためのもの）。</summary>
public sealed record ExtensionEvent(DateTimeOffset Time, string Extension, string Text);

/// <summary>
/// SIP のやり取りの記録 1 件。Sent が true なら内線が送ったもの、false なら受けたもの。
/// Summary は 1 行目（「INVITE sip:…」「SIP/2.0 180 Ringing」など）、Message は全文。
/// </summary>
public sealed record SipTraceEntry(
    DateTimeOffset Time, string Extension, bool Sent, string Remote, string Summary, string Message)
{
    public override string ToString() =>
        $"{Time:HH:mm:ss.fff} {Extension} {(Sent ? "→" : "←")} {Remote}  {Summary}";
}
