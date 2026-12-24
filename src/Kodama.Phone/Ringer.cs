using Kodama.Core;
using Kodama.Core.Audio;
using NAudio.Wave;

namespace Kodama.Phone;

/// <summary>
/// 着信音を、選んだスピーカーで鳴らす。マイクとスピーカーで話しているかどうかに関係なく鳴る（通話の音とは別に出す）。
/// 画面の読み直しのたびに <see cref="Update"/> で鳴らし方を伝える。同じなら何もしない。
/// </summary>
public sealed class Ringer : IDisposable
{
    private readonly ClipPlayer _player = new();
    private RingtoneKind _kind = RingtoneKind.Trill;
    private RingMode _mode = RingMode.Silent;

    /// <summary>鳴らす機器を開けなかったときに呼ばれる（理由の文）。</summary>
    public event Action<string>? Failed
    {
        add => _player.Failed += value;
        remove => _player.Failed -= value;
    }

    /// <summary>着信音の種類。鳴っている途中で変えたら、新しい音で鳴らし直す。</summary>
    public RingtoneKind Kind
    {
        get => _kind;
        set
        {
            if (_kind != value)
            {
                _kind = value;
                Restart();
            }
        }
    }

    /// <summary>鳴らすスピーカーの番号（<see cref="SoundDevice.DefaultDevice"/> は既定の機器）。</summary>
    public int Device
    {
        get => _player.Device;
        set
        {
            if (_player.Device != value)
            {
                _player.Device = value;
                Restart();
            }
        }
    }

    /// <summary>音量（0〜1）。鳴っている途中でも、すぐ変わる。</summary>
    public float Volume
    {
        get => _player.Volume;
        set => _player.Volume = value;
    }

    /// <summary>今の鳴らし方。試し聞きの最中は Silent のまま。</summary>
    public RingMode Mode => _mode;

    /// <summary>鳴らし方を変える。同じなら何もしない（鳴っている音を初めからやり直さない）。</summary>
    public void Update(RingMode mode)
    {
        if (_mode != mode)
        {
            _mode = mode;
            Restart();
        }
    }

    /// <summary>鳴っている途中なら、機器を開き直して鳴らし直す（スピーカーが抜き差しされたとき）。</summary>
    public void Reopen()
    {
        if (_mode != RingMode.Silent)
        {
            Restart();
        }
    }

    /// <summary>今の着信音を 1 回だけ鳴らす（試し聞き）。着信で鳴っているときは何もしない。</summary>
    public void Preview()
    {
        if (_mode != RingMode.Silent)
        {
            return;
        }
        var clip = Ringtones.Make(_kind);
        if (clip.Length == 0)
        {
            _player.Stop();
            return;
        }
        _player.Play(clip, loop: false);
    }

    private void Restart()
    {
        var clip = _mode switch
        {
            RingMode.Ring => Ringtones.Make(_kind),
            RingMode.CallWaiting => Ringtones.CallWaiting(),
            _ => Array.Empty<short>(),
        };
        if (clip.Length > 0)
        {
            _player.Play(clip, loop: true);
        }
        else
        {
            _player.Stop();
        }
    }

    public void Dispose()
    {
        _mode = RingMode.Silent;
        _player.Dispose();
    }
}

/// <summary>
/// 16 kHz の音を、選んだスピーカーで鳴らす（くり返すか、1 回で終わる）。通話の音とは別に出すので、通話の音と混ざって聞こえる。
/// </summary>
public sealed class ClipPlayer : IDisposable
{
    private static readonly WaveFormat Format = new(Ringtones.SampleRate, 16, 1);

    private WaveOutEvent? _output;
    private LoopProvider? _provider;
    private float _volume = 1f;

    /// <summary>鳴らす機器を開けなかったときに呼ばれる（理由の文）。</summary>
    public event Action<string>? Failed;

    /// <summary>鳴らすスピーカーの番号。変えると、次に鳴らすときから使う。</summary>
    public int Device { get; set; } = SoundDevice.DefaultDevice;

    /// <summary>音量（0〜1）。鳴っている途中でも、すぐ変わる。</summary>
    public float Volume
    {
        get => _volume;
        set
        {
            _volume = Math.Max(0, Math.Min(1, value));
            if (_provider is { } provider)
            {
                provider.Volume = _volume;
            }
        }
    }

    /// <summary>音を初めから鳴らす（鳴っていた音は止める）。開けなければ Failed を呼んで false。</summary>
    public bool Play(short[] clip, bool loop)
    {
        Stop();
        var provider = new LoopProvider(clip, loop) { Volume = _volume };
        var output = new WaveOutEvent { DeviceNumber = Device, DesiredLatency = 150 };
        try
        {
            output.Init(provider);
            output.Play();
        }
        catch (Exception ex) when (ex is NAudio.MmException or InvalidOperationException or ArgumentException)
        {
            output.Dispose();
            Failed?.Invoke(ex.Message);
            return false;
        }
        _output = output;
        _provider = provider;
        return true;
    }

    public void Stop()
    {
        var output = _output;
        _output = null;
        _provider = null;
        if (output is not null)
        {
            SoundDevice.Close(output);
        }
    }

    public void Dispose() => Stop();

    /// <summary>音を初めからくり返す（loop が false なら 1 回で終わる）。音量はここで掛ける。</summary>
    private sealed class LoopProvider : IWaveProvider
    {
        private readonly short[] _clip;
        private readonly bool _loop;
        private int _position;

        public LoopProvider(short[] clip, bool loop)
        {
            _clip = clip;
            _loop = loop;
        }

        public volatile float Volume;

        public WaveFormat WaveFormat => Format;

        public int Read(byte[] buffer, int offset, int count)
        {
            var volume = Volume;
            var written = 0;
            while (written + 1 < count)
            {
                if (_position == _clip.Length)
                {
                    if (!_loop)
                    {
                        break;
                    }
                    _position = 0;
                }
                var sample = (short)Math.Round(_clip[_position++] * volume);
                buffer[offset + written] = (byte)sample;
                buffer[offset + written + 1] = (byte)(sample >> 8);
                written += 2;
            }
            return written;
        }
    }
}
