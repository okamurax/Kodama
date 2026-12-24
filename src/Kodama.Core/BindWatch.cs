using System.Net;

namespace Kodama.Core;

/// <summary>
/// 待ち受けているアドレスが、この PC から消えていないかを見張る（2026-12-23 のレビュー。前は、DHCP でアドレスが変わったり
/// ネットワークが切れたりしても気づかず、電話機は登録も着信もできないまま、待ち受けているように見えた）。
/// アドレスの一覧を読むたびに <see cref="Update"/> で渡す。どのアドレスに変えるかは決めない（使う人が選ぶ）。
/// 選んであるアドレスが戻ってきたときだけ、足し直してよいと知らせる。
/// </summary>
/// <param name="wanted">使う人が選んだアドレス（起動したときにこの PC に無ければ、待ち受けているアドレスとは違う）。</param>
/// <param name="current">今、待ち受けているアドレス。</param>
public sealed class BindWatch(IPAddress wanted, IPAddress current)
{
    private bool _wasLost;

    /// <summary>使う人が選んだアドレス。</summary>
    public IPAddress Wanted { get; } = wanted;

    /// <summary>今、待ち受けているアドレス。</summary>
    public IPAddress Current { get; } = current;

    /// <summary>待ち受けているアドレスが、今この PC に無い。</summary>
    public bool IsLost { get; private set; }

    /// <summary>
    /// 選んであるアドレスがこの PC にあり、電話機をそのアドレスで足し直すとよい
    /// （ほかのアドレスで待ち受けている、または、待ち受けている間に 1 回消えた）。
    /// </summary>
    public bool ShouldReturn { get; private set; }

    /// <summary>今この PC にあるアドレスを渡す。待ち受けているアドレスが、今回初めて消えたなら true。</summary>
    public bool Update(IReadOnlyCollection<IPAddress> available)
    {
        bool Has(IPAddress address) => IPAddress.IsLoopback(address) || available.Contains(address);

        var lost = !Has(Current);
        var newlyLost = lost && !IsLost;
        IsLost = lost;
        _wasLost |= lost;
        ShouldReturn = Has(Wanted) && (_wasLost || !Wanted.Equals(Current));
        return newlyLost;
    }
}
