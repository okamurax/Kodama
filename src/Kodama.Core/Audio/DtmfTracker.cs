namespace Kodama.Core.Audio;

/// <summary>
/// RTP イベント（RFC 4733）の知らせの列から、DTMF の 1 つ 1 つを数える。
/// 1 つの DTMF は、「続いている」知らせが何個かと、「終わり」の知らせ（念のため何度か送られる）でできている。
/// スレッド安全ではない（呼ぶ側で順に呼ぶ）。
/// </summary>
public sealed class DtmfTracker
{
    /// <summary>続いている知らせがこれだけ途切れたら、前の DTMF は終わったとする。</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromMilliseconds(300);

    /// <summary>終わりの知らせのあと、この間に来た同じ字の終わりは、送り直しとする。</summary>
    public static readonly TimeSpan EndRepeat = TimeSpan.FromMilliseconds(150);

    private bool _inEvent;
    private bool _ended;
    private byte _id;
    private uint _endedTimestamp;
    private TimeSpan _lastAt;
    private TimeSpan _endedAt;

    /// <summary>知らせを 1 つ受けた。新しい DTMF の始まりなら true。</summary>
    public bool OnEvent(byte id, bool end, uint timestamp, TimeSpan now)
    {
        if (end)
        {
            if (_inEvent && id == _id)
            {
                // 続いていた DTMF が終わった。
                Finish(timestamp, now);
                return false;
            }
            if (!_inEvent && _ended && id == _id && (now - _endedAt < EndRepeat || timestamp == _endedTimestamp))
            {
                // 終わりの送り直し。
                return false;
            }
            // 始まりを見なかった DTMF の終わり（始まりが届かなかった・とても短い）。
            _id = id;
            Finish(timestamp, now);
            return true;
        }

        if (_inEvent && id == _id && now - _lastAt < Gap)
        {
            _lastAt = now;
            return false;
        }
        if (!_inEvent && _ended && id == _id && timestamp == _endedTimestamp && now - _endedAt < EndRepeat)
        {
            // 終わりのあとに、遅れて届いた同じ DTMF の知らせ。
            return false;
        }
        _inEvent = true;
        _id = id;
        _lastAt = now;
        return true;
    }

    private void Finish(uint timestamp, TimeSpan now)
    {
        _inEvent = false;
        _ended = true;
        _endedTimestamp = timestamp;
        _endedAt = now;
        _lastAt = now;
    }
}

/// <summary>受けた DTMF を、上限つきで覚える（越えたら古いものから捨てる）。スレッド安全ではない。</summary>
public sealed class DtmfBuffer(int max)
{
    /// <summary>DTMF の字（RTP イベントの番号 0〜15 の順）。</summary>
    public const string Keys = "0123456789*#ABCD";

    private readonly System.Text.StringBuilder _text = new();

    /// <summary>RTP イベントの番号を足す。字でないもの（16 以上。フックフラッシュなど）は足さず、false を返す。</summary>
    public bool Append(byte key)
    {
        if (key >= Keys.Length)
        {
            return false;
        }
        _text.Append(Keys[key]);
        if (_text.Length > max)
        {
            _text.Remove(0, _text.Length - max);
        }
        return true;
    }

    public void Clear() => _text.Clear();

    public override string ToString() => _text.ToString();
}