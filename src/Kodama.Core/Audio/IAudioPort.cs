namespace Kodama.Core.Audio;

/// <summary>
/// 通話の音の出入り口（マイクとスピーカーなど）。通話（<see cref="Line.AudioPort"/>）に付けると、
/// 識別トーンの代わりにここから読んだ音を送り、相手から受けた音をここへ渡す。
/// 音は 8 kHz・16 ビット・モノラル（<see cref="Tones.SampleRate"/>）。
/// どちらのメソッドも通話のスレッドから呼ばれるので、すぐ戻ること（ほかのスレッドからも同時に呼ばれうる）。
/// </summary>
public interface IAudioPort
{
    /// <summary>
    /// 送る音を 1 かたまり（frame の長さ。20 ミリ秒 = <see cref="Tones.FrameSamples"/> サンプル）読んで、frame に入れる。
    /// まだ無ければ false を返す（そのかたまりは無音を送る）。
    /// </summary>
    bool ReadFrame(short[] frame);

    /// <summary>相手から受けた音を渡す（ふつう 20 ミリ秒ぶん）。配列は、渡したあと Kodama は使わない。</summary>
    void Play(short[] samples);
}
