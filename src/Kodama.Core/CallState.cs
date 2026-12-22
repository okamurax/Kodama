namespace Kodama.Core;

/// <summary>通話の状態（電話機が持つ通話 1 つごと）。</summary>
public enum CallState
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

/// <summary>通話・発信・着信が終わったわけの種類（画面が、終わり方に合わせて音を鳴らすのに使う）。</summary>
public enum CallEndCause
{
    /// <summary>まだ終わっていない（一度も通話していない）。</summary>
    None,
    /// <summary>自分で切った・取り消した・断った。</summary>
    Local,
    /// <summary>相手が切った（出る前に取り消された着信も）。</summary>
    Remote,
    /// <summary>発信がつながらなかった（話し中・相手がいないなど）、または出られなかった。</summary>
    Failed,
    /// <summary>転送が済んで、通話を相手が引き取った。</summary>
    Transferred,
}

/// <summary>電話機に起きたことの記録 1 件（AI と人間が、あとで流れを確かめるためのもの）。</summary>
public sealed record PhoneEvent(DateTimeOffset Time, string Phone, string Text);

/// <summary>
/// SIP のやり取りの記録 1 件。Sent が true なら電話機が送ったもの、false なら受けたもの。
/// Summary は 1 行目（「INVITE sip:…」「SIP/2.0 180 Ringing」など）、Message は全文。
/// </summary>
public sealed record SipTraceEntry(
    DateTimeOffset Time, string Phone, bool Sent, string Remote, string Summary, string Message)
{
    public override string ToString() =>
        $"{Time:HH:mm:ss.fff} {Phone} {(Sent ? "→" : "←")} {Remote}  {Summary}";
}
