using System.Net;
using Kodama.Core;
using Kodama.Mcp;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// Kodama の MCP サーバー。標準入出力で MCP を話す（標準出力は MCP のもの。ログは標準エラーへ）。
// 使い方: Kodama.Mcp [--bind アドレス]
//   --bind  SIP と RTP を待ち受けるアドレス。省けば 127.0.0.1（この PC の中だけ）。

IPAddress? bind = null;
for (var i = 0; i < args.Length; i++)
{
    if (args[i] == "--bind" && i + 1 < args.Length && IPAddress.TryParse(args[i + 1], out var address))
    {
        bind = address;
        i++;
    }
    else
    {
        Console.Error.WriteLine($"分からない引数: {args[i]}");
        Console.Error.WriteLine("使い方: Kodama.Mcp [--bind アドレス]");
        return 2;
    }
}

// SIPSorcery は、答えを待つ間スレッドを止める所がある（登録など）。電話機が多くても詰まらないよう、スレッドの下限を上げておく。
ThreadPool.GetMinThreads(out var minWorker, out var minIo);
ThreadPool.SetMinThreads(Math.Max(minWorker, 64), Math.Max(minIo, 64));

await using var engine = new PhoneEngine(bind);

var builder = Host.CreateApplicationBuilder();
builder.Logging.ClearProviders();
builder.Logging.AddConsole(options => options.LogToStandardErrorThreshold = LogLevel.Trace);
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.AddSingleton(engine);
builder.Services.AddMcpServer().WithStdioServerTransport().WithToolsFromAssembly(typeof(PhoneTools).Assembly);

await builder.Build().RunAsync();
return 0;
