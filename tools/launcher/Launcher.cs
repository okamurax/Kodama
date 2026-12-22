// KodamaPhone の起動用のアプリ（Tsuzuri の tools/launcher と同じ作り。2026-12-21）。
// Parallels の仮想マシンでは、共有フォルダ（\\Mac\Home）の exe の窓は、Mac の Dock に Kodama のアイコンでなく Parallels のアイコン（Dock Helper）で出る。
// Parallels は窓を出しているプロセスの exe で Mac のアプリを決めるので、この起動用のアプリ（C ドライブに置く exe。Kodama のアイコン付き）の
// プロセスの中で KodamaPhone を動かす（別の AppDomain で KodamaPhone.exe を実行する）。
// ApplicationBase を KodamaPhone.exe のフォルダにするので、部品（Terminal\・ConPty\・Ai\・WebView2 など）と設定は、今までどおり KodamaPhone.exe の隣のものを使う。
// 動かす KodamaPhone.exe のパスは、この exe の隣の target.txt の 1 行目（tools/win-launcher.ps1 が書く）。
using System;
using System.IO;
using System.Reflection;
using System.Windows.Forms;

[assembly: AssemblyTitle("KodamaPhone")]
[assembly: AssemblyProduct("Kodama")]

internal static class Launcher
{
    [STAThread]   // WPF の窓を、このスレッドで出すため
    private static int Main(string[] args)
    {
        string target = null;
        try
        {
            var pointer = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "target.txt");
            if (File.Exists(pointer))
                foreach (var line in File.ReadAllLines(pointer))
                {
                    var text = Environment.ExpandEnvironmentVariables(line.Trim().Trim('"'));
                    if (text.Length > 0)
                    {
                        target = text;
                        break;
                    }
                }
        }
        catch (Exception)
        {
        }
        if (target == null || !File.Exists(target))
        {
            MessageBox.Show("KodamaPhone.exe が見つかりません。\n" + (target ?? "（target.txt がありません）") + "\n\n共有フォルダなら、つながっているかを確かめてください。",
                "Kodama", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return 1;
        }
        var setup = new AppDomainSetup
        {
            ApplicationBase = Path.GetDirectoryName(target),
            ConfigurationFile = target + ".config",
            ApplicationName = "KodamaPhone",
        };
        var domain = AppDomain.CreateDomain("KodamaPhone", null, setup);
        return domain.ExecuteAssembly(target, args);
    }
}
