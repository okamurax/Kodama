using System.Net;
using Kodama.Core;

namespace Kodama.Cli;

/// <summary>
/// kodama コマンドの本体。コマンドを、引数（-c）・ファイル（-f）・標準入力のどれかから読んで、順に動かす。
/// 電話（内線）は、このプロセスが動いている間だけある。
/// </summary>
public static class CliApp
{
    public const string Usage = """
        使い方: kodama [--bind アドレス] [--keep-going] [-c "コマンド; コマンド…" | -f ファイル]
          -c            コマンドを ; で区切って並べたものを、順に動かす。
          -f            ファイルの行を、順に動かす（# で始まる行と空の行は飛ばす）。
          （どちらも無ければ、標準入力から 1 行ずつ読む。端末なら対話になる。quit で終わる）
          --bind        SIP と RTP を待ち受けるアドレス。省けば 127.0.0.1（この PC の中だけ）。
          --keep-going  失敗したコマンドがあっても、続きを動かす（対話のときは、いつも続ける）。
        コマンドの一覧は help。結果は 1 コマンドにつき 1 行の JSON（失敗は {"error":"…"}）。
        終了コード: 0 = 全部うまくいった、1 = 失敗したコマンドがある、2 = 使い方の誤り。
        """;

    /// <summary>動かす。終了コードを返す。</summary>
    public static async Task<int> RunAsync(
        string[] args, TextReader input, TextWriter output, TextWriter error, bool interactive, CancellationToken cancel = default)
    {
        IPAddress? bind = null;
        string? commands = null;
        string? file = null;
        var keepGoing = false;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            var value = i + 1 < args.Length ? args[i + 1] : null;
            if (arg is "--help" or "-h" or "/?")
            {
                output.WriteLine(Usage);
                return 0;
            }
            if (arg == "--keep-going")
            {
                keepGoing = true;
            }
            else if (arg == "--bind" && value != null && IPAddress.TryParse(value, out var address))
            {
                bind = address;
                i++;
            }
            else if (arg == "-c" && value != null && commands == null && file == null)
            {
                commands = value;
                i++;
            }
            else if (arg == "-f" && value != null && commands == null && file == null)
            {
                file = value;
                i++;
            }
            else
            {
                error.WriteLine($"分からない引数: {(arg.Length > 60 ? arg[..60] + "…" : arg)}");
                error.WriteLine(Usage);
                return 2;
            }
        }

        IEnumerable<string?> lines;
        if (commands != null)
        {
            lines = SplitCommands(commands);
            interactive = false;
        }
        else if (file != null)
        {
            try
            {
                lines = File.ReadAllLines(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                error.WriteLine($"ファイルを読めません: {ex.Message}");
                return 2;
            }
            interactive = false;
        }
        else
        {
            lines = ReadLines(input, interactive ? output : null);
        }

        await using var engine = new PhoneEngine(bind);
        var runner = new CommandRunner(engine, output);
        var failed = false;
        try
        {
            foreach (var line in lines)
            {
                var text = line?.Trim() ?? "";
                if (text.Equals("quit", StringComparison.OrdinalIgnoreCase) || text.Equals("exit", StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }
                if (!await runner.RunLineAsync(text, cancel).ConfigureAwait(false))
                {
                    failed = true;
                    if (!interactive && !keepGoing)
                    {
                        break;
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            failed = true;
        }
        return failed ? 1 : 0;
    }

    /// <summary>-c の字を、; で区切る（"…" の中の ; は区切らない）。</summary>
    public static List<string> SplitCommands(string commands)
    {
        var list = new List<string>();
        var start = 0;
        var inQuotes = false;
        for (var i = 0; i < commands.Length; i++)
        {
            var c = commands[i];
            if (inQuotes && c == '\\' && i + 1 < commands.Length)
            {
                i++;
            }
            else if (c == '"')
            {
                inQuotes = !inQuotes;
            }
            else if (c == ';' && !inQuotes)
            {
                list.Add(commands[start..i]);
                start = i + 1;
            }
        }
        list.Add(commands[start..]);
        return list;
    }

    private static IEnumerable<string?> ReadLines(TextReader input, TextWriter? prompt)
    {
        while (true)
        {
            prompt?.Write("kodama> ");
            prompt?.Flush();
            var line = input.ReadLine();
            if (line == null)
            {
                yield break;
            }
            yield return line;
        }
    }
}
