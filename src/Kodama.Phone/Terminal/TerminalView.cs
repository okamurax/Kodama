// Tsuzuri（同じ持ち主のアプリ。MIT）の Views/TerminalView.cs を写したもの（2026-12-21）。KodamaPhone のターミナルのタブで使う。
// 直すときは、Tsuzuri 側の直しも見て、合わせるかを考える。
#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace Kodama.Phone.Terminal
{
    /// <summary>
    /// AI の会話・共通ターミナルの端末（SPEC 19章。2026-10-24。セッションの切り替えのウィンドウに置く）。中では PowerShell が動き、`claude` で Claude Code の画面がそのまま動く。
    ///
    /// 描くのは WebView2 の中の xterm.js（Terminal/terminal.html。VS Code の端末と同じもの）、
    /// claude.exe とは ConPTY（Views/PseudoConsole）でつなぐ。どれも正式に公開・保守されている部品で、
    /// 前に試した「コンソールの窓を入れ子にする」形のような小細工は要らない。
    ///
    /// ページの用意ができたら（ready）、その桁数と行数で、渡されたコマンド（PowerShell。最初は中で claude も起動する）を動かす。
    /// 終わったら、Enter で新しく起動し直す（そのときのコマンドは、また尋ねる。AI の会話では PowerShell だけになる）。
    /// タブを閉じるとき・エディタを閉じるときは Dispose で、中のプログラムも WebView2 も片付ける（2026-10-27）。
    /// </summary>
    public sealed class TerminalView : Border, IDisposable
    {
        /// <summary>ページを出す仮の宿の名前。exe の隣の Terminal フォルダをこの名前で見せる。</summary>
        private const string HostName = "kodama.local";

        /// <summary>この宿の下だけを開く（2026-10-27）。ほかへ移ろうとしたら止める。</summary>
        private const string PageOrigin = "https://" + HostName + "/";

        /// <summary>
        /// GPU を使わずに描くか（2026-12-11。設定の softwareRendering が true のとき。App が窓を作る前に入れる。利用者の判断: 仮想マシンの仮想 GPU をやめる）。
        /// WebView2 に GPU を使わせず（--disable-gpu）、端末の xterm.js も WebGL で描かずに、文字の要素で描く（terminal.html の ?gpu=0）。
        /// </summary>
        public static bool NoGpu;

        private readonly Func<string> _commandLine;
        private readonly Func<string> _folder;
        private readonly Func<System.Collections.Generic.IDictionary<string, string>> _environment;
        private WebView2 _web = NewWeb();

        /// <summary>端末を描く WebView2 を作る（初めと、ブラウザのプロセスが落ちて作り直すとき）。</summary>
        private static WebView2 NewWeb()
        {
            var web = new WebView2();
            // ページが出るまでの一瞬、白く光らないように、地をエディタの色にしておく。
            web.DefaultBackgroundColor = System.Drawing.Color.FromArgb(0x10, 0x18, 0x27);
            // ファイルやリンクを落としても、ページがそれを開きに行かないようにする（2026-10-27。落とすと端末のページから離れてしまう）。
            web.AllowExternalDrop = false;
            return web;
        }
        private readonly JavaScriptSerializer _json = new JavaScriptSerializer();

        private PseudoConsole _console;

        /// <summary>知らせを受けている CoreWebView2。片付けるときに外す。用意できるまでと、片付けたあとは null。</summary>
        private CoreWebView2 _core;

        private bool _ready;
        private bool _initialized;
        private bool _disposed;
        private bool _webReleased;

        /// <summary>ページを描くプロセスが落ちて読み直している（次の ready で、続きを描き直させる）。</summary>
        private bool _reloading;

        private int _columns = 80;
        private int _rows = 24;

        // 出力はためて、まとめて渡す（2026-10-27）。前は 8KB ごとに画面のスレッドへ頼んでいて（優先度も普通）、
        // 出力が多いとき（長い差分など）にエディタの打鍵や描画が待たされた。
        // ためる口は読む側のスレッド、渡すのは画面のスレッド。頼みは1つだけ出しておく。静かな所からの最初の分は普通の優先度（Normal。2026-10-28。打った文字のエコーを待たせない）、
        // 出力が続いている間の分と見えていない端末の分は Background で動かす（QueueOutput。2026-12-08）。
        private readonly object _outputGate = new object();
        private readonly StringBuilder _output = new StringBuilder();
        private PseudoConsole _outputConsole;
        private bool _flushQueued;

        /// <param name="commandLine">起動するコマンド（exe のパスと引数。AI の会話では powershell.exe）。起動するたびに尋ねる。null を返せば起動しない。</param>
        /// <param name="folder">起動するフォルダ（AI の会話では、戻した会話を始めたフォルダか作業フォルダ）。起動するたびに尋ねる。</param>
        /// <param name="environment">中のプログラムにだけ足す環境変数（起動するたびに尋ねる。無ければ null）。</param>
        public TerminalView(Func<string> commandLine, Func<string> folder, Func<System.Collections.Generic.IDictionary<string, string>> environment = null)
        {
            _commandLine = commandLine;
            _folder = folder;
            _environment = environment;

            Background = ResourceBrush("PageBackground");
            IsVisibleChanged += delegate
            {
                _visibleForOutput = IsVisible;
                // 見えなくなった端末には、流れの制御をしない（ページの動きが遅くされるので、中のプログラムを待たせない）。渡すのをやめていた分を渡す
                if (!IsVisible && _flow.Holding) FlushOutput();
                // 見えるようになった: 見えない間にまとめて渡すつもりでためていた分を、すぐ渡す
                if (IsVisible && _hiddenFlush != null && _hiddenFlush.IsEnabled)
                {
                    _hiddenFlush.Stop();
                    FlushOutput();
                }
            };

            Child = _web;

            Loaded += delegate { Initialize(); };
        }

        /// <summary>
        /// Shift+Enter を改行にする（2026-12-08。利用者の希望。AI の会話の端末だけ。中の claude に ESC + CR を送る。terminal.html）。
        /// 共通ターミナルは false のまま（PowerShell・機器では Shift+Enter に意味が無い）。ページが用意できるたびに伝える（表示を作り直したあとも）。
        /// </summary>
        public bool ShiftEnterNewline;

        /// <summary>true の間、どの端末でも打ったキーを捨てる（Tsuzuri の起動が落ち着くまで。MainWindow.Boot.cs。端末のキーは WPF の入力を通らないので、ここで見る）。</summary>
        public static bool InputBlocked;

        /// <summary>端末のタイトルが変わった（中のプログラムが付けたもの。PowerShell・Claude Code など）。</summary>
        public event Action<string> TitleChanged;

        /// <summary>端末を押したのにキーボードが来ていない（2026-11-08）。エディタが端末にキーボードを渡し直す。</summary>
        public event Action FocusRequested;

        /// <summary>利用者が打った（貼り付けた）文字を中のプログラムに送った（2026-11-08。共通ターミナルで、Enter を見る）。</summary>
        public event Action<string> UserInput;

        /// <summary>中のプログラムの出力を画面に書いた（2026-11-08。共通ターミナルで、出力が落ち着いたかを見る）。</summary>
        public event Action OutputWritten;

        /// <summary>中のプログラムが終わった（exit など。自分で終わらせたときは来ない）。共通ターミナルが、送りかけの行を止める（2026-12-08）。</summary>
        public event Action Ended;

        /// <summary>
        /// 打ったのと同じに、中のプログラムへ文字を送る（2026-11-08。共通ターミナルに Claude の文字を置く）。
        /// UserInput は起こさない。動いていなければ false。
        /// </summary>
        public bool WriteInput(string text)
        {
            if (_disposed || string.IsNullOrEmpty(text) || !IsRunning) return false;
            _console.Write(text);
            return true;
        }

        /// <summary>
        /// 利用者が端末で打ったのと同じに送る（UserInput も起こす）。ページから届いた打鍵と、
        /// キーボードを端末へ渡す途中に見えない欄で受けた字（2026-12-18。SessionSwitcherView.FocusLive）。
        /// </summary>
        public void TypeByUser(string text)
        {
            if (string.IsNullOrEmpty(text) || InputBlocked) return;
            SendKeys(text);
            var input = UserInput;
            if (input != null && IsRunning) input(text);
        }

        /// <summary>ページの中で式を動かし、その値（JSON）を返す（2026-11-08。terminal.html の tsuzuriScreen）。用意できていなければ null。</summary>
        public System.Threading.Tasks.Task<string> RunScriptAsync(string script)
        {
            if (_core == null || !_ready || _webReleased) return null;
            try
            {
                return _core.ExecuteScriptAsync(script);
            }
            catch (Exception)
            {
                return null;   // 表示のプロセスが落ちた直後など
            }
        }


        public bool IsRunning
        {
            get { return _console != null && !_console.HasExited; }
        }

        /// <summary>中のプログラムとそこから起動したもののプロセスの番号（動いていなければ空。どのスレッドから呼んでもよい。通信の解析）。</summary>
        public int[] ProcessIds()
        {
            var console = _console;
            return console == null ? new int[0] : console.ProcessIds();
        }

        /// <summary>そのプロセスが、中のプログラムとそこから起動したものか（動いていなければ false。どのスレッドから呼んでもよい。パイプの頼みの会話を確かめる。AiCaller）。</summary>
        public bool HoldsProcess(int processId)
        {
            var console = _console;
            return console != null && console.Holds(processId);
        }

        /// <summary>端末にキーボードを渡す。欄を出したとき。</summary>
        public void FocusTerminal()
        {
            if (_webReleased) return;

            _web.Focus();
            if (_core != null)
            {
                try
                {
                    _core.PostWebMessageAsJson("{\"type\":\"focus\"}");
                }
                catch (Exception)
                {
                    // 表示のプロセスが落ちた直後など。
                }
            }
        }

        /// <summary>
        /// 中のプログラムを終わらせて、起動し直す（起動するコマンドは、また commandLine に尋ねる）。
        /// KodamaPhone の「接続」で ssh を起動するのに使う（2026-12-21 に KodamaPhone で足した。Tsuzuri には無い）。
        /// ページの用意がまだなら何もしない（用意ができたときに起動する）。
        /// </summary>
        public void Restart()
        {
            if (_disposed || !_ready) return;
            // 前の出力の続きに混ざらないよう、行を改めて区切りを入れる（前の画面はそのまま残す。上に戻れば読める）
            Post("\r\n\x1b[90m―――― 起動し直しました ――――\x1b[0m\r\n");
            StartSession();
        }

        /// <summary>中のプログラムを終わらせる（起動し直す前）。</summary>
        public void Stop()
        {
            if (_console != null) _console.Dispose();
            _console = null;
        }

        /// <summary>
        /// タブを閉じるとき・エディタを閉じるとき（2026-10-27）。中のプログラムを終わらせ、WebView2 の知らせを外して片付ける。
        /// 前は Stop だけで、閉じたタブの WebView2（とその裏のブラウザのプロセス）が残っていた。
        /// </summary>
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            lock (_outputGate) System.Threading.Monitor.PulseAll(_outputGate);   // 上限で待っている読むスレッドを起こす
            if (_hiddenFlush != null) _hiddenFlush.Stop();

            Stop();
            TitleChanged = null;
            UserInput = null;
            OutputWritten = null;
            ReleaseWeb();
            Child = null;
        }

        private async void Initialize()
        {
            if (_initialized || _disposed) return;
            _initialized = true;

            try
            {
                // WebView2 の作業フォルダ。既定は exe の隣で、書けない場所のことがあるので、利用者のフォルダにする。
                var data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Kodama", "WebView2");
                // 窓がほかの窓に覆われていても描くようにする（2026-11-05）。画面のタブの切り替えで、次の画面を今の画面の後ろで先に描かせるため。
                // 既定では覆われた窓を描かないので、前に出たあとで端末が遅れて描かれた。
                // 作業フォルダが同じなら、どこで作っても同じ設定にしないと作れない（作るのはここだけ）。
                var options = new CoreWebView2EnvironmentOptions("--disable-features=CalculateNativeWinOcclusion" + (NoGpu ? " --disable-gpu" : string.Empty));
                var web = _web;
                var environment = await CoreWebView2Environment.CreateAsync(null, data, options);
                if (_disposed || !ReferenceEquals(web, _web)) return;   // 用意している間に閉じた・作り直した
                await web.EnsureCoreWebView2Async(environment);
                if (_disposed || !ReferenceEquals(web, _web)) return;

                var core = web.CoreWebView2;
                core.Settings.AreDefaultContextMenusEnabled = false;
                core.Settings.AreBrowserAcceleratorKeysEnabled = false;   // F5 で読み直す・Ctrl+F で探す等を止める（端末のキーにする）
                core.Settings.IsStatusBarEnabled = false;
                core.Settings.IsZoomControlEnabled = false;

                // 自動入力（前に打った言葉を候補に出す）を切る（2026-10-25）。入力補完が勝手に確定して、日本語の入力がおかしくなったため。
                core.Settings.IsGeneralAutofillEnabled = false;
                core.Settings.IsPasswordAutosaveEnabled = false;

                var pages = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Terminal");
                core.SetVirtualHostNameToFolderMapping(HostName, pages, CoreWebView2HostResourceAccessKind.Allow);

                _core = core;
                core.WebMessageReceived += OnMessage;
                core.PermissionRequested += OnPermissionRequested;
                core.NavigationStarting += OnNavigationStarting;
                core.NewWindowRequested += OnNewWindowRequested;
                core.ProcessFailed += OnProcessFailed;

                core.Navigate(PageOrigin + "terminal.html" + (NoGpu ? "?gpu=0" : string.Empty));
            }
            catch (Exception ex)
            {
                if (_disposed) return;

                // 作り直しの途中の失敗（ブラウザのプロセスが落ちた直後など）は、回数の内ならもう一度試す。諦めるときは、中のプログラムを終わらせて、そう出す
                if (_recreating)
                {
                    var now = DateTime.UtcNow;
                    _recreations.RemoveAll(time => now - time > TimeSpan.FromMinutes(1));
                    _recreations.Add(now);
                    if (_recreations.Count <= 3)
                    {
                        _initialized = false;
                        QueueRecreate();
                        return;
                    }
                    _recreating = false;
                    Stop();
                    ShowProblem("端末の表示（WebView2）が止まり、作り直せませんでした。中の PowerShell も終わらせました。" + Environment.NewLine +
                                "KodamaPhone を起動し直してください。" + Environment.NewLine + ex.Message);
                    return;
                }

                // WebView2 の実行環境が無い等。Windows 11 には入っている。
                ShowProblem("端末を出せませんでした（WebView2 を使えません）。" + Environment.NewLine + ex.Message);
            }
        }

        /// <summary>右クリックの貼り付けでページがクリップボードを読むのを許す（自分の端末のページだけを開くので、尋ねずに許す）。</summary>
        private void OnPermissionRequested(object sender, CoreWebView2PermissionRequestedEventArgs e)
        {
            if (e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead) e.State = CoreWebView2PermissionState.Allow;
        }

        /// <summary>
        /// 端末のページ（https://tsuzuri.local/）から離れる移動は止める（2026-10-27）。
        /// このページはクリップボードを尋ねずに読めるので、ほかのページがこの欄で開くと困る。
        /// </summary>
        private void OnNavigationStarting(object sender, CoreWebView2NavigationStartingEventArgs e)
        {
            if (e.Uri != null && e.Uri.StartsWith(PageOrigin, StringComparison.OrdinalIgnoreCase)) return;
            e.Cancel = true;
        }

        /// <summary>新しい窓は開かない（2026-10-27）。http・https のリンクなら、いつものブラウザで開く。</summary>
        private void OnNewWindowRequested(object sender, CoreWebView2NewWindowRequestedEventArgs e)
        {
            e.Handled = true;
            OpenInBrowser(e.Uri);
        }

        /// <summary>
        /// WebView2 の裏のプロセスが落ちた（2026-10-27）。ページを描くプロセスだけなら、読み直せば戻る（中の PowerShell・claude は動いたまま）。
        /// ブラウザのプロセスごと落ちたら、WebView2 を作り直す（2026-12-08 のレビュー。中の PowerShell・claude は動かしたまま。前はここで中のプログラムも終わらせていて、
        /// ブラウザのプロセスは全部の端末で1つなので、1回落ちると全部の会話の claude と共通ターミナルの ssh が一度に終わった）。続けて何度も落ちるときだけ、止まったと出す。
        /// ほか（GPU など）は WebView2 が自分で立て直すので何もしない。
        /// </summary>
        private void OnProcessFailed(object sender, CoreWebView2ProcessFailedEventArgs e)
        {
            if (_disposed || _webReleased) return;
            if (!ReferenceEquals(sender, _core)) return;   // 作り直す前の古い WebView2 の知らせ

            if (e.ProcessFailedKind == CoreWebView2ProcessFailedKind.RenderProcessExited)
            {
                _ready = false;
                _reloading = true;
                try
                {
                    _core.Reload();
                    return;
                }
                catch (Exception)
                {
                    // 読み直せなければ、下と同じく止まったと出す。
                }
            }
            else if (e.ProcessFailedKind != CoreWebView2ProcessFailedKind.BrowserProcessExited)
            {
                return;
            }
            else
            {
                // ブラウザのプロセスごと落ちた: 知らせの最中に WebView2 を片付けないよう、あとで作り直す。1 分のうちに 3 回を超えたら諦める
                var now = DateTime.UtcNow;
                _recreations.RemoveAll(time => now - time > TimeSpan.FromMinutes(1));
                _recreations.Add(now);
                if (_recreations.Count <= 3)
                {
                    _ready = false;
                    QueueRecreate();
                    return;
                }
            }

            Stop();
            ShowProblem("端末の表示（WebView2）が止まりました。中の PowerShell も終わらせました。" + Environment.NewLine +
                        "KodamaPhone を起動し直してください。");

            // 知らせの最中に WebView2 を片付けないよう、あとで片付ける。
            Dispatcher.BeginInvoke(new Action(ReleaseWeb), DispatcherPriority.Background);
        }

        /// <summary>WebView2 の知らせを外して片付ける。1回だけ。</summary>
        private void ReleaseWeb()
        {
            if (_webReleased) return;
            _webReleased = true;

            var core = _core;
            _core = null;
            if (core != null)
            {
                try
                {
                    core.WebMessageReceived -= OnMessage;
                    core.PermissionRequested -= OnPermissionRequested;
                    core.NavigationStarting -= OnNavigationStarting;
                    core.NewWindowRequested -= OnNewWindowRequested;
                    core.ProcessFailed -= OnProcessFailed;
                }
                catch (Exception)
                {
                    // 裏のプロセスが落ちたあと等。
                }
            }

            try
            {
                _web.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private readonly List<DateTime> _recreations = new List<DateTime>();
        private bool _recreateQueued;

        /// <summary>WebView2 を作り直しているか（Initialize が失敗したら、もう一度試す）。</summary>
        private bool _recreating;

        /// <summary>作り直す前、端末にキーボードがあった（作り直したら渡し直す）。</summary>
        private bool _refocusAfterRecreate;

        /// <summary>少し置いてから作り直す（落ちた直後は、ブラウザのプロセスを作り直せないことがある。重ねて頼まない）。</summary>
        private void QueueRecreate()
        {
            if (_recreateQueued || _disposed) return;
            _recreateQueued = true;
            var timer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(700) };
            timer.Tick += delegate
            {
                timer.Stop();
                _recreateQueued = false;
                RecreateWeb();
            };
            timer.Start();
        }

        /// <summary>WebView2 を作り直す（ブラウザのプロセスが落ちたあと）。中のプログラムは動かしたまま。画面は、用意ができたら描き直させる（ready の _reloading の道）。</summary>
        private void RecreateWeb()
        {
            if (_disposed || _webReleased) return;

            var core = _core;
            _core = null;
            if (core != null)
            {
                try
                {
                    core.WebMessageReceived -= OnMessage;
                    core.PermissionRequested -= OnPermissionRequested;
                    core.NavigationStarting -= OnNavigationStarting;
                    core.NewWindowRequested -= OnNewWindowRequested;
                    core.ProcessFailed -= OnProcessFailed;
                }
                catch (Exception)
                {
                }
            }
            var old = _web;
            try
            {
                _refocusAfterRecreate |= old.IsKeyboardFocusWithin;
            }
            catch (Exception)
            {
            }
            _recreating = true;
            _web = NewWeb();
            Child = _web;
            try
            {
                old.Dispose();
            }
            catch (Exception)
            {
            }
            _ready = false;
            _reloading = true;      // 用意ができても、中のプログラムを起動し直さない（動いていれば描き直させ、終わっていれば Enter を待つ）
            _initialized = false;
            Initialize();
        }

        private void ShowProblem(string text)
        {
            Child = new TextBlock
            {
                Text = text,
                TextWrapping = TextWrapping.Wrap,
                Foreground = ResourceBrush("TextMuted"),
                Margin = new Thickness(12),
            };
        }

        /// <summary>ページからの知らせ。打った文字・大きさ・用意ができた・リンクを押した。</summary>
        private void OnMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_disposed) return;
            if (!ReferenceEquals(sender, _core)) return;   // 作り直す前の古い WebView2 の知らせ

            Dictionary<string, object> message;
            try
            {
                message = _json.DeserializeObject(e.WebMessageAsJson) as Dictionary<string, object>;
            }
            catch (Exception)
            {
                return;
            }

            if (message == null) return;

            object type;
            message.TryGetValue("type", out type);

            switch (type as string)
            {
                case "ready":
                    ReadSize(message);
                    _ready = true;
                    // ページを読み込み直した: ページの中の描いていない出力は無くなったので、流れの制御を数え直す（数え直さないと、知らせが来ず、渡すのをやめたままになる）
                    if (_flow.Reset()) Dispatcher.BeginInvoke(new Action(FlushOutput), DispatcherPriority.Background);
                    if (_core != null)
                        _core.PostWebMessageAsJson("{\"type\":\"options\",\"shiftEnterNewline\":" + (ShiftEnterNewline ? "true" : "false")
                            + ",\"windowsPty\":{\"backend\":\"conpty\",\"buildNumber\":" + PseudoConsole.BuildNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}}");

                    if (_reloading)
                    {
                        // 表示のプロセスが落ちて読み直したあと（2026-10-27）。中のプログラムは動いたままなので、起動し直さない。
                        // 大きさを伝え直して、描き直させる（ConPTY は大きさが変わると画面を描き直す）。
                        _reloading = false;
                        _recreating = false;
                        if (_refocusAfterRecreate)
                        {
                            _refocusAfterRecreate = false;
                            FocusTerminal();
                        }
                        if (IsRunning)
                        {
                            // 同じ大きさを伝えても ConPTY は描き直さないので、1行減らしてから戻す（2026-12-08 のレビュー）
                            if (_rows > 5) _console.Resize(_columns, _rows - 1);
                            _console.Resize(_columns, _rows);
                            Post("\x1b[90m[表示が落ちたので読み直しました。中の PowerShell は動いたままです]\x1b[0m\r\n");
                        }
                        else
                        {
                            Post("\x1b[90m[表示が落ちたので読み直しました。Enter で新しく起動します]\x1b[0m\r\n");
                        }

                        break;
                    }

                    if (!IsRunning) StartSession();
                    break;

                case "title":
                    object title;
                    message.TryGetValue("title", out title);
                    var changed = TitleChanged;
                    if (changed != null && title is string) changed((string)title);
                    break;

                case "refocus":
                    // 端末を押したのにキーボードが来ていない（2026-11-08。terminal.html）。エディタに渡し直してもらう。
                    var refocus = FocusRequested;
                    if (refocus != null) refocus();
                    break;

                case "link":
                    // 端末の中のリンク（OSC 8）を押した（2026-10-27）。いつものブラウザで開く（http・https だけ）。
                    object url;
                    message.TryGetValue("url", out url);
                    OpenInBrowser(url as string);
                    break;

                case "resize":
                    // 小さすぎる大きさ（隠れている・畳まれている間に測った値）は ReadSize が捨てる。捨てたら、ConPTY にも伝えない
                    // （伝えると、中の Claude Code がその狭い幅で画面を描き直し、描き直しの残骸がさかのぼった所にたまる）
                    if (ReadSize(message) && _console != null) _console.Resize(_columns, _rows);
                    break;

                case "ack":
                    // ページが、渡した出力を描き終えた字の数（2026-12-15。流れの制御。TerminalFlow）
                    object chars;
                    _lastAck.Restart();
                    if (message.TryGetValue("chars", out chars) && chars is int && _flow.Acked((int)chars)) FlushOutput();
                    break;

                case "input":
                    object data;
                    message.TryGetValue("data", out data);
                    var text = data as string;
                    if (text != null) TypeByUser(text);
                    break;
            }
        }

        /// <summary>打ったキー（制御コードを含む）を中のプログラムに送る。</summary>
        private void SendKeys(string text)
        {
            if (_disposed || string.IsNullOrEmpty(text)) return;

            if (IsRunning) _console.Write(text);
            else if (text.Contains("\r")) StartSession();   // 終わったあとの Enter で、新しく起動する
        }

        /// <summary>これより小さい大きさは、本当の大きさと見ない（隠れている・畳まれている間に測ると、2 桁 1 行などになる。terminal.html も同じ数で捨てる）。</summary>
        private const int MinColumns = 20;
        private const int MinRows = 4;

        /// <summary>ページが知らせた大きさを覚える。小さすぎるもの・読めないものは捨てて false（前の大きさのまま）。</summary>
        private bool ReadSize(Dictionary<string, object> message)
        {
            object cols, rows;
            if (!message.TryGetValue("cols", out cols) || !(cols is int) || !message.TryGetValue("rows", out rows) || !(rows is int)) return false;
            if ((int)cols < MinColumns || (int)rows < MinRows) return false;
            _columns = (int)cols;
            _rows = (int)rows;
            return true;
        }

        private void StartSession()
        {
            if (!_ready || _disposed) return;

            Stop();

            var folder = _folder != null ? _folder() : null;
            if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder))
            {
                Post("\x1b[90m起動するフォルダが見つかりません。Enter でもう一度試します。\x1b[0m\r\n");
                return;
            }

            // 起動するコマンドは、フォルダを確かめてから尋ねる（2026-10-27）。尋ねると最初の1回だけの起動のしかた（claude を起動する・
            // 前の会話の続き）を使い切るので、前のように先に尋ねてからフォルダが無くて起動しないと、Enter で起動し直したときにただの PowerShell になった。
            var commandLine = _commandLine != null ? _commandLine() : null;
            if (commandLine == null)
            {
                Post("\x1b[31m起動するものを用意できませんでした。Enter でやり直します。\x1b[0m\r\n");
                return;
            }

            var console = new PseudoConsole();
            console.Output += text => QueueOutput(console, text);
            console.Exited += () => Dispatcher.BeginInvoke(new Action(delegate { OnExited(console); }));

            // 起動するより先に覚える。最初の出力は Start から戻る前に届くことがあり、そのときに自分のものと分かるように。
            _console = console;

            try
            {
                console.Start(commandLine, folder, _columns, _rows, _environment != null ? _environment() : null);
            }
            catch (Exception ex)
            {
                _console = null;
                console.Dispose();
                Post("\x1b[31m起動できませんでした: " + ex.Message + "\x1b[0m\r\n"
                     + "\x1b[90m" + commandLine + "\x1b[0m\r\n");
            }
        }

        /// <summary>出力をためる（読む側のスレッドから）。渡す頼みがまだ出ていなければ、1つ出す。</summary>
        private void QueueOutput(PseudoConsole console, string text)
        {
            bool urgent, hidden;
            lock (_outputGate)
            {
                if (!ReferenceEquals(console, _outputConsole))
                {
                    _output.Clear();   // 前に動かしていたものの残り
                    _outputConsole = console;
                }

                // ためすぎない（2026-12-08 のレビュー）: 画面のスレッドが渡すのに追いつかない間は、読むスレッド（ここ）を待たせる。
                // 中のプログラムは ConPTY への書き込みで待つことになる（本物の端末と同じ）。前は上限が無く、画面のスレッドが止まっている間に伸び続けた。
                // 待つのは 0.2 秒ずつ（渡した・止めた・閉じたときに起こす。起こし損ねても止まったままにならない）
                while (_output.Length > MaxPendingOutput && !_disposed && ReferenceEquals(console, _outputConsole) && ReferenceEquals(console, _console))
                    System.Threading.Monitor.Wait(_outputGate, 200);
                // 待っている間に、止めた・別のものを起動した・閉じた: この出力は捨てる（新しいほうの画面に混ぜない）
                if (_disposed || !ReferenceEquals(console, _outputConsole)) return;

                _output.Append(text);
                if (_flushQueued) return;
                _flushQueued = true;
                // 静かな所からの最初の分は、普通の優先度で渡す（2026-10-28。打った文字のエコーを待たせない。前は Background で、入力や描画の後回しになった）。
                // 前に渡してから間が無い（出力が続いている）分と、見えていない端末の分は、Background で渡す（2026-12-08 のレビュー。出力が切れ目なく続くと、
                // 普通の優先度の頼みがいつも待っている形になり、描画・入力・タイマーが後回しになって、エディタとウィンドウの切り替えが止まった）。
                // 渡す頼みは1つしか出さないので、待つ間に届いた分はまとめて渡る。
                urgent = _visibleForOutput && _sinceFlush.ElapsedMilliseconds > 30;
                hidden = !_visibleForOutput;
            }

            // 見えていない端末の出力は、まとめて渡す（2026-12-19。利用者の判断: AI の会話をたくさん動かすと、隠れた会話の細かい出力（考え中の印の描き直しなど）が
            // そのつど画面のスレッドと WebView2 を起こして、Tsuzuri 全体が重くなった）
            if (hidden) Dispatcher.BeginInvoke(new Action(FlushHiddenLater), DispatcherPriority.Background);
            else Dispatcher.BeginInvoke(new Action(FlushOutput), urgent ? DispatcherPriority.Normal : DispatcherPriority.Background);
        }

        /// <summary>
        /// 見えていない端末に、ためた出力をまとめて渡す間（ミリ秒。2026-12-19）。前に渡してからこれだけ経っていれば、すぐ渡す（静かな所からの最初の分は待たせない）。
        /// 共通ターミナルは、Claude の行を続けて送るのに「出力が 0.5 秒止まった」を見るので、それより短くする（SharedTerminal が決める）。
        /// </summary>
        public int HiddenFlushMs { get; set; } = 1000;

        /// <summary>見えていない間の、まとめて渡すまでの待ち（画面のスレッドでだけ触る）。</summary>
        private DispatcherTimer _hiddenFlush;

        /// <summary>見えていない端末の出力を、前に渡してから HiddenFlushMs 経ってから渡す（画面のスレッドで）。待つ間は渡す頼みが出ていることにしてあるので、届いた分はまとまる。</summary>
        private void FlushHiddenLater()
        {
            if (_disposed) return;
            var wait = _visibleForOutput ? 0 : TerminalFlow.HiddenWait(_sinceFlush.ElapsedMilliseconds, HiddenFlushMs);
            if (wait == 0)
            {
                if (_hiddenFlush != null) _hiddenFlush.Stop();
                FlushOutput();
                return;
            }
            if (_hiddenFlush == null)
            {
                _hiddenFlush = new DispatcherTimer(DispatcherPriority.Background, Dispatcher);
                _hiddenFlush.Tick += delegate
                {
                    _hiddenFlush.Stop();
                    if (!_disposed) FlushOutput();
                };
            }
            if (_hiddenFlush.IsEnabled) return;
            _hiddenFlush.Interval = TimeSpan.FromMilliseconds(wait);
            _hiddenFlush.Start();
        }

        /// <summary>端末に出力を渡した回数（画面のスレッドで数える。2026-12-19。セッションの切り替えのカードが、変わっていない端末の画面を読み直さないように）。</summary>
        public long OutputVersion { get; private set; }

        /// <summary>
        /// ためておく出力の上限（字。これを超えたら、読むスレッドを待たせる）。2026-12-15 に 2M 字から減らした: 流れの制御で渡すのをやめている間はここにたまるので、
        /// 大きいと、止めた（Ctrl+C）あともたまった分が流れ続ける。
        /// </summary>
        private const int MaxPendingOutput = 256 * 1024;

        /// <summary>端末のページが描き終えた分だけ渡す（2026-12-15。TerminalFlow。画面のスレッドでだけ触る）。</summary>
        private readonly TerminalFlow _flow = new TerminalFlow();

        /// <summary>前に、描き終えた知らせが来てから（渡すのをやめたときも測り直す）。</summary>
        private readonly System.Diagnostics.Stopwatch _lastAck = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>渡すのをやめている間の見回り（知らせが長く来なければ、数え直して渡す。止まったままにしない）。</summary>
        private DispatcherTimer _flowWatch;

        /// <summary>知らせがこれだけ来なければ、ページの側で数が合わなくなったと見て、数え直す。</summary>
        private static readonly TimeSpan FlowGiveUp = TimeSpan.FromSeconds(5);

        private void WatchFlow()
        {
            if (_flowWatch == null)
            {
                _flowWatch = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromSeconds(1) };
                _flowWatch.Tick += delegate
                {
                    if (_disposed || !_flow.Holding)
                    {
                        _flowWatch.Stop();
                        return;
                    }
                    if (_lastAck.Elapsed < FlowGiveUp) return;
                    _flow.Reset();
                    _lastAck.Restart();
                    FlushOutput();
                };
            }
            if (!_flowWatch.IsEnabled)
            {
                _lastAck.Restart();
                _flowWatch.Start();
            }
        }

        /// <summary>端末に1回で渡す大きさ（字。大きな塊を1通で渡さない）。</summary>
        private const int MaxPostChunk = 256 * 1024;

        /// <summary>前に出力を渡してからの時間。</summary>
        private readonly System.Diagnostics.Stopwatch _sinceFlush = System.Diagnostics.Stopwatch.StartNew();

        /// <summary>見えているか（読むスレッドから見るので、画面のスレッドで IsVisibleChanged のたびに写しておく）。</summary>
        private volatile bool _visibleForOutput = true;

        /// <summary>ためた出力を端末に書く（画面のスレッドで）。今動かしているものの出力だけ。</summary>
        private void FlushOutput()
        {
            string text;
            PseudoConsole console;
            bool more;
            lock (_outputGate)
            {
                _flushQueued = false;
                if (_output.Length == 0) return;

                console = _outputConsole;
                // 端末のページが描き終えていない分が上限に届いていたら、渡さない（2026-12-15。TerminalFlow）。描き終えた知らせ（ack）が来たら、そこからまた呼ばれる。
                // その間に届く出力では渡す頼みを出さないよう、頼みは出ていることにしておく。見えていない端末は制御しない
                var room = ReferenceEquals(console, _console) && !_disposed ? _flow.Room(_visibleForOutput) : int.MaxValue;
                if (room == 0)
                {
                    _flushQueued = true;
                    WatchFlow();
                    return;
                }
                var take = Math.Min(room, _output.Length);
                // サロゲートの組の途中では切らない（組の前半で終わるなら、後半まで入れる。1 字だけ上限を超えてよい）
                if (take < _output.Length && char.IsHighSurrogate(_output[take - 1])) take++;
                text = _output.ToString(0, take);
                _output.Remove(0, take);
                more = _output.Length > 0;
                if (more) _flushQueued = true;   // 残りは、下でもう一度頼むか、知らせを待つ
                _sinceFlush.Restart();
                System.Threading.Monitor.PulseAll(_outputGate);   // 上限で待っている読むスレッドを起こす
            }

            if (!ReferenceEquals(console, _console))
            {
                if (more) Dispatcher.BeginInvoke(new Action(FlushOutput), DispatcherPriority.Background);
                return;
            }
            _flow.Posted(text.Length);
            if (more)
            {
                if (_flow.Room(_visibleForOutput) > 0) Dispatcher.BeginInvoke(new Action(FlushOutput), DispatcherPriority.Background);
                else WatchFlow();
            }
            // 大きな塊は切って渡す（サロゲートの組の途中では切らない）
            for (var at = 0; at < text.Length;)
            {
                var length = Math.Min(MaxPostChunk, text.Length - at);
                if (at + length < text.Length && char.IsHighSurrogate(text[at + length - 1])) length--;
                Post(at == 0 && length == text.Length ? text : text.Substring(at, length));
                at += length;
            }
            var written = OutputWritten;
            if (written != null) written();
        }

        private void OnExited(PseudoConsole console)
        {
            if (!ReferenceEquals(console, _console)) return;   // 自分で終わらせたもの

            // 終わった知らせは最後の出力を読み終えてから来る（PseudoConsole）。ためている残りを先に書いてから、終わったと出す（2026-10-27）。
            FlushOutput();

            console.Dispose();
            _console = null;
            var ended = Ended;
            if (ended != null) ended();

            // すぐ終わったときの手がかりに、終了コードと、このアプリが何ビットで動いているかを出す。
            Post("\r\n\x1b[90m[終了しました（終了コード " + (console.ExitCode.HasValue ? console.ExitCode.Value.ToString() : "?")
                 + "、KodamaPhone は " + (Environment.Is64BitProcess ? "64" : "32") + " ビット）。Enter で新しく起動します]\x1b[0m\r\n");
        }

        /// <summary>端末に文字（制御コードを含む）を書く。</summary>
        private void Post(string text)
        {
            if (_core == null) return;
            OutputVersion++;

            try
            {
                _core.PostWebMessageAsString(text);
            }
            catch (Exception)
            {
                // 表示のプロセスが落ちた直後など。
            }
        }

        /// <summary>
        /// いつものブラウザで開く（2026-10-27）。http・https だけ（ほかの種類は、端末に出た文字から勝手にプログラムを動かしうるので開かない）。
        /// </summary>
        private static void OpenInBrowser(string url)
        {
            Uri uri;
            if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out uri)) return;
            if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return;

            try
            {
                Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            }
            catch (Exception)
            {
                // 既定のブラウザが無い等。
            }
        }

        private static Brush ResourceBrush(string key)
        {
            var brush = Application.Current != null ? Application.Current.TryFindResource(key) as Brush : null;
            return brush ?? Brushes.Transparent;
        }
    }
}
