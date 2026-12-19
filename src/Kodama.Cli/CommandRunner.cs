using System.ComponentModel;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Kodama.Core;
using Kodama.Mcp;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace Kodama.Cli;

/// <summary>
/// 1 行のコマンドを、MCP の道具（PhoneTools）の呼び出しにして動かす。
/// 書き方は「道具の名前 引数…」。引数は、順に並べるか、名前=値 で書く（字に空白があれば "…" で囲む）。
/// 結果は、1 コマンドにつき 1 行の JSON。失敗は {"error":"…"}。
/// </summary>
public sealed class CommandRunner
{
    /// <summary>1 行の長さの上限。</summary>
    public const int MaxLineLength = 4096;

    /// <summary>sleep で待てる長さの上限（秒）。</summary>
    public const double MaxSleepSeconds = 60;

    private sealed record Tool(string Name, string Description, MethodInfo Method, ParameterInfo[] Args)
    {
        public string Usage => Name + string.Concat(Args.Select(a =>
            a.HasDefaultValue ? $" [{a.Name}={Show(a.DefaultValue)}]" : $" {a.Name}"));

        private static string Show(object? value) => value switch
        {
            null => "",
            bool b => b ? "true" : "false",
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? "",
        };
    }

    private static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private static readonly Tool[] Tools = typeof(PhoneTools)
        .GetMethods(BindingFlags.Public | BindingFlags.Static)
        .Select(m => (Method: m, Attr: m.GetCustomAttribute<McpServerToolAttribute>()))
        .Where(x => x.Attr?.Name != null)
        .Select(x => new Tool(
            x.Attr!.Name!,
            x.Method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? "",
            x.Method,
            x.Method.GetParameters()
                .Where(p => p.ParameterType != typeof(PhoneEngine) && p.ParameterType != typeof(CancellationToken))
                .ToArray()))
        .OrderBy(t => t.Name, StringComparer.Ordinal)
        .ToArray();

    private readonly PhoneEngine _engine;
    private readonly TextWriter _output;

    public CommandRunner(PhoneEngine engine, TextWriter output)
    {
        _engine = engine;
        _output = output;
    }

    /// <summary>使えるコマンドの名前（道具と、help・sleep）。</summary>
    public static IReadOnlyList<string> Commands { get; } =
        Tools.Select(t => t.Name).Concat(["help", "sleep"]).OrderBy(n => n, StringComparer.Ordinal).ToArray();

    /// <summary>
    /// 1 行を動かす。うまくいけば true。空の行と # で始まる行は、何もせず true。
    /// 失敗（書き方の誤り・できない頼み）は、{"error":"…"} を書いて false。例外は出さない（取り消しを除く）。
    /// </summary>
    public async Task<bool> RunLineAsync(string? line, CancellationToken cancel = default)
    {
        line = line?.Trim() ?? "";
        if (line.Length == 0 || line[0] == '#')
        {
            return true;
        }
        try
        {
            if (line.Length > MaxLineLength)
            {
                throw new FormatException($"1 行が長すぎます（{MaxLineLength} 字まで）。");
            }
            var tokens = Split(line);
            var name = tokens[0].ToLowerInvariant();
            var args = tokens.Skip(1).ToArray();

            if (name == "help")
            {
                Help(args);
                return true;
            }
            if (name == "sleep")
            {
                await SleepAsync(args, cancel).ConfigureAwait(false);
                return true;
            }
            var tool = Array.Find(Tools, t => t.Name == name || t.Name.Replace("_", "") == name)
                ?? throw new FormatException($"「{Short(tokens[0])}」というコマンドはありません。help で一覧を見られます。");

            var values = Bind(tool, args, cancel);
            var result = await ((Task<string>)tool.Method.Invoke(null, values)!).ConfigureAwait(false);
            _output.WriteLine(result);
            return true;
        }
        catch (TargetInvocationException ex) when (ex.InnerException is McpException or ArgumentException or InvalidOperationException)
        {
            Error(ex.InnerException!.Message);
        }
        catch (Exception ex) when (ex is McpException or FormatException)
        {
            Error(ex.Message);
        }
        return false;
    }

    private void Error(string message) => _output.WriteLine(JsonSerializer.Serialize(new { error = message }, Json));

    private void Help(string[] args)
    {
        if (args.Length == 0)
        {
            _output.WriteLine("書き方: コマンド 引数…（順に並べるか、名前=値。[ ] は省ける引数と、省いたときの値）");
            foreach (var tool in Tools)
            {
                _output.WriteLine("  " + tool.Usage);
            }
            _output.WriteLine("  sleep seconds");
            _output.WriteLine("  help [コマンド]");
            _output.WriteLine("  quit");
            return;
        }
        var wanted = args[0].ToLowerInvariant();
        var found = Array.Find(Tools, t => t.Name == wanted || t.Name.Replace("_", "") == wanted)
            ?? throw new FormatException($"「{Short(args[0])}」というコマンドはありません。");
        _output.WriteLine(found.Usage);
        _output.WriteLine("  " + found.Description);
        foreach (var arg in found.Args)
        {
            _output.WriteLine($"  {arg.Name}: {arg.GetCustomAttribute<DescriptionAttribute>()?.Description}");
        }
    }

    private static async Task SleepAsync(string[] args, CancellationToken cancel)
    {
        if (args.Length != 1
            || !double.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var seconds)
            || double.IsNaN(seconds) || seconds < 0 || seconds > MaxSleepSeconds)
        {
            throw new FormatException($"書き方: sleep 秒（0〜{MaxSleepSeconds}）");
        }
        await Task.Delay(TimeSpan.FromSeconds(seconds), cancel).ConfigureAwait(false);
    }

    /// <summary>引数の字を、道具の引数に当てはめる。</summary>
    private object?[] Bind(Tool tool, string[] args, CancellationToken cancel)
    {
        var given = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var next = 0;
        foreach (var arg in args)
        {
            ParameterInfo? target = null;
            var value = arg;
            var eq = arg.IndexOf('=');
            if (eq > 0)
            {
                // 「名前=値」。= の前が引数の名前のときだけ（名前でなければ、= を含む値として順に当てる）。
                var key = arg[..eq].Replace("_", "");
                target = Array.Find(tool.Args, a => string.Equals(a.Name, key, StringComparison.OrdinalIgnoreCase));
                if (target != null)
                {
                    value = arg[(eq + 1)..];
                }
            }
            if (target == null)
            {
                while (next < tool.Args.Length && given.ContainsKey(tool.Args[next].Name!))
                {
                    next++;
                }
                if (next >= tool.Args.Length)
                {
                    throw new FormatException($"引数が多すぎます。書き方: {tool.Usage}");
                }
                target = tool.Args[next++];
            }
            if (!given.TryAdd(target.Name!, value))
            {
                throw new FormatException($"引数 {target.Name} が 2 回あります。書き方: {tool.Usage}");
            }
        }

        var all = tool.Method.GetParameters();
        var values = new object?[all.Length];
        for (var i = 0; i < all.Length; i++)
        {
            var p = all[i];
            if (p.ParameterType == typeof(PhoneEngine))
            {
                values[i] = _engine;
            }
            else if (p.ParameterType == typeof(CancellationToken))
            {
                values[i] = cancel;
            }
            else if (given.TryGetValue(p.Name!, out var text))
            {
                values[i] = Convert(p, text, tool);
            }
            else if (p.HasDefaultValue)
            {
                values[i] = p.DefaultValue;
            }
            else
            {
                throw new FormatException($"引数 {p.Name} がありません。書き方: {tool.Usage}");
            }
        }
        return values;
    }

    private static object Convert(ParameterInfo p, string text, Tool tool)
    {
        var type = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
        if (type == typeof(string))
        {
            return text;
        }
        if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var i))
        {
            return i;
        }
        if (type == typeof(double) && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d))
        {
            return d;
        }
        if (type == typeof(bool))
        {
            switch (text.ToLowerInvariant())
            {
                case "true" or "1" or "yes" or "on": return true;
                case "false" or "0" or "no" or "off": return false;
            }
        }
        var kind = type == typeof(int) ? "整数" : type == typeof(double) ? "数" : type == typeof(bool) ? "true か false" : type.Name;
        throw new FormatException($"引数 {p.Name} は{kind}で書いてください（「{Short(text)}」は読めない）。書き方: {tool.Usage}");
    }

    private static string Short(string text) => text.Length > 40 ? text[..40] + "…" : text;

    /// <summary>1 行を、空白で区切る。"…" の中の空白は区切らない（中の " は \" と書く）。</summary>
    public static List<string> Split(string line)
    {
        var tokens = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;
        var started = false;
        for (var i = 0; i < line.Length; i++)
        {
            var c = line[i];
            if (inQuotes)
            {
                if (c == '\\' && i + 1 < line.Length && line[i + 1] is '"' or '\\')
                {
                    current.Append(line[++i]);
                }
                else if (c == '"')
                {
                    inQuotes = false;
                }
                else
                {
                    current.Append(c);
                }
            }
            else if (c == '"')
            {
                inQuotes = true;
                started = true;
            }
            else if (char.IsWhiteSpace(c))
            {
                if (started)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                    started = false;
                }
            }
            else
            {
                current.Append(c);
                started = true;
            }
        }
        if (inQuotes)
        {
            throw new FormatException("\" が閉じていません。");
        }
        if (started)
        {
            tokens.Add(current.ToString());
        }
        return tokens;
    }
}
