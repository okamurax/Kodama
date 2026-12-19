using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Kodama.Cli;
using Kodama.Core;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>kodama コマンド（1 行のコマンドを道具の呼び出しにする部分と、起動の引数・終了コード）。</summary>
public class CliTests(ITestOutputHelper output) : EngineTestBase(output)
{
    private readonly StringWriter _out = new();

    private CommandRunner Runner => new(Engine, _out);

    /// <summary>1 行を動かし、書かれた行を返す。</summary>
    private async Task<(bool Ok, string[] Lines)> RunAsync(string? line)
    {
        _out.GetStringBuilder().Clear();
        var ok = await Runner.RunLineAsync(line).WaitAsync(Wait);
        return (ok, _out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r')).ToArray());
    }

    private async Task<JsonElement> OkAsync(string line)
    {
        var (ok, lines) = await RunAsync(line);
        Assert.True(ok, $"「{line}」が失敗した: {string.Join(" / ", lines)}");
        return JsonDocument.Parse(Assert.Single(lines)).RootElement;
    }

    private async Task<string> FailAsync(string? line)
    {
        var (ok, lines) = await RunAsync(line);
        Assert.False(ok, $"「{line}」が失敗しなかった: {string.Join(" / ", lines)}");
        return JsonDocument.Parse(Assert.Single(lines)).RootElement.GetProperty("error").GetString()!;
    }

    private static async Task<(int Code, string Out, string Err)> AppAsync(string stdin, params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliApp.RunAsync(args, new StringReader(stdin), o, e, interactive: false).WaitAsync(TimeSpan.FromSeconds(30));
        return (code, o.ToString(), e.ToString());
    }

    // ---- 1 行のコマンド ----

    [Fact]
    public async Task コマンドで_通話して_切る()
    {
        Assert.Equal("101", (await OkAsync("add_extension 101")).GetProperty("number").GetString());
        Assert.Equal(2, (await OkAsync("add_extension number=102 lines=2")).GetProperty("lines").GetArrayLength());
        Assert.Equal("in_progress", (await OkAsync("dial 101 102")).GetProperty("result").GetString());
        Assert.True((await OkAsync("wait_for_state 102 RingingIn")).GetProperty("reached").GetBoolean());
        Assert.Equal("InCall", (await OkAsync("answer 102")).GetProperty("state").GetString());
        Assert.True((await OkAsync("wait_for_tone 101 fromExtension=102")).GetProperty("reached").GetBoolean());
        Assert.True((await OkAsync("wait_for_tone 102 hz=500 timeoutSeconds=5")).GetProperty("reached").GetBoolean());
        Assert.Equal("1#", (await OkAsync("send_dtmf 101 1#")).GetProperty("sent").GetString());
        Assert.True((await OkAsync("wait_for_dtmf extension=102 digits=1#")).GetProperty("reached").GetBoolean());
        Assert.Equal("Idle", (await OkAsync("hangup 101")).GetProperty("state").GetString());
        Assert.True((await OkAsync("wait_for_state 102 \"Idle, InCall\" 1 5")).GetProperty("reached").GetBoolean());
        Assert.True((await OkAsync("get_events contains=発信 last=5")).GetProperty("total").GetInt32() >= 1);
    }

    [Theory]
    [InlineData("list_extensions")]
    [InlineData("LIST_EXTENSIONS")]
    [InlineData("listextensions")]
    [InlineData("   list_extensions   ")]
    [InlineData("\tlist_extensions\t")]
    public async Task コマンドの名前は_大文字小文字と下線を問わない(string line)
    {
        Assert.Equal(0, (await OkAsync(line)).GetProperty("extensions").GetArrayLength());
    }

    [Theory]
    [InlineData("add_extension 101 2 0")]
    [InlineData("add_extension 101 lines=2")]
    [InlineData("add_extension lines=2 101")]
    [InlineData("add_extension LINES=2 number=101 port=0")]
    [InlineData("add_extension \"101\" \"2\"")]
    public async Task 引数は_順に並べても_名前で書いてもよい(string line)
    {
        var ext = await OkAsync(line);
        Assert.Equal("101", ext.GetProperty("number").GetString());
        Assert.Equal(2, ext.GetProperty("lines").GetArrayLength());
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("# 注釈")]
    [InlineData("   # add_extension 101")]
    public async Task 空の行と注釈は_何もしない(string? line)
    {
        var (ok, lines) = await RunAsync(line);
        Assert.True(ok);
        Assert.Empty(lines);
        Assert.Empty(Engine.Extensions);
    }

    [Fact]
    public async Task 書き方の誤りは_わけと書き方を返す()
    {
        await OkAsync("add_extension 101");

        Assert.Contains("help", await FailAsync("nope 101"));
        Assert.Contains("引数 destination がありません", await FailAsync("dial 101"));
        Assert.Contains("dial extension destination [line=1] [waitSeconds=0]", await FailAsync("dial"));
        Assert.Contains("引数が多すぎます", await FailAsync("hangup 101 1 2"));
        Assert.Contains("引数 extension が 2 回", await FailAsync("hangup extension=101 extension=101"));
        Assert.Contains("整数", await FailAsync("hangup 101 line=one"));
        Assert.Contains("整数", await FailAsync("hangup 101 1.5"));
        Assert.Contains("整数", await FailAsync("hangup 101 99999999999"));
        Assert.Contains("数", await FailAsync("wait_for_state 101 Idle timeoutSeconds=soon"));
        Assert.Contains("true か false", await FailAsync("get_sip_trace full=maybe"));
        Assert.Contains("閉じていません", await FailAsync("add_extension \"102"));
        Assert.Contains("長すぎます", await FailAsync("add_extension " + new string('1', CommandRunner.MaxLineLength)));
        Assert.Contains("sleep", await FailAsync("sleep"));
        Assert.Contains("sleep", await FailAsync("sleep -1"));
        Assert.Contains("sleep", await FailAsync("sleep 61"));
        Assert.Contains("sleep", await FailAsync("sleep NaN"));
        Assert.Contains("sleep", await FailAsync("sleep 1 2"));
        Assert.Contains("ありません", await FailAsync("help nope"));
        // 道具が断ったわけも、そのまま届く。
        Assert.Contains("内線 999 はありません", await FailAsync("hangup 999"));
        Assert.Contains("回線は 1〜1", await FailAsync("hangup 101 2"));
        Assert.Contains("0〜60", await FailAsync("wait_for_state 101 Idle 1 NaN"));
        // 誤りのあとも、何も足されていない。
        Assert.Single(Engine.Extensions);
    }

    [Fact]
    public async Task 名前でない_イコール付きの字は_値として順に当てる()
    {
        await OkAsync("add_extension 101");
        // 「a=b」は引数の名前ではないので、destination の値になる（発信先として読めずに断られる）。
        var error = await FailAsync("dial 101 a=b");
        Assert.DoesNotContain("引数", error);
    }

    [Fact]
    public async Task help_は_どのコマンドも書き方を出す()
    {
        var (ok, lines) = await RunAsync("help");
        Assert.True(ok);
        foreach (var name in CommandRunner.Commands)
        {
            Assert.Contains(lines, l => l.TrimStart().StartsWith(name));
        }
        Assert.Equal(20, CommandRunner.Commands.Count);

        foreach (var name in CommandRunner.Commands.Where(c => c is not ("help" or "sleep")))
        {
            var (helpOk, help) = await RunAsync("help " + name);
            Assert.True(helpOk);
            Assert.StartsWith(name, help[0]);
            Assert.True(help.Length >= 2 && help[1].Trim().Length > 10, name + " の説明が無い");
        }
    }

    [Fact]
    public async Task sleep_は_その長さだけ待つ()
    {
        var watch = Stopwatch.StartNew();
        var (ok, lines) = await RunAsync("sleep 0.3");
        Assert.True(ok);
        Assert.Empty(lines);
        Assert.InRange(watch.ElapsedMilliseconds, 250, 3000);
        Assert.True((await RunAsync("sleep 0")).Ok);
    }

    [Theory]
    [InlineData("a b c", new[] { "a", "b", "c" })]
    [InlineData("  a\t\tb  ", new[] { "a", "b" })]
    [InlineData("a \"b c\" d", new[] { "a", "b c", "d" })]
    [InlineData("a \"\" d", new[] { "a", "", "d" })]
    [InlineData("a x=\"b c\"", new[] { "a", "x=b c" })]
    [InlineData("a \"b \\\" c\"", new[] { "a", "b \" c" })]
    [InlineData("a \"b \\\\\"", new[] { "a", "b \\" })]
    [InlineData("a b\\c", new[] { "a", "b\\c" })]
    [InlineData("", new string[0])]
    public void 行を_空白で区切る(string line, string[] expected)
    {
        Assert.Equal(expected, CommandRunner.Split(line));
    }

    [Theory]
    [InlineData("a; b", new[] { "a", " b" })]
    [InlineData("a", new[] { "a" })]
    [InlineData("", new[] { "" })]
    [InlineData("a;;b;", new[] { "a", "", "b", "" })]
    [InlineData("a \"x;y\"; b", new[] { "a \"x;y\"", " b" })]
    [InlineData("a \"x\\\";y\"; b", new[] { "a \"x\\\";y\"", " b" })]
    public void コマンドの並びを_セミコロンで区切る(string commands, string[] expected)
    {
        Assert.Equal(expected, CliApp.SplitCommands(commands));
    }

    // ---- 起動の引数・終了コード ----

    [Fact]
    public async Task c_で並べたコマンドを順に動かし_全部うまくいけば_0()
    {
        var (code, stdout, stderr) = await AppAsync("",
            "-c", "add_extension 101; add_extension 102; dial 101 102; wait_for_state 102 RingingIn; answer 102; wait_for_tone 101 fromExtension=102; hangup 101");
        Assert.Equal(0, code);
        Assert.Equal("", stderr);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(7, lines.Length);
        Assert.All(lines, l => Assert.False(JsonDocument.Parse(l).RootElement.TryGetProperty("error", out _)));
        Assert.True(JsonDocument.Parse(lines[5]).RootElement.GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task 失敗したら_そこで止まって_1_を返す()
    {
        var (code, stdout, _) = await AppAsync("", "-c", "add_extension 101; hold 101; add_extension 102");
        Assert.Equal(1, code);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.True(JsonDocument.Parse(lines[1]).RootElement.TryGetProperty("error", out _));
    }

    [Fact]
    public async Task keep_going_なら_失敗のあとも続けて_1_を返す()
    {
        var (code, stdout, _) = await AppAsync("", "--keep-going", "-c", "add_extension 101; hold 101; add_extension 102; list_extensions");
        Assert.Equal(1, code);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4, lines.Length);
        Assert.Equal(2, JsonDocument.Parse(lines[3]).RootElement.GetProperty("extensions").GetArrayLength());
    }

    [Fact]
    public async Task 標準入力から読み_quit_で終わる()
    {
        var (code, stdout, _) = await AppAsync("# 注釈\n\nadd_extension 101\r\nlist_extensions\nQUIT\nadd_extension 102\n");
        Assert.Equal(0, code);
        var lines = stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(2, lines.Length);
        Assert.Equal(1, JsonDocument.Parse(lines[1]).RootElement.GetProperty("extensions").GetArrayLength());
        // 何も書かれていなければ、何もせず 0。
        Assert.Equal((0, "", ""), await AppAsync(""));
    }

    [Fact]
    public async Task 対話のときは_入力を促し_失敗しても続ける()
    {
        var o = new StringWriter();
        var code = await CliApp.RunAsync([], new StringReader("nope\nadd_extension 101\nexit\n"), o, new StringWriter(), interactive: true)
            .WaitAsync(Wait);
        Assert.Equal(1, code);
        Assert.Equal(3, o.ToString().Split(new[] { "kodama> " }, StringSplitOptions.None).Length - 1);
        Assert.Contains("\"number\":\"101\"", o.ToString());
    }

    [Fact]
    public async Task f_で_ファイルのコマンドを動かす()
    {
        var path = Path.Combine(Path.GetTempPath(), $"kodama-cli-{Guid.NewGuid():N}.txt");
        try
        {
            File.WriteAllText(path, "# 内線を 2 台\nadd_extension 101\nadd_extension 102\nlist_extensions\n", new UTF8Encoding(false));
            var (code, stdout, _) = await AppAsync("", "-f", path);
            Assert.Equal(0, code);
            Assert.Equal(3, stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length);
        }
        finally
        {
            File.Delete(path);
        }
        var (missing, _, err) = await AppAsync("", "-f", path);
        Assert.Equal(2, missing);
        Assert.Contains("ファイルを読めません", err);
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("-c")]
    [InlineData("-f")]
    [InlineData("--bind")]
    [InlineData("--bind", "not-an-address")]
    [InlineData("-c", "help", "-c", "help")]
    [InlineData("-c", "help", "-f", "x.txt")]
    [InlineData("list_extensions")]
    [InlineData("")]
    public async Task 分からない引数は_使い方を出して_2(params string[] args)
    {
        var (code, stdout, stderr) = await AppAsync("add_extension 101\n", args);
        Assert.Equal(2, code);
        Assert.Equal("", stdout);
        Assert.Contains("使い方: kodama", stderr);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task help_の引数は_使い方を出して_0(string arg)
    {
        var (code, stdout, stderr) = await AppAsync("", arg);
        Assert.Equal(0, code);
        Assert.Contains("使い方: kodama", stdout);
        Assert.Equal("", stderr);
    }

    [Fact]
    public async Task bind_で_待ち受けるアドレスを決める()
    {
        var (code, stdout, _) = await AppAsync("", "--bind", "127.0.0.1", "-c", "add_extension 101");
        Assert.Equal(0, code);
        Assert.Contains("sip:101@127.0.0.1:", stdout);
    }

    [Fact]
    public async Task 本物のプロセスで_標準入力からコマンドを読んで動く()
    {
        var info = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "kodama.exe"))
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        };
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            // .NET Framework には StandardInputEncoding がないので、UTF-8 で書く口を自分で作る（閉じると標準入力も閉じる）。
            using (var input = new StreamWriter(process.StandardInput.BaseStream, new UTF8Encoding(false)))
            {
                await input.WriteAsync(
                    "add_extension 101\nadd_extension 102\ndial 101 102\nwait_for_state 102 RingingIn\nanswer 102\n" +
                    "wait_for_tone 102 fromExtension=101\nget_events contains=応答\nhold 999\nlist_extensions\n");
            }
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        var lines = (await stdout).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Output.WriteLine(await stdout);
        Output.WriteLine(await stderr);
        // hold 999 で失敗して止まる（その次の list_extensions は動かない）。
        Assert.Equal(1, process.ExitCode);
        Assert.Equal(8, lines.Length);
        Assert.True(JsonDocument.Parse(lines[5]).RootElement.GetProperty("reached").GetBoolean());
        // 日本語が、化けずに UTF-8 で出る。
        Assert.Contains("内線 999 はありません", JsonDocument.Parse(lines[7]).RootElement.GetProperty("error").GetString());
        Assert.Equal("", await stderr);
    }

    // ---- ファズ ----

    [Theory]
    [MemberData(nameof(FuzzTests.Seeds), 8, MemberType = typeof(FuzzTests))]
    public async Task でたらめな行は_どれも_結果か_error_の_1_行になる(int seed)
    {
        var rng = new Random(seed);
        await OkAsync("add_extension 101 2");
        await OkAsync("add_extension 102");
        string[] words =
        [
            "101", "102", "999", "1", "2", "0", "-1", "0.1", "NaN", "1e308", "Idle", "InCall", "true", "false", "#", "*", "12#",
            "line=1", "line=2", "line=x", "extension=101", "extension=", "=", "==", "a=b", "timeoutSeconds=0.1", "waitSeconds=0",
            "hz=500", "fromExtension=102", "last=3", "full=true", "\"", "\"a b\"", "\\", ";", "　", "発信", "sip:101@127.0.0.1:1",
        ];
        string[] names = [.. CommandRunner.Commands.Where(c => c != "sleep"), "nope", "", "HELP", "dial;", "\"dial\""];

        for (var step = 0; step < 150; step++)
        {
            var parts = new List<string> { names[rng.Next(names.Length)] };
            for (var i = rng.Next(5); i > 0; i--)
            {
                parts.Add(rng.Next(12) == 0
                    ? new string((char)rng.Next(1, 0x3000), rng.Next(1, 6))
                    : words[rng.Next(words.Length)]);
            }
            var line = string.Join(rng.Next(8) == 0 ? "\t" : " ", parts);
            // 待つ長さを書いていない待ちで、テストが長引かないようにする。
            if (line.Contains("wait") && !line.Contains("timeoutSeconds") || line.StartsWith("transfer") || line.StartsWith("attended"))
            {
                line += " timeoutSeconds=0.1";
            }

            var (ok, lines) = await RunAsync(line);
            var isHelp = line.TrimStart().StartsWith("help", StringComparison.OrdinalIgnoreCase);
            if (!ok)
            {
                Assert.True(JsonDocument.Parse(Assert.Single(lines)).RootElement.TryGetProperty("error", out _), line);
            }
            else if (!isHelp && line.Trim().Length > 0 && !line.TrimStart().StartsWith('#'))
            {
                JsonDocument.Parse(Assert.Single(lines));
            }
        }

        // そのあとも、普通に通話できる。
        foreach (var l in Engine.Extensions.SelectMany(e => e.Lines))
        {
            await l.HangupAsync();
        }
        await SettleAsync(Engine.Find("101")!, Engine.Find("102")!);
        await OkAsync("hangup 101 2");
        await OkAsync("dial 101 102");
        Assert.True((await OkAsync("wait_for_state 102 RingingIn")).GetProperty("reached").GetBoolean());
        await OkAsync("answer 102");
        Assert.True((await OkAsync("wait_for_tone 101 fromExtension=102")).GetProperty("reached").GetBoolean());
    }
}
