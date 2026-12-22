using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kodama.Core;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Kodama.Mcp;

/// <summary>
/// AI から電話を使うための MCP の道具。どれも、結果を JSON の文字で返す。
/// 今の状態ではできない頼み・おかしな引数は、わけを書いたエラー（McpException）にする。
/// </summary>
[McpServerToolType]
public static class PhoneTools
{
    /// <summary>1 回の道具で待てる長さの上限（秒）。</summary>
    public const double MaxWaitSeconds = 60;

    /// <summary>1 回に返す記録の数の上限。</summary>
    public const int MaxLogItems = 500;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // ---- 電話機 ----

    [McpServerTool(Name = "add_phone")]
    [Description("電話機を 1 台足す。SIP の UDP ポートを 1 つ開いて待ち受ける。同じサーバーの電話機同士は、電話機の番号で直接かけ合える。" +
        "server を指定すると、その SIP サーバー（Asterisk などの PBX や、050 の IP 電話の会社のサーバー）に登録（REGISTER）し、番号への発信は SIP サーバーを通す" +
        "（登録できたかは wait_for_registration で確かめる。SIP サーバーから届くには、Kodama を --bind で SIP サーバーから見えるアドレスにして起動しておく）。")]
    public static Task<string> AddPhone(
        PhoneEngine engine,
        [Description("電話機の番号。英数字と * # . _ + - を 1〜32 字。")] string number,
        [Description("持てる通話の数（保留中も含めて、同時に持てる通話）。1〜8。取次ぎ転送には 2 つ以上が要る。")] int lines = 1,
        [Description("SIP を待ち受ける UDP のポート。0 なら空いているポートを自動で選ぶ。")] int port = 0,
        [Description("登録する SIP サーバーの場所。ホスト名か IP アドレス（ポートを付けるなら「ホスト:ポート」）。省けば、SIP サーバーに登録しない。")] string? server = null,
        [Description("SIP サーバーでのユーザー名。省けば、電話機の番号と同じ。")] string? user = null,
        [Description("SIP サーバーのパスワード。")] string? password = null,
        [Description("SIP サーバーのパスワードを入れてある環境変数の名前（パスワードを会話に書きたくないとき。password の代わりに使う）。")] string? passwordEnv = null,
        [Description("登録の期限（秒）。10〜86400。期限の前に自動で登録し直す。")] int expirySeconds = SipAccount.DefaultExpirySeconds) =>
        Run(() =>
        {
            SipAccount? account = null;
            if (server != null)
            {
                if (password != null && passwordEnv != null)
                {
                    throw new ArgumentException("password と passwordEnv は、どちらか片方だけを指定してください。");
                }
                var secret = password;
                if (passwordEnv != null)
                {
                    secret = passwordEnv.Length is > 0 and <= 128 && !passwordEnv.Contains('=') && !passwordEnv.Contains('\0')
                        ? Environment.GetEnvironmentVariable(passwordEnv)
                        : null;
                    if (secret == null)
                    {
                        throw new ArgumentException("passwordEnv の環境変数がありません（Kodama を起動した環境に設定してください）。");
                    }
                }
                account = new SipAccount(server, user ?? number, secret ?? "", expirySeconds);
            }
            else if (user != null || password != null || passwordEnv != null || expirySeconds != SipAccount.DefaultExpirySeconds)
            {
                throw new ArgumentException("user・password・passwordEnv・expirySeconds は、server（登録する SIP サーバー）と一緒に指定します。");
            }
            var ext = engine.AddPhone(number, port, lines, account);
            return Task.FromResult(PhoneInfo(ext));
        });

    [McpServerTool(Name = "wait_for_registration", ReadOnly = true)]
    [Description("SIP サーバーへの登録の結果が出るまで待つ。登録できたら registered が true。できなかったら false で、わけは registration_error。" +
        "時間までに結果が出なければ、registration が Registering のまま返る。")]
    public static Task<string> WaitForRegistration(
        PhoneEngine engine,
        [Description("電話機の番号（server を指定して足したもの）。")] string phone,
        [Description("待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var ext = FindPhone(engine, phone);
            var registered = false;
            try
            {
                registered = await ext.WaitForRegistrationAsync(Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            }
            catch (TimeoutException)
            {
                // まだ結果が出ていない。
            }
            return new { registered, status = PhoneInfo(ext) };
        });

    // ---- BLF ----

    [McpServerTool(Name = "add_blf")]
    [Description("BLF（Busy Lamp Field）キーを 1 つ足す。SIP サーバーに target（内線番号やパーク保留の置き場の番号）の様子を購読し" +
        "（SUBSCRIBE、Event: dialog）、知らせ（NOTIFY）に合わせてランプの状態を変える。" +
        "状態は Idle（空き）・Ringing（呼び出し中）・InUse（使用中。保留中や、置き場に通話が置かれているときも）・Unknown（購読できていない）。" +
        "SIP サーバーに登録した電話機でだけ使える。Asterisk では、見張られる番号に hint が要る（exten => 202,hint,PJSIP/202）。" +
        "状態は get_status の blf と、wait_for_blf で見る。")]
    public static Task<string> AddBlf(
        PhoneEngine engine,
        [Description("BLF キーを足す電話機の番号（server を指定して足したもの）。")] string phone,
        [Description("見張る番号（内線番号やパーク保留の置き場の番号）。英数字と * # . _ + - を 1〜32 字。")] string target) =>
        Run(() => Task.FromResult(BlfInfo(FindPhone(engine, phone).AddBlf(target))));

    [McpServerTool(Name = "remove_blf")]
    [Description("BLF キーを外す（購読を取り消す）。")]
    public static Task<string> RemoveBlf(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("見張っている番号。")] string target) =>
        Run(async () =>
        {
            var key = FindBlf(engine, phone, target);
            await key.Owner.RemoveBlfAsync(key.Target);
            return new { removed = key.Target, status = PhoneInfo(key.Owner) };
        });

    [McpServerTool(Name = "wait_for_blf", ReadOnly = true)]
    [Description("BLF キーのランプが、挙げた状態のどれかになるまで待つ。なれば reached が true。" +
        "時間切れなら false（そのときの状態と、購読できていなければそのわけ error を返す）。")]
    public static Task<string> WaitForBlf(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("見張っている番号。")] string target,
        [Description("待つ状態。Idle・Ringing・InUse・Unknown。コンマで区切って並べてよい。")] string states,
        [Description("待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var key = FindBlf(engine, phone, target);
            var wanted = ParseNames<BlfState>(states);
            var reached = true;
            try
            {
                await key.WaitForStateAsync(s => wanted.Contains(s), Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            }
            catch (TimeoutException)
            {
                reached = false;
            }
            return new { reached, blf = BlfInfo(key) };
        });

    [McpServerTool(Name = "remove_phone")]
    [Description("電話機を 1 台外す。通話があれば切る。")]
    public static Task<string> RemovePhone(
        PhoneEngine engine,
        [Description("電話機の番号。")] string number) =>
        Run(async () =>
        {
            FindPhone(engine, number);
            await engine.RemovePhoneAsync(number);
            return new { removed = number };
        });

    [McpServerTool(Name = "list_phones", ReadOnly = true)]
    [Description("今ある電話機の一覧と、通話ごとの状態（Idle・Dialing・RingingOut・RingingIn・InCall・Holding・Held）、相手、音声の様子を返す。")]
    public static Task<string> ListPhones(PhoneEngine engine) =>
        Run(() => Task.FromResult<object>(new
        {
            phones = engine.Phones.OrderBy(e => e.Number, StringComparer.Ordinal).Select(PhoneInfo).ToArray(),
        }));

    [McpServerTool(Name = "get_status", ReadOnly = true)]
    [Description("電話機 1 台の、通話ごとの状態・相手・最後に通話が終わったわけ・受けた DTMF・音声の様子（送っているトーン、聞こえているトーンの高さ、届いた RTP の数、欠けた数）と、BLF キーのランプの状態を返す。")]
    public static Task<string> GetStatus(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone) =>
        Run(() => Task.FromResult(PhoneInfo(FindPhone(engine, phone))));

    // ---- 通話 ----

    [McpServerTool(Name = "dial")]
    [Description("発信する。発信先は、このサーバーの電話機の番号か SIP の URI（sip:番号@ホスト:ポート）。" +
        "waitSeconds の間に相手が出れば result は answered、断られた・出なかったなら failed（わけは last_end_reason）、" +
        "まだ呼び出し中なら in_progress（あとは wait_for_state で待つ。やめるなら hangup）。")]
    public static Task<string> Dial(
        PhoneEngine engine,
        [Description("かける側の電話機の番号。")] string phone,
        [Description("発信先。電話機の番号か SIP の URI。")] string destination,
        [Description("使う通話（1 から）。")] int line = 1,
        [Description("相手が出るのを待つ長さ（秒）。0 なら待たずに返す。0〜60。")] double waitSeconds = 0,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            var wait = Seconds(waitSeconds, nameof(waitSeconds));
            var task = l.Dial(destination);
            // 待たないときも、すぐ分かる失敗（発信先がおかしい・今は発信できない）は拾う。
            var limit = wait < TimeSpan.FromMilliseconds(50) ? TimeSpan.FromMilliseconds(50) : wait;
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancel);
            var done = await Task.WhenAny(task, Task.Delay(limit, stop.Token)) == task;
            stop.Cancel();
            if (!done)
            {
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return new { result = "in_progress", status = LineInfo(l) };
            }
            var answered = await task;
            return new { result = answered ? "answered" : "failed", status = LineInfo(l) };
        });

    [McpServerTool(Name = "answer")]
    [Description("鳴っている着信（状態が RingingIn の通話）に出る。")]
    public static Task<string> Answer(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("通話（1 から）。")] int line = 1) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            await l.AnswerAsync();
            return LineInfo(l);
        });

    [McpServerTool(Name = "hangup")]
    [Description("切る。通話中なら切断、発信中なら取り消し、着信中なら断る。待ち受け中なら何もしない。")]
    public static Task<string> Hangup(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("通話（1 から）。")] int line = 1) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            await l.HangupAsync();
            return LineInfo(l);
        });

    [McpServerTool(Name = "hold")]
    [Description("通話を保留にする（状態は Holding、相手は Held になる）。保留の間、相手には保留音（3300 Hz）を送る。")]
    public static Task<string> Hold(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("通話（1 から）。")] int line = 1) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            await l.HoldAsync();
            return LineInfo(l);
        });

    [McpServerTool(Name = "resume")]
    [Description("保留を解いて、通話に戻る。")]
    public static Task<string> Resume(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("通話（1 から）。")] int line = 1) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            await l.ResumeAsync();
            return LineInfo(l);
        });

    [McpServerTool(Name = "transfer")]
    [Description("ブラインド転送。通話の相手を、ほかの発信先へ転送する（REFER）。accepted が true なら相手が転送を受け付けた。" +
        "相手が転送先とつながると、この通話は待ち受けに戻る（last_end_reason が「転送が済んだ…」）。つながらなければ、通話は続く。")]
    public static Task<string> Transfer(
        PhoneEngine engine,
        [Description("転送を頼む側の電話機の番号。")] string phone,
        [Description("転送先。電話機の番号か SIP の URI。")] string destination,
        [Description("通話（1 から）。")] int line = 1,
        [Description("相手が転送を受け付けるのを待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            var accepted = await l.TransferAsync(destination, Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            return new { accepted, status = LineInfo(l) };
        });

    [McpServerTool(Name = "attended_transfer")]
    [Description("取次ぎ転送。同じ電話機の 2 つの通話の相手同士をつなぐ（REFER と Replaces）。" +
        "ふつうは、line の通話を保留にし、otherLine で転送先と話してから呼ぶ。相手同士がつながると、両方の通話が待ち受けに戻る。")]
    public static Task<string> AttendedTransfer(
        PhoneEngine engine,
        [Description("電話機の番号（通話を 2 つ以上持てるもの）。")] string phone,
        [Description("転送を頼む相手のいる通話（1 から）。")] int line,
        [Description("転送先のいる通話（1 から）。")] int otherLine,
        [Description("相手が転送を受け付けるのを待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            var other = FindLine(engine, phone, otherLine);
            var accepted = await l.AttendedTransferAsync(other, Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            return new { accepted, status = PhoneInfo(l.Owner) };
        });

    [McpServerTool(Name = "send_dtmf")]
    [Description("通話の相手へ DTMF（プッシュ信号。RFC 4733 の RTP イベント）を送る。送り終わってから返る。")]
    public static Task<string> SendDtmf(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("送る字。0〜9・*・#・A〜D を 1〜64 字。")] string digits,
        [Description("通話（1 から）。")] int line = 1,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            await l.SendDtmfAsync(digits, cancel);
            return new { sent = digits.ToUpperInvariant(), status = LineInfo(l) };
        });

    // ---- 待つ ----

    [McpServerTool(Name = "wait_for_state", ReadOnly = true)]
    [Description("通話の状態が、挙げたどれかになるまで待つ。なれば reached が true。時間切れなら false（そのときの状態を返す）。")]
    public static Task<string> WaitForState(
        PhoneEngine engine,
        [Description("電話機の番号。")] string phone,
        [Description("待つ状態。Idle・Dialing・RingingOut・RingingIn・InCall・Holding・Held。コンマで区切って並べてよい。")] string states,
        [Description("通話（1 から）。")] int line = 1,
        [Description("待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            var wanted = ParseNames<CallState>(states);
            var reached = true;
            try
            {
                await l.WaitForStateAsync(s => wanted.Contains(s), Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            }
            catch (TimeoutException)
            {
                reached = false;
            }
            return new { reached, status = LineInfo(l) };
        });

    [McpServerTool(Name = "wait_for_tone", ReadOnly = true)]
    [Description("通話で、相手の音が届いていることを確かめる。電話機はそれぞれ違う高さの識別トーンを送っている。" +
        "fromPhone（このサーバーの電話機）の識別トーンか、hz の高さの音が聞こえるまで待つ。" +
        "hz が 0 なら、どのトーンも聞こえなくなるまで待つ。保留音は 3300 Hz。fromPhone と hz は、どちらか片方だけ。")]
    public static Task<string> WaitForTone(
        PhoneEngine engine,
        [Description("聞く側の電話機の番号。")] string phone,
        [Description("この電話機の識別トーンを待つ（このサーバーの電話機の番号）。")] string? fromPhone = null,
        [Description("この高さ（Hz）のトーンを待つ。500〜3100 の 200 刻みか、保留音の 3300。0 は「聞こえない」。")] int? hz = null,
        [Description("通話（1 から）。")] int line = 1,
        [Description("待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            if (fromPhone == null == (hz == null))
            {
                throw new ArgumentException("fromPhone と hz の、どちらか片方だけを指定してください。");
            }
            int? want = fromPhone != null ? FindPhone(engine, fromPhone).ToneHz : hz == 0 ? null : hz;
            var reached = true;
            try
            {
                await l.WaitForToneAsync(want, Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            }
            catch (TimeoutException)
            {
                reached = false;
            }
            return new { reached, waited_for_hz = want, status = LineInfo(l) };
        });

    [McpServerTool(Name = "wait_for_dtmf", ReadOnly = true)]
    [Description("この通話で受けた DTMF の中に、digits の並びが現れるまで待つ。現れれば reached が true。受けた DTMF の全部は received_dtmf。")]
    public static Task<string> WaitForDtmf(
        PhoneEngine engine,
        [Description("受ける側の電話機の番号。")] string phone,
        [Description("待つ並び。0〜9・*・#・A〜D を 1〜64 字。")] string digits,
        [Description("通話（1 から）。")] int line = 1,
        [Description("待つ長さ（秒）。0〜60。")] double timeoutSeconds = 10,
        CancellationToken cancel = default) =>
        Run(async () =>
        {
            var l = FindLine(engine, phone, line);
            var reached = true;
            try
            {
                await l.WaitForDtmfAsync(digits, Seconds(timeoutSeconds, nameof(timeoutSeconds)), cancel);
            }
            catch (TimeoutException)
            {
                reached = false;
            }
            return new { reached, status = LineInfo(l) };
        });

    // ---- 記録 ----

    [McpServerTool(Name = "get_events", ReadOnly = true)]
    [Description("起きたことの記録（発信・着信・応答・切断・保留・転送・DTMF など）を、古い順に返す。条件に合うもののうち、新しいほうから last 件。")]
    public static Task<string> GetEvents(
        PhoneEngine engine,
        [Description("この電話機のものだけ。省けば全部。")] string? phone = null,
        [Description("この字を含むものだけ。")] string? contains = null,
        [Description("返す数（新しいほうから）。1〜500。")] int last = 50) =>
        Run(() =>
        {
            var count = Count(last);
            var items = engine.Events
                .Where(e => phone == null || e.Phone == phone)
                .Where(e => string.IsNullOrEmpty(contains) || e.Text.Contains(contains, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult<object>(new
            {
                total = items.Length,
                events = items.TakeLast(count).Select(e => new
                {
                    time = e.Time.ToString("HH:mm:ss.fff"),
                    phone = e.Phone,
                    text = e.Text,
                }).ToArray(),
            });
        });

    [McpServerTool(Name = "get_sip_trace", ReadOnly = true)]
    [Description("送り受けした SIP のメッセージの記録を、古い順に返す。条件に合うもののうち、新しいほうから last 件。" +
        "ふだんは 1 行目だけ（INVITE …・SIP/2.0 200 OK など）。full を true にすると、メッセージの全部（ヘッダーと SDP）を返す。")]
    public static Task<string> GetSipTrace(
        PhoneEngine engine,
        [Description("この電話機のものだけ。省けば全部。")] string? phone = null,
        [Description("メッセージにこの字を含むものだけ（Call-ID・メソッドの名前など）。")] string? contains = null,
        [Description("返す数（新しいほうから）。1〜500。")] int last = 30,
        [Description("メッセージの全部を返す。")] bool full = false) =>
        Run(() =>
        {
            var count = Count(last);
            var items = engine.SipTrace
                .Where(t => phone == null || t.Phone == phone)
                .Where(t => string.IsNullOrEmpty(contains) || t.Message.Contains(contains, StringComparison.OrdinalIgnoreCase))
                .ToArray();
            return Task.FromResult<object>(new
            {
                total = items.Length,
                messages = items.TakeLast(count).Select(t => new
                {
                    time = t.Time.ToString("HH:mm:ss.fff"),
                    phone = t.Phone,
                    direction = t.Sent ? "sent" : "received",
                    remote = t.Remote,
                    summary = t.Summary,
                    message = full ? t.Message : null,
                }).ToArray(),
            });
        });

    // ---- 部品 ----

    /// <summary>道具の中身を動かし、結果を JSON にする。頼みのほうの誤りは、わけを書いたエラーにする。</summary>
    private static async Task<string> Run<T>(Func<Task<T>> body)
    {
        try
        {
            return JsonSerializer.Serialize<object?>(await body().ConfigureAwait(false), Json);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or ObjectDisposedException)
        {
            throw new McpException(ex.Message, ex);
        }
    }

    private static Phone FindPhone(PhoneEngine engine, string? number)
    {
        if (number != null && engine.Find(number) is { } ext)
        {
            return ext;
        }
        var known = engine.Phones.Select(e => e.Number).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        var shown = number == null ? "(なし)" : number.Length > 40 ? number[..40] + "…" : number;
        throw new ArgumentException(
            $"電話機 {shown} はありません。" + (known.Length == 0
                ? "まだ電話機が 1 台もありません（add_phone で足す）。"
                : "今ある電話機: " + string.Join("・", known.Take(50))));
    }

    private static Line FindLine(PhoneEngine engine, string? number, int line)
    {
        var ext = FindPhone(engine, number);
        if (line < 1 || line > ext.Lines.Count)
        {
            throw new ArgumentException($"電話機 {ext.Number} の通話は 1〜{ext.Lines.Count} です（{line} は無い）。");
        }
        return ext.Lines[line - 1];
    }

    private static TimeSpan Seconds(double seconds, string name)
    {
        if (double.IsNaN(seconds) || seconds < 0 || seconds > MaxWaitSeconds)
        {
            throw new ArgumentException($"{name} は 0〜{MaxWaitSeconds} 秒です。");
        }
        return TimeSpan.FromSeconds(seconds);
    }

    private static int Count(int last)
    {
        if (last < 1 || last > MaxLogItems)
        {
            throw new ArgumentException($"last は 1〜{MaxLogItems} です。");
        }
        return last;
    }

    private static BlfKey FindBlf(PhoneEngine engine, string? phone, string? target)
    {
        var ext = FindPhone(engine, phone);
        if (target != null && ext.FindBlf(target) is { } key)
        {
            return key;
        }
        var known = ext.BlfKeys.Select(k => k.Target).ToArray();
        var shown = target == null ? "(なし)" : target.Length > 40 ? target[..40] + "…" : target;
        throw new ArgumentException(
            $"電話機 {ext.Number} には、{shown} の BLF キーがありません。" + (known.Length == 0
                ? "まだ BLF キーがありません（add_blf で足す）。"
                : "今ある BLF キー: " + string.Join("・", known)));
    }

    /// <summary>「Idle, InUse」のような、コンマで区切った状態の名前を読む。</summary>
    private static HashSet<T> ParseNames<T>(string? states) where T : struct, Enum
    {
        var set = new HashSet<T>();
        foreach (var part in (states ?? "").Split(',').Select(p => p.Trim()).Where(p => p.Length > 0))
        {
            // 数字は受けない（Enum.TryParse は「3」も読んでしまう）。
            if (part.Length > 20 || part[0] is not ((>= 'A' and <= 'Z') or (>= 'a' and <= 'z'))
                || !Enum.TryParse<T>(part, ignoreCase: true, out var state)
                || !Enum.IsDefined(typeof(T), state))
            {
                throw new ArgumentException(
                    "states に使えるのは " + string.Join("・", Enum.GetNames(typeof(T))) + " です（コンマで区切って並べてよい）。");
            }
            set.Add(state);
        }
        if (set.Count == 0)
        {
            throw new ArgumentException("states が空です。" + string.Join("・", Enum.GetNames(typeof(T))) + " のどれかを指定してください。");
        }
        return set;
    }

    private static object PhoneInfo(Phone ext) => new
    {
        number = ext.Number,
        uri = ext.Uri,
        port = ext.Port,
        tone_hz = ext.ToneHz,
        // SIP サーバーのアカウント（パスワードは返さない）と、登録の状態。
        account = ext.Account?.ToString(),
        registration = ext.Registration.ToString(),
        registration_error = ext.RegistrationError,
        lines = ext.Lines.Select(LineInfo).ToArray(),
        blf = ext.BlfKeys.Select(BlfInfo).ToArray(),
    };

    private static object BlfInfo(BlfKey key) => new
    {
        phone = key.Owner.Number,
        target = key.Target,
        state = key.State.ToString(),
        subscribed = key.IsSubscribed,
        error = key.Error,
    };

    private static object LineInfo(Line l)
    {
        var a = l.Audio;
        return new
        {
            phone = l.Number,
            line = l.Index + 1,
            state = l.State.ToString(),
            remote = l.RemoteParty,
            last_end_reason = l.LastEndReason,
            received_dtmf = l.ReceivedDtmf,
            audio = a == null ? null : (object)new
            {
                active = a.Active,
                sending_tone_hz = a.SendingToneHz,
                heard_tone_hz = a.HeardToneHz,
                heard_level_db = Math.Round(a.HeardLevelDb, 1),
                frames_sent = a.FramesSent,
                packets_received = a.PacketsReceived,
                packets_lost = a.PacketsLost,
                out_of_order = a.OutOfOrder,
                jitter_ms = Math.Round(a.JitterMs, 2),
                ms_since_last_packet = a.MsSinceLastPacket is { } ms ? Math.Round(ms) : (double?)null,
                recording_path = a.RecordingPath,
            },
        };
    }
}
