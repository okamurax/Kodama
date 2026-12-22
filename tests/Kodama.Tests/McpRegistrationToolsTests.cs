using System.Text.Json;
using Kodama.Cli;
using Kodama.Core;
using Kodama.Mcp;
using ModelContextProtocol;
using Xunit.Abstractions;

namespace Kodama.Tests;

/// <summary>MCP の道具と kodama コマンドからの、PBX への登録。</summary>
public class McpRegistrationToolsTests(ITestOutputHelper output) : EngineTestBase(output), IAsyncLifetime
{
    private const string Secret = "pw-Tools-Test-8901"; // pii-ok: テスト用の作り物（偽の PBX にだけ通じる）
    private readonly FakePbx _pbx = new();

    async Task IAsyncLifetime.DisposeAsync()
    {
        await DisposeAsync();
        await _pbx.DisposeAsync();
    }

    private static async Task<JsonElement> J(Task<string> call) => JsonDocument.Parse(await call.WaitAsync(Wait)).RootElement;

    [Fact]
    public async Task 道具で登録して_状態を読む()
    {
        _pbx.Users["101"] = Secret;
        var added = await J(PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, password: Secret));
        Assert.Equal($"101@{_pbx.Server}", added.GetProperty("account").GetString());
        Assert.Contains(added.GetProperty("registration").GetString(), new[] { "Registering", "Registered" });
        Assert.DoesNotContain(Secret, added.GetRawText());

        var waited = await J(PhoneTools.WaitForRegistration(Engine, "101"));
        Assert.True(waited.GetProperty("registered").GetBoolean());
        var status = await J(PhoneTools.GetStatus(Engine, "101"));
        Assert.Equal("Registered", status.GetProperty("registration").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("registration_error").ValueKind);
        Assert.DoesNotContain(Secret, (await J(PhoneTools.ListPhones(Engine))).GetRawText());

        // PBX に登録しない電話機は、account が null で、registration は None。
        var plain = await J(PhoneTools.AddPhone(Engine, "102"));
        Assert.Equal(JsonValueKind.Null, plain.GetProperty("account").ValueKind);
        Assert.Equal("None", plain.GetProperty("registration").GetString());
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForRegistration(Engine, "102"));
    }

    [Fact]
    public async Task パスワードは_環境変数からも渡せる()
    {
        var name = "KODAMA_TEST_PW_" + Guid.NewGuid().ToString("N");
        Environment.SetEnvironmentVariable(name, Secret);
        try
        {
            _pbx.Users["6001"] = Secret;
            await J(PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, user: "6001", passwordEnv: name));
            Assert.True((await J(PhoneTools.WaitForRegistration(Engine, "101"))).GetProperty("registered").GetBoolean());
            Assert.True(_pbx.Bindings.ContainsKey("6001"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(name, null);
        }
    }

    [Fact]
    public async Task 登録の頼みの誤りは断り_何も足さない()
    {
        foreach (var call in new Func<Task<string>>[]
        {
            // PBX を指定せずに、PBX のことだけ書いた。
            () => PhoneTools.AddPhone(Engine, "101", user: "6001"),
            () => PhoneTools.AddPhone(Engine, "101", password: Secret),
            () => PhoneTools.AddPhone(Engine, "101", passwordEnv: "PATH"),
            () => PhoneTools.AddPhone(Engine, "101", expirySeconds: 60),
            // パスワードの渡し方が 2 つ・環境変数が無い・名前がおかしい。
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, password: Secret, passwordEnv: "PATH"),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, passwordEnv: "KODAMA_NO_SUCH_VARIABLE_1234"),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, passwordEnv: ""),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, passwordEnv: "A=B"),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, passwordEnv: new string('A', 5000)),
            // アカウントの中身がおかしい。
            () => PhoneTools.AddPhone(Engine, "101", server: "", password: Secret),
            () => PhoneTools.AddPhone(Engine, "101", server: "pbx host", password: Secret),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, user: "60 01", password: Secret),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, password: new string('p', 257)),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, password: Secret, expirySeconds: 9),
            () => PhoneTools.AddPhone(Engine, "101", server: _pbx.Server, password: Secret, expirySeconds: 86401),
        })
        {
            var ex = await Assert.ThrowsAsync<McpException>(call);
            Assert.DoesNotContain(Secret, ex.Message);
            Assert.Empty(Engine.Phones);
        }
        Assert.Equal(0, _pbx.Registers);
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForRegistration(Engine, "999"));
    }

    [Fact]
    public async Task 登録の結果が出る前に時間が切れたら_Registering_のまま返る()
    {
        using var udp = new System.Net.Sockets.UdpClient(new System.Net.IPEndPoint(System.Net.IPAddress.Loopback, 0));
        var port = ((System.Net.IPEndPoint)udp.Client.LocalEndPoint!).Port;
        await J(PhoneTools.AddPhone(Engine, "101", server: $"127.0.0.1:{port}", password: Secret));

        var waited = await J(PhoneTools.WaitForRegistration(Engine, "101", timeoutSeconds: 0.2));
        Assert.False(waited.GetProperty("registered").GetBoolean());
        Assert.Equal("Registering", waited.GetProperty("status").GetProperty("registration").GetString());
        foreach (var seconds in new[] { -1, 61, double.NaN })
        {
            await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForRegistration(Engine, "101", seconds));
        }
    }

    [Fact]
    public async Task kodama_コマンドで_登録して_PBX_を通してかける()
    {
        _pbx.Users["101"] = Secret;
        _pbx.Users["102"] = Secret;
        var text = new StringWriter();
        var runner = new CommandRunner(Engine, text);
        foreach (var line in new[]
        {
            $"add_phone 101 server={_pbx.Server} password={Secret}",
            $"add_phone 102 server={_pbx.Server} password=\"{Secret}\" expirySeconds=60",
            "wait_for_registration 101",
            "wait_for_registration 102 5",
            "dial 101 102",
            "wait_for_state 102 RingingIn",
            "answer 102",
            "wait_for_tone 101 fromPhone=102",
        })
        {
            Assert.True(await runner.RunLineAsync(line).WaitAsync(Wait), line + " → " + text);
        }
        Assert.Equal(1, _pbx.InvitesForwarded);
        var lines = text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(JsonDocument.Parse(lines[2]).RootElement.GetProperty("registered").GetBoolean());
        Assert.True(JsonDocument.Parse(lines[7]).RootElement.GetProperty("reached").GetBoolean());
        Assert.DoesNotContain(Secret, text.ToString());
    }

    // ---- BLF ----

    [Fact]
    public async Task 道具で_BLF_キーを足し_ランプを待つ()
    {
        _pbx.Users["201"] = Secret;
        _pbx.Hints["202"] = ("terminated", "");
        await J(PhoneTools.AddPhone(Engine, "201", server: _pbx.Server, password: Secret));
        Assert.True((await J(PhoneTools.WaitForRegistration(Engine, "201"))).GetProperty("registered").GetBoolean());

        var added = await J(PhoneTools.AddBlf(Engine, "201", "202"));
        Assert.Equal("202", added.GetProperty("target").GetString());
        Assert.True((await J(PhoneTools.WaitForBlf(Engine, "201", "202", "Idle"))).GetProperty("reached").GetBoolean());

        await _pbx.SetHintAsync("202", "confirmed");
        var inUse = await J(PhoneTools.WaitForBlf(Engine, "201", "202", "Ringing, InUse"));
        Assert.True(inUse.GetProperty("reached").GetBoolean());
        Assert.Equal("InUse", inUse.GetProperty("blf").GetProperty("state").GetString());
        Assert.True(inUse.GetProperty("blf").GetProperty("subscribed").GetBoolean());
        var status = await J(PhoneTools.GetStatus(Engine, "201"));
        Assert.Equal("InUse", status.GetProperty("blf")[0].GetProperty("state").GetString());

        var timedOut = await J(PhoneTools.WaitForBlf(Engine, "201", "202", "Ringing", 0.2));
        Assert.False(timedOut.GetProperty("reached").GetBoolean());
        Assert.Equal("InUse", timedOut.GetProperty("blf").GetProperty("state").GetString());

        var removed = await J(PhoneTools.RemoveBlf(Engine, "201", "202"));
        Assert.Equal(0, removed.GetProperty("status").GetProperty("blf").GetArrayLength());
        Assert.Equal(0, _pbx.ActiveSubscriptions);
    }

    [Fact]
    public async Task BLF_の道具の誤りは断る()
    {
        await J(PhoneTools.AddPhone(Engine, "101"));
        var ex = await Assert.ThrowsAsync<McpException>(() => PhoneTools.AddBlf(Engine, "101", "102"));
        Assert.Contains("SIP サーバーに登録しない", ex.Message);
        ex = await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForBlf(Engine, "101", "102", "Idle"));
        Assert.Contains("BLF キーがありません", ex.Message);
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.RemoveBlf(Engine, "101", "102"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.AddBlf(Engine, "999", "102"));

        _pbx.Users["201"] = Secret;
        _pbx.Hints["202"] = ("terminated", "");
        await J(PhoneTools.AddPhone(Engine, "201", server: _pbx.Server, password: Secret));
        await J(PhoneTools.AddBlf(Engine, "201", "202"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.AddBlf(Engine, "201", "202"));
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.AddBlf(Engine, "201", "2 02"));
        foreach (var bad in new[] { "", " , ", "Busy", "InCall", "3" })
        {
            await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForBlf(Engine, "201", "202", bad));
        }
        await Assert.ThrowsAsync<McpException>(() => PhoneTools.WaitForBlf(Engine, "201", "202", "Idle", 61));
    }

    [Fact]
    public async Task kodama_コマンドで_BLF_を使う()
    {
        _pbx.Users["201"] = Secret;
        _pbx.Hints["701"] = ("", "");
        var text = new StringWriter();
        var runner = new CommandRunner(Engine, text);
        foreach (var line in new[]
        {
            $"add_phone 201 server={_pbx.Server} password={Secret}",
            "wait_for_registration 201",
            "add_blf 201 701",
            "wait_for_blf 201 701 Idle",
        })
        {
            Assert.True(await runner.RunLineAsync(line).WaitAsync(Wait), line + " → " + text);
        }
        await _pbx.SetHintAsync("701", "confirmed");
        Assert.True(await runner.RunLineAsync("wait_for_blf 201 701 InUse 5").WaitAsync(Wait), text.ToString());
        Assert.True(await runner.RunLineAsync("remove_blf 201 701").WaitAsync(Wait), text.ToString());
        var lines = text.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.True(JsonDocument.Parse(lines[3]).RootElement.GetProperty("reached").GetBoolean());
        Assert.Equal("InUse", JsonDocument.Parse(lines[4]).RootElement.GetProperty("blf").GetProperty("state").GetString());
    }
}
