using System.Windows;
using System.Windows.Threading;

namespace Kodama.Phone;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        // SIPSorcery は、答えを待つ間スレッドを止める所がある（登録など）。電話機が多くても詰まらないよう、スレッドの下限を上げておく。
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.SetMinThreads(Math.Max(minWorker, 64), Math.Max(minIo, 64));

        DispatcherUnhandledException += OnUnhandled;

        // 画面を GPU を使わずに描くか（KodamaPhone.ini の SoftwareRendering=true。初めは無い＝GPU を使う）。窓を作る前に決める。
        // Tsuzuri の softwareRendering と同じ（仮想マシンの仮想 GPU では、端末の WebGL の字が崩れたり、窓がちらついたりする）。
        // 端末（WebView2 と xterm.js）も GPU を使わず、字の要素で描く（TerminalView.NoGpu。terminal.html の ?gpu=0）。
        if (string.Equals(PhoneSettings.Load().Get(PhoneSettings.SoftwareRendering), "true", StringComparison.OrdinalIgnoreCase))
        {
            System.Windows.Media.RenderOptions.ProcessRenderMode = System.Windows.Interop.RenderMode.SoftwareOnly;
            Terminal.TerminalView.NoGpu = true;
        }

        base.OnStartup(e);
    }

    private static void OnUnhandled(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // 画面の操作で思わぬ例外が出ても、電話ごと落とさない。
        MessageBox.Show(e.Exception.Message, "Kodama", MessageBoxButton.OK, MessageBoxImage.Warning);
        e.Handled = true;
    }
}
