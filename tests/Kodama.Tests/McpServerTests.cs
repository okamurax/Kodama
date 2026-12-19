using System.Diagnostics;
using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>
/// AI から使えるかのテスト。MCP サーバー（Kodama.Mcp）を別のプロセスで起動し、
/// MCP クライアントとして標準入出力でつないで、道具の一覧を取り、道具を呼ぶ（AI のクライアントがするのと同じ道）。
/// </summary>
public class McpServerTests(ITestOutputHelper output) : IAsyncLifetime
{
    private static readonly TimeSpan Wait = TimeSpan.FromSeconds(30);
    private static readonly string ServerDll = Path.Combine(AppContext.BaseDirectory, "Kodama.Mcp.dll");

    private static readonly string[] ToolNames =
    [
        "add_extension", "answer", "attended_transfer", "dial", "get_events", "get_sip_trace", "get_status",
        "hangup", "hold", "list_extensions", "remove_extension", "resume", "send_dtmf", "transfer",
        "wait_for_dtmf", "wait_for_registration", "wait_for_state", "wait_for_tone",
    ];

    private McpClient _client = null!;

    public async Task InitializeAsync()
    {
        Assert.True(File.Exists(ServerDll), "MCP サーバーがビルドされていない: " + ServerDll);
        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "kodama",
            Command = "dotnet",
            Arguments = [ServerDll],
            StandardErrorLines = line => { try { output.WriteLine("[サーバー] " + line); } catch (InvalidOperationException) { } },
        });
        _client = await McpClient.CreateAsync(transport).WaitAsync(Wait);
    }

    public async Task DisposeAsync() => await _client.DisposeAsync();

    /// <summary>道具を呼ぶ。エラーなら、その文を付けて失敗にする。</summary>
    private async Task<JsonElement> CallAsync(string tool, params (string Name, object? Value)[] args)
    {
        var (error, text) = await RawAsync(tool, args);
        Assert.False(error, $"{tool} がエラーを返した: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    /// <summary>道具を呼び、エラーになることを確かめて、その文を返す。</summary>
    private async Task<string> FailAsync(string tool, params (string Name, object? Value)[] args)
    {
        var (error, text) = await RawAsync(tool, args);
        Assert.True(error, $"{tool} がエラーにならなかった: {text}");
        return text;
    }

    private async Task<(bool Error, string Text)> RawAsync(string tool, (string Name, object? Value)[] args)
    {
        var dict = args.ToDictionary(a => a.Name, a => a.Value);
        try
        {
            var result = await _client.CallToolAsync(tool, dict).AsTask().WaitAsync(Wait);
            var text = string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));
            return (result.IsError == true, text);
        }
        catch (ModelContextProtocol.McpException ex)
        {
            // プロトコルの段で断られた（無い道具・引数の型違いなど）。
            return (true, ex.Message);
        }
    }

    private async Task TalkAsync(string from, string destination, int fromLine = 1, string? to = null)
    {
        to ??= destination;
        var dial = await CallAsync("dial", ("extension", from), ("destination", destination), ("line", fromLine));
        Assert.Equal("in_progress", dial.GetProperty("result").GetString());
        Assert.True((await CallAsync("wait_for_state", ("extension", to), ("states", "RingingIn"))).GetProperty("reached").GetBoolean());
        await CallAsync("answer", ("extension", to));
        Assert.True((await CallAsync("wait_for_state", ("extension", from), ("states", "InCall"), ("line", fromLine)))
            .GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task 道具の一覧に_どの道具も_説明と引数の形を付けて並ぶ()
    {
        var tools = await _client.ListToolsAsync().AsTask().WaitAsync(Wait);

        Assert.Equal(ToolNames, tools.Select(t => t.Name).OrderBy(n => n, StringComparer.Ordinal));
        foreach (var tool in tools)
        {
            Assert.False(string.IsNullOrWhiteSpace(tool.Description), tool.Name + " に説明が無い");
            var schema = tool.JsonSchema;
            Assert.Equal("object", schema.GetProperty("type").GetString());
            // サーバーの中のもの（エンジン・取り消しの合図）は、引数に見せない。
            if (schema.TryGetProperty("properties", out var props))
            {
                foreach (var p in props.EnumerateObject())
                {
                    Assert.DoesNotContain(p.Name, new[] { "engine", "cancel" });
                    Assert.True(p.Value.TryGetProperty("description", out var d) && !string.IsNullOrWhiteSpace(d.GetString()),
                        $"{tool.Name} の引数 {p.Name} に説明が無い");
                }
            }
        }

        var dial = tools.Single(t => t.Name == "dial").JsonSchema;
        Assert.Equal(["extension", "destination", "line", "waitSeconds"], dial.GetProperty("properties").EnumerateObject().Select(p => p.Name));
        Assert.Equal(["extension", "destination"], dial.GetProperty("required").EnumerateArray().Select(r => r.GetString()));
    }

    [Fact]
    public async Task MCP_で_内線を足し_通話し_音と_DTMF_を確かめ_保留して_切る()
    {
        var a = await CallAsync("add_extension", ("number", "101"));
        var b = await CallAsync("add_extension", ("number", "102"));
        Assert.StartsWith("sip:101@127.0.0.1:", a.GetProperty("uri").GetString());

        await TalkAsync("101", "102");

        var heard = await CallAsync("wait_for_tone", ("extension", "101"), ("fromExtension", "102"));
        Assert.True(heard.GetProperty("reached").GetBoolean());
        Assert.Equal(b.GetProperty("tone_hz").GetInt32(), heard.GetProperty("status").GetProperty("audio").GetProperty("heard_tone_hz").GetInt32());
        Assert.True((await CallAsync("wait_for_tone", ("extension", "102"), ("hz", a.GetProperty("tone_hz").GetInt32())))
            .GetProperty("reached").GetBoolean());

        await CallAsync("send_dtmf", ("extension", "101"), ("digits", "42#"));
        var dtmf = await CallAsync("wait_for_dtmf", ("extension", "102"), ("digits", "42#"));
        Assert.True(dtmf.GetProperty("reached").GetBoolean());

        Assert.Equal("Holding", (await CallAsync("hold", ("extension", "102"))).GetProperty("state").GetString());
        Assert.True((await CallAsync("wait_for_state", ("extension", "101"), ("states", "Held"))).GetProperty("reached").GetBoolean());
        Assert.True((await CallAsync("wait_for_tone", ("extension", "101"), ("hz", 3300))).GetProperty("reached").GetBoolean());
        Assert.Equal("InCall", (await CallAsync("resume", ("extension", "102"))).GetProperty("state").GetString());
        Assert.True((await CallAsync("wait_for_state", ("extension", "101"), ("states", "InCall"))).GetProperty("reached").GetBoolean());

        var list = await CallAsync("list_extensions");
        Assert.All(list.GetProperty("extensions").EnumerateArray(),
            e => Assert.Equal("InCall", e.GetProperty("lines")[0].GetProperty("state").GetString()));

        await CallAsync("hangup", ("extension", "101"));
        var idle = await CallAsync("wait_for_state", ("extension", "102"), ("states", "Idle"));
        Assert.Equal("相手が切った", idle.GetProperty("status").GetProperty("last_end_reason").GetString());

        var events = await CallAsync("get_events", ("extension", "101"));
        Assert.Contains(events.GetProperty("events").EnumerateArray(), e => e.GetProperty("text").GetString()!.StartsWith("発信: "));
        var sip = await CallAsync("get_sip_trace", ("contains", "BYE"), ("full", true));
        Assert.Contains(sip.GetProperty("messages").EnumerateArray(), m => m.GetProperty("message").GetString()!.StartsWith("BYE "));
    }

    [Fact]
    public async Task MCP_で_取次ぎ転送する()
    {
        await CallAsync("add_extension", ("number", "201"), ("lines", 2));
        await CallAsync("add_extension", ("number", "202"));
        await CallAsync("add_extension", ("number", "203"));

        await TalkAsync("201", "202");
        await CallAsync("hold", ("extension", "201"), ("line", 1));
        await TalkAsync("201", "203", fromLine: 2);
        var transfer = await CallAsync("attended_transfer", ("extension", "201"), ("line", 1), ("otherLine", 2));
        Assert.True(transfer.GetProperty("accepted").GetBoolean());

        Assert.True((await CallAsync("wait_for_state", ("extension", "201"), ("states", "Idle"), ("line", 1))).GetProperty("reached").GetBoolean());
        Assert.True((await CallAsync("wait_for_state", ("extension", "201"), ("states", "Idle"), ("line", 2))).GetProperty("reached").GetBoolean());
        Assert.True((await CallAsync("wait_for_tone", ("extension", "202"), ("fromExtension", "203"))).GetProperty("reached").GetBoolean());
        Assert.True((await CallAsync("wait_for_tone", ("extension", "203"), ("fromExtension", "202"))).GetProperty("reached").GetBoolean());
    }

    [Fact]
    public async Task MCP_で_PBX_に登録して_PBX_を通して通話する()
    {
        const string secret = "pw-Mcp-Test-4567"; // pii-ok: テスト用の作り物（偽の PBX にだけ通じる）
        await using var pbx = new FakePbx();
        pbx.Users["301"] = secret;
        pbx.Users["302"] = secret;

        var a = await CallAsync("add_extension", ("number", "301"), ("server", pbx.Server), ("password", secret));
        Assert.Equal($"301@{pbx.Server}", a.GetProperty("account").GetString());
        // パスワードは、どの答えにも出ない。
        Assert.DoesNotContain(secret, a.GetRawText());
        await CallAsync("add_extension", ("number", "desk2"), ("server", pbx.Server), ("user", "302"), ("password", secret));
        Assert.True((await CallAsync("wait_for_registration", ("extension", "301"))).GetProperty("registered").GetBoolean());
        var b = await CallAsync("wait_for_registration", ("extension", "desk2"));
        Assert.True(b.GetProperty("registered").GetBoolean());
        Assert.Equal("Registered", b.GetProperty("status").GetProperty("registration").GetString());
        Assert.True(pbx.Bindings.ContainsKey("301") && pbx.Bindings.ContainsKey("302"));

        // PBX でのユーザー名（302）でかける。
        await TalkAsync("301", "302", to: "desk2");
        Assert.Equal(1, pbx.InvitesForwarded);
        Assert.True((await CallAsync("wait_for_tone", ("extension", "301"), ("fromExtension", "desk2"))).GetProperty("reached").GetBoolean());
        Assert.DoesNotContain(secret, (await CallAsync("get_sip_trace", ("full", true), ("last", 200))).GetRawText());
        Assert.DoesNotContain(secret, (await CallAsync("get_events", ("last", 200))).GetRawText());

        // パスワード違いは、エラーではなく registered: false とわけで分かる。
        await CallAsync("add_extension", ("number", "303"), ("server", pbx.Server), ("password", "wrong"));
        var bad = await CallAsync("wait_for_registration", ("extension", "303"));
        Assert.False(bad.GetProperty("registered").GetBoolean());
        Assert.Equal("Failed", bad.GetProperty("status").GetProperty("registration").GetString());
        Assert.False(string.IsNullOrWhiteSpace(bad.GetProperty("status").GetProperty("registration_error").GetString()));

        // 外すと、登録が消える。
        await CallAsync("remove_extension", ("number", "301"));
        Assert.False(pbx.Bindings.ContainsKey("301"));
    }

    [Fact]
    public async Task 誤った頼みは_わけの分かるエラーで返り_サーバーは動き続ける()
    {
        // わけが、AI に読める文で届く。
        Assert.Contains("add_extension", await FailAsync("get_status", ("extension", "101")));
        await CallAsync("add_extension", ("number", "101"));
        Assert.Contains("内線 999 はありません", await FailAsync("dial", ("extension", "999"), ("destination", "101")));
        Assert.Contains("回線は 1〜1", await FailAsync("hangup", ("extension", "101"), ("line", 2)));
        Assert.Contains("0〜60", await FailAsync("wait_for_state", ("extension", "101"), ("states", "Idle"), ("timeoutSeconds", 61)));
        Assert.Contains("RingingIn", await FailAsync("wait_for_state", ("extension", "101"), ("states", "Busy")));
        Assert.False(string.IsNullOrWhiteSpace(await FailAsync("hold", ("extension", "101"))));
        Assert.False(string.IsNullOrWhiteSpace(await FailAsync("add_extension", ("number", "101"))));

        // 引数が足りない・型が違う・道具が無い。
        await FailAsync("dial", ("extension", "101"));
        await FailAsync("hangup");
        await FailAsync("hangup", ("extension", "101"), ("line", "二"));
        await FailAsync("add_extension", ("number", "102"), ("lines", 1.5));
        await FailAsync("no_such_tool", ("extension", "101"));
        await FailAsync("add_extension", ("number", new string('1', 100_000)));

        // 時間切れはエラーではない。
        var wait = await CallAsync("wait_for_state", ("extension", "101"), ("states", "InCall"), ("timeoutSeconds", 0.1));
        Assert.False(wait.GetProperty("reached").GetBoolean());

        // そのあとも、普通に使える。
        var list = await CallAsync("list_extensions");
        Assert.Equal(["101"], list.GetProperty("extensions").EnumerateArray().Select(e => e.GetProperty("number").GetString()));
        await CallAsync("add_extension", ("number", "102"));
        await TalkAsync("101", "102");
    }

    [Fact]
    public async Task 同時に呼んでも_どれも答えが返る()
    {
        await CallAsync("add_extension", ("number", "101"));
        await CallAsync("add_extension", ("number", "102"));

        // 待つ道具を先に出しておき、その間にほかの道具を呼ぶ（待っている間、サーバーは止まらない）。
        var ringing = CallAsync("wait_for_state", ("extension", "102"), ("states", "RingingIn"), ("timeoutSeconds", 20));
        var talking = CallAsync("wait_for_state", ("extension", "101"), ("states", "InCall"), ("timeoutSeconds", 20));
        var many = Enumerable.Range(0, 20).Select(_ => CallAsync("list_extensions")).ToArray();
        await CallAsync("dial", ("extension", "101"), ("destination", "102"));
        Assert.True((await ringing).GetProperty("reached").GetBoolean());
        await CallAsync("answer", ("extension", "102"));
        Assert.True((await talking).GetProperty("reached").GetBoolean());
        Assert.All(await Task.WhenAll(many), r => Assert.Equal(2, r.GetProperty("extensions").GetArrayLength()));
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--bind")]
    [InlineData("--bind", "not-an-address")]
    public async Task 分からない引数では_起動せずに使い方を出す(params string[] args)
    {
        var info = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
        };
        info.ArgumentList.Add(ServerDll);
        foreach (var arg in args)
        {
            info.ArgumentList.Add(arg);
        }
        using var process = Process.Start(info)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        try
        {
            await process.WaitForExitAsync().WaitAsync(Wait);
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill();
            }
        }
        Assert.Equal(2, process.ExitCode);
        Assert.Contains("--bind", await stderr);
        // 標準出力は MCP のもの。使い方などを混ぜない。
        Assert.Equal("", await stdout);
    }
}
