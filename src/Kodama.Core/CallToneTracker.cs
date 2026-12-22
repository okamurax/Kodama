namespace Kodama.Core;

/// <summary>電話機が自分で鳴らす、通話の進み具合の音。</summary>
public enum CallTone
{
    /// <summary>鳴らさない。</summary>
    None,

    /// <summary>呼出音（発信して、相手が鳴っている間）。</summary>
    Ringback,

    /// <summary>話中音（相手が切った・つながらなかったとき、少しの間）。</summary>
    Busy,

    /// <summary>切断音（自分で切った・転送したとき、短く）。</summary>
    Hangup,
}

/// <summary>画面の読み直し 1 回分の、通話の枠 1 つの様子。Key は枠ごとに同じオブジェクト。</summary>
public readonly record struct CallToneLine(object Key, CallState State, int EndCount, CallEndCause LastEndCause);

/// <summary>
/// 通話の進み具合の音を、いつ鳴らすか決める。選んでいる通話（声の通話。マイクとスピーカーを使うなら、それを付ける通話）だけが対象。
/// ・呼出音: 声の通話が発信して相手が鳴っている間。ただし相手側が音を流してきたら（183 のアーリーメディア。
///   網の呼出音や「おかけになった番号は…」の案内）、そちらを聞かせるため、その発信の間は鳴らさない。
/// ・話中音: 声の通話が、相手が切った・つながらなかったで終わったら <see cref="BusyLength"/> の間。
///   どれかの枠で新しく何か始まったら（発信・着信・通話）やめる。
/// ・切断音: 声の通話を、自分で切った・取り消した・転送したら <see cref="HangupLength"/> の間。
/// 着信のまま終わった（断った・相手が取り消した）ときは、どちらも鳴らさない。
/// </summary>
public sealed class CallToneTracker
{
    /// <summary>話中音を鳴らす長さ（話中音の音そのものと同じ 3 秒）。</summary>
    public static readonly TimeSpan BusyLength = TimeSpan.FromSeconds(3);

    /// <summary>切断音を鳴らす長さ（切断音の音そのものと同じ 0.35 秒）。</summary>
    public static readonly TimeSpan HangupLength = TimeSpan.FromMilliseconds(350);

    private readonly Dictionary<object, CallToneLine> _previous = new();
    private object? _previousVoice;
    private bool _earlyMediaHeard;
    private TimeSpan? _busyUntil;
    private CallTone _ending = CallTone.None;

    /// <summary>
    /// 今鳴らす音を決める。lines は全部の電話機の全部の枠、voice は声の通話の枠の Key（無ければ null）、
    /// hearingEarlyMedia は声の通話で相手からの音が今届いているか、now は単調に進む時刻。
    /// </summary>
    public CallTone Decide(IReadOnlyList<CallToneLine> lines, object? voice, bool hearingEarlyMedia, TimeSpan now)
    {
        var somethingStarted = false;
        foreach (var line in lines)
        {
            if (!_previous.TryGetValue(line.Key, out var before))
            {
                before = line with { State = CallState.Idle };
            }
            if (before.State == CallState.Idle && line.State != CallState.Idle)
            {
                somethingStarted = true;
            }
            // 声の通話が終わった（前回の読み直しで声の通話だった枠の、終わった回数が増えた）。
            if (ReferenceEquals(line.Key, _previousVoice) && line.EndCount != before.EndCount
                && before.State != CallState.RingingIn)
            {
                switch (line.LastEndCause)
                {
                    case CallEndCause.Remote or CallEndCause.Failed:
                        _ending = CallTone.Busy;
                        _busyUntil = now + BusyLength;
                        break;
                    case CallEndCause.Local or CallEndCause.Transferred:
                        _ending = CallTone.Hangup;
                        _busyUntil = now + HangupLength;
                        break;
                }
            }
        }
        if (somethingStarted)
        {
            _busyUntil = null;
        }

        _previous.Clear();
        foreach (var line in lines)
        {
            _previous[line.Key] = line;
        }
        _previousVoice = voice;

        var voiceState = voice is null ? CallState.Idle : lines.FirstOrDefault(l => ReferenceEquals(l.Key, voice)).State;
        if (voiceState is CallState.Dialing or CallState.RingingOut)
        {
            _earlyMediaHeard |= voiceState == CallState.RingingOut && hearingEarlyMedia;
        }
        else
        {
            _earlyMediaHeard = false;
        }

        if (voiceState == CallState.RingingOut && !_earlyMediaHeard)
        {
            return CallTone.Ringback;
        }
        if (_busyUntil is { } until && now < until)
        {
            return _ending;
        }
        _busyUntil = null;
        return CallTone.None;
    }
}
