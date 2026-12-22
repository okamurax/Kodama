using System.Text;
using Kodama.Cli;

// kodama コマンド。使い方は kodama --help。
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.OutputEncoding = utf8;
if (Console.IsInputRedirected)
{
    Console.InputEncoding = utf8;
}

// SIPSorcery は、答えを待つ間スレッドを止める所がある（登録など）。電話機が多くても詰まらないよう、スレッドの下限を上げておく。
ThreadPool.GetMinThreads(out var minWorker, out var minIo);
ThreadPool.SetMinThreads(Math.Max(minWorker, 64), Math.Max(minIo, 64));

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Ctrl+C。動いているコマンドをやめて、電話機を片付けてから終わる。
    e.Cancel = true;
    stop.Cancel();
};

return await CliApp.RunAsync(args, Console.In, Console.Out, Console.Error, !Console.IsInputRedirected, stop.Token);
