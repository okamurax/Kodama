using System.IO;
using System.Speech.AudioFormat;
using System.Speech.Synthesis;
using Kodama.Core.Audio;

namespace Kodama.Phone;

/// <summary>
/// テスト音声。Windows の音声合成（日本語の声があればそれ）で「こちらは電話機 101 です…」を 8 kHz の音にする。
/// 音声合成が使えなければ、声に似た音（<see cref="TestClips.SpeechLike"/>）で代わりにする。
/// </summary>
public static class TestVoice
{
    /// <summary>1 回流すごとにはさむ無音。</summary>
    public static readonly TimeSpan Gap = TimeSpan.FromSeconds(1);

    /// <summary>電話機 number のテスト音声を作る（数秒かかることがあるので、画面のスレッドでは呼ばない）。</summary>
    /// <param name="usedSynthesis">音声合成で作れたら true。代わりの音なら false。</param>
    public static short[] Make(string number, out bool usedSynthesis)
    {
        try
        {
            using var synth = new SpeechSynthesizer();
            var japanese = synth.GetInstalledVoices()
                .Where(v => v.Enabled && v.VoiceInfo.Culture.Name == "ja-JP")
                .Select(v => v.VoiceInfo.Name)
                .FirstOrDefault();
            if (japanese is not null)
            {
                synth.SelectVoice(japanese);
            }
            using var stream = new MemoryStream();
            synth.SetOutputToAudioStream(stream, new SpeechAudioFormatInfo(Tones.SampleRate, AudioBitsPerSample.Sixteen, AudioChannel.Mono));
            synth.Speak(japanese is not null
                ? $"こちらは、電話機 {number} です。音声のテストをしています。いち、に、さん、し、ご。"
                : $"This is phone {number}. Testing audio. One, two, three, four, five.");
            synth.SetOutputToNull();

            var bytes = stream.ToArray();
            var samples = new short[bytes.Length / 2];
            Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * 2);
            if (samples.Any(s => s != 0))
            {
                usedSynthesis = true;
                return samples;
            }
        }
        catch (Exception)
        {
            // 音声合成が使えない。下の代わりの音にする。
        }
        usedSynthesis = false;
        return TestClips.SpeechLike(TimeSpan.FromSeconds(4));
    }
}
