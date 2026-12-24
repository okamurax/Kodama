using System.Diagnostics;

namespace Kodama.Core.Audio;

/// <summary>
/// マイクとスピーカーが動き続けているかを見張る（2026-12-23 のレビュー。前は、通話中にヘッドセットが抜けても気づかず、
/// 無音のまま続いた）。機器が止まったと知らせてきたときと、知らせずに音のやり取りが途絶えたときの、どちらも拾う。
/// どのメソッドも、どのスレッドから呼んでもよい。
/// </summary>
/// <param name="limit">音のやり取りがこれだけ途絶えたら、止まったとみなす。</param>
/// <param name="clock">時計（テスト用）。null なら実際の時間。</param>
public sealed class DeviceWatch(TimeSpan limit, Func<TimeSpan>? clock = null)
{
    private readonly Func<TimeSpan> _clock = clock ?? RealClock();
    private readonly object _lock = new();
    private TimeSpan? _mic;
    private TimeSpan? _speaker;
    private string? _stopped;

    /// <summary>機器を開いた。ここから見張る。</summary>
    public void Start()
    {
        lock (_lock) { _mic = _speaker = _clock(); }
    }

    /// <summary>マイクから音が届いた（無音でも、届いていれば動いている）。</summary>
    public void MicBeat()
    {
        lock (_lock) { _mic = _clock(); }
    }

    /// <summary>スピーカーが、次に鳴らす音を取りに来た。</summary>
    public void SpeakerBeat()
    {
        lock (_lock) { _speaker = _clock(); }
    }

    /// <summary>機器が止まったと知らせてきた（最初の知らせだけを覚える）。</summary>
    public void Stopped(string what, Exception? error)
    {
        lock (_lock) { _stopped ??= error is null ? $"{what}が止まった" : $"{what}が止まった（{error.Message}）"; }
    }

    /// <summary>止まっているなら、そのわけ。動いているなら null。</summary>
    public string? Problem
    {
        get
        {
            lock (_lock)
            {
                if (_stopped != null)
                {
                    return _stopped;
                }
                var now = _clock();
                return now - _mic > limit ? "マイクから音が来なくなった"
                    : now - _speaker > limit ? "スピーカーが音を受け取らなくなった"
                    : null;
            }
        }
    }

    private static Func<TimeSpan> RealClock()
    {
        var clock = Stopwatch.StartNew();
        return () => clock.Elapsed;
    }
}
