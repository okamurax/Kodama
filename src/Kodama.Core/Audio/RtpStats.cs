namespace Kodama.Core.Audio;

/// <summary>
/// 受けた RTP の統計（RFC 3550 のやり方）。届いた数・抜けた数・順番の乱れ・ジッタ。
/// どのスレッドから呼んでもよい。
/// </summary>
public sealed class RtpStats
{
    /// <summary>これより大きく飛んだ・戻った番号は、送り手が番号を振り直したと見なす。</summary>
    private const int MaxDropout = 3000;
    private const int MaxMisorder = 100;
    private const int SequenceModulus = 1 << 16;

    private readonly object _lock = new();
    private bool _started;
    private uint _ssrc;
    private ushort _maxSeq;
    private long _cycles;
    private long _baseSeq;
    private long _received;
    private long _outOfOrder;
    private long _duplicates;
    private long _restarts;
    private double _jitter;
    private long _lastTransit;
    private bool _hasTransit;
    private readonly HashSet<long> _recent = new();
    private readonly Queue<long> _recentOrder = new();

    /// <summary>届いた数（重なって届いたものも数える）。</summary>
    public long Received { get { lock (_lock) { return _received; } } }

    /// <summary>
    /// 抜けた数（届くはずの数 − 届いた数。重なりは除く）。遅れて届けば減る。負にはならない。
    /// </summary>
    public long Lost
    {
        get
        {
            lock (_lock)
            {
                if (!_started)
                {
                    return 0;
                }
                var expected = _cycles + _maxSeq - _baseSeq + 1;
                return Math.Max(0, expected - (_received - _duplicates));
            }
        }
    }

    /// <summary>順番が前後して届いた数。</summary>
    public long OutOfOrder { get { lock (_lock) { return _outOfOrder; } } }

    /// <summary>同じ番号が重なって届いた数。</summary>
    public long Duplicates { get { lock (_lock) { return _duplicates; } } }

    /// <summary>送り手が替わった・番号を振り直したと見なした回数。</summary>
    public long Restarts { get { lock (_lock) { return _restarts; } } }

    /// <summary>ジッタ（ミリ秒）。届く間隔のゆらぎ。</summary>
    public double JitterMs { get { lock (_lock) { return _jitter * 1000.0 / Tones.SampleRate; } } }

    /// <summary>
    /// 1 個届いたことを記録する。arrival は届いた時刻（どこから数えてもよい。進む向きだけ使う）。
    /// </summary>
    public void OnPacket(uint ssrc, ushort sequence, uint timestamp, TimeSpan arrival)
    {
        lock (_lock)
        {
            if (!_started || ssrc != _ssrc)
            {
                if (_started)
                {
                    _restarts++;
                }
                Restart(ssrc, sequence);
            }
            else
            {
                var delta = (ushort)(sequence - _maxSeq);
                if (delta == 0)
                {
                    _duplicates++;
                }
                else if (delta < MaxDropout)
                {
                    // 順番どおり（少し抜けていてもよい）。
                    if (sequence < _maxSeq)
                    {
                        _cycles += SequenceModulus;
                    }
                    _maxSeq = sequence;
                }
                else if (delta <= SequenceModulus - MaxMisorder)
                {
                    // 大きく飛んだ。送り手が番号を振り直した。
                    _restarts++;
                    Restart(ssrc, sequence);
                }
                else
                {
                    // 少し前の番号（遅れて届いた・重なって届いた）。
                    var back = (ushort)(_maxSeq - sequence);
                    var extended = _cycles + _maxSeq - back;
                    if (_recent.Contains(extended))
                    {
                        _duplicates++;
                    }
                    else
                    {
                        _outOfOrder++;
                    }
                    Remember(extended);
                    _received++;
                    UpdateJitter(timestamp, arrival);
                    return;
                }
            }

            Remember(_cycles + _maxSeq);
            _received++;
            UpdateJitter(timestamp, arrival);
        }
    }

    private void Restart(uint ssrc, ushort sequence)
    {
        // 前の送り手の分の「抜け」は持ち越さない（届いた数は通して数える）。
        var keep = _started ? (_received - _duplicates) : 0;
        _started = true;
        _ssrc = ssrc;
        _maxSeq = sequence;
        _cycles = 0;
        _baseSeq = sequence - keep;
        _hasTransit = false;
        _recent.Clear();
        _recentOrder.Clear();
    }

    private void Remember(long extended)
    {
        if (_recent.Add(extended))
        {
            _recentOrder.Enqueue(extended);
            while (_recentOrder.Count > MaxMisorder * 2)
            {
                _recent.Remove(_recentOrder.Dequeue());
            }
        }
    }

    private void UpdateJitter(uint timestamp, TimeSpan arrival)
    {
        var arrivalUnits = (long)(arrival.TotalSeconds * Tones.SampleRate);
        var transit = arrivalUnits - timestamp;
        if (_hasTransit)
        {
            var d = Math.Abs(transit - _lastTransit);
            // 時刻の振り直しなどで大きく飛んだものは、ゆらぎに数えない。
            if (d < Tones.SampleRate * 10)
            {
                _jitter += (d - _jitter) / 16.0;
            }
        }
        _lastTransit = transit;
        _hasTransit = true;
    }
}
