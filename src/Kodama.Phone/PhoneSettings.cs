using System.IO;
using System.Text;

namespace Kodama.Phone;

/// <summary>
/// 次に起動したときも残しておく設定（着信音の種類と音量）。%APPDATA%\Kodama\KodamaPhone.ini に「名前=値」で書く。
/// 読めない・書けないときは、黙って既定の値を使う（設定が残らないだけで、電話は使える）。
/// </summary>
public sealed class PhoneSettings
{
    private static readonly string FilePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kodama", "KodamaPhone.ini");

    /// <summary>
    /// 画面を GPU を使わずに描くか（true で GPU を使わない。画面からは変えず、KodamaPhone を閉じてから手で書く。次の起動から効く）。
    /// 仮想マシンで使うとき用（Tsuzuri の softwareRendering と同じ。App.OnStartup）。
    /// </summary>
    public const string SoftwareRendering = "SoftwareRendering";

    private readonly Dictionary<string, string> _values = new(StringComparer.OrdinalIgnoreCase);

    public static PhoneSettings Load()
    {
        var settings = new PhoneSettings();
        try
        {
            if (File.Exists(FilePath))
            {
                foreach (var line in File.ReadAllLines(FilePath, Encoding.UTF8))
                {
                    var equals = line.IndexOf('=');
                    if (equals > 0 && !line.StartsWith("#", StringComparison.Ordinal))
                    {
                        settings._values[line.Substring(0, equals).Trim()] = line.Substring(equals + 1).Trim();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        return settings;
    }

    public string? Get(string name) => _values.TryGetValue(name, out var value) ? value : null;

    public void Set(string name, string value)
    {
        _values[name] = value;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            var lines = new List<string> { "# KodamaPhone の設定（画面で変えると書き直される）" };
            lines.AddRange(_values.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{p.Key}={p.Value}"));
            File.WriteAllLines(FilePath, lines, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
