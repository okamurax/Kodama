namespace Kodama.Core;

/// <summary>着信の鳴らし方。</summary>
public enum RingMode
{
    /// <summary>鳴らさない。</summary>
    Silent,

    /// <summary>着信音をくり返す。</summary>
    Ring,

    /// <summary>通話中の次の着信を知らせる、短い音をくり返す。</summary>
    CallWaiting,
}

/// <summary>
/// 鳴っている通話の枠と、話しているかどうかから、着信の鳴らし方を決める。
/// 話していなければ着信音。話している最中に鳴り始めた着信は、通話中の知らせ（短い音）。
/// 話し始める前から鳴っていた着信は、すぐには知らせない。PBX が同じ着信を何台かに同時に鳴らしているとき（一斉着信）、
/// 1 台で出ると、ほかの台の呼び出しは PBX が取り消すまで一瞬残る。それを「次の着信」と取り違えて鳴らさないため。
/// <see cref="Grace"/> を過ぎても鳴っていれば、別の着信とみなして知らせる。
/// </summary>
public sealed class RingTracker
{
    /// <summary>話し始める前から鳴っていた着信を、別の着信とみなすまでの時間。</summary>
    public static readonly TimeSpan Grace = TimeSpan.FromSeconds(2);

    /// <summary>鳴っている枠ごとに、鳴り始めたとき話していたか。</summary>
    private readonly Dictionary<object, bool> _startedWhileTalking = new();
    private bool _wasTalking;
    private TimeSpan _talkingSince;

    /// <summary>
    /// 今の鳴らし方を決める。ringing は今鳴っている枠（同じ枠は、鳴っている間は同じオブジェクト）、
    /// talking はマイクとスピーカーで話しているか、now は単調に進む時刻。
    /// </summary>
    public RingMode Decide(IEnumerable<object> ringing, bool talking, TimeSpan now)
    {
        if (talking && !_wasTalking)
        {
            _talkingSince = now;
        }
        _wasTalking = talking;

        var current = new HashSet<object>(ringing);
        foreach (var gone in _startedWhileTalking.Keys.Where(k => !current.Contains(k)).ToList())
        {
            _startedWhileTalking.Remove(gone);
        }
        foreach (var line in current.Where(l => !_startedWhileTalking.ContainsKey(l)))
        {
            _startedWhileTalking[line] = talking;
        }

        if (current.Count == 0)
        {
            return RingMode.Silent;
        }
        if (!talking)
        {
            return RingMode.Ring;
        }
        return _startedWhileTalking.Values.Any(v => v) || now - _talkingSince >= Grace
            ? RingMode.CallWaiting
            : RingMode.Silent;
    }
}
