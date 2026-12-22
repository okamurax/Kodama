using System.IO;

namespace Kodama.Phone;

/// <summary>
/// 設定とデータの置き場所。ふだんは %APPDATA%\Kodama（AI の作業フォルダだけ %LOCALAPPDATA%\Kodama）。
/// 環境変数 KODAMA_DATA_DIR があれば、どちらもそのフォルダにする。別の設定で 2 つ目の KodamaPhone を動かすとき
/// （画面の確かめなど。2026-12-22。ふだんの電話機の設定を読むと、同じ電話機として SIP サーバーに登録してしまう）。
/// </summary>
internal static class DataFolder
{
    public const string EnvironmentVariable = "KODAMA_DATA_DIR";

    /// <summary>電話機・アドレス帳・接続先・画面の設定を置くフォルダ。</summary>
    public static string Roaming { get; } = Override() ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Kodama");

    /// <summary>AI の作業フォルダを置くフォルダ。</summary>
    public static string Local { get; } = Override() ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kodama");

    private static string? Override()
    {
        var dir = Environment.GetEnvironmentVariable(EnvironmentVariable);
        return string.IsNullOrWhiteSpace(dir) ? null : Path.GetFullPath(dir!.Trim());
    }
}
