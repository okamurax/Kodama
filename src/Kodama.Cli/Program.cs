using System.Text;
using Kodama.Cli;

// kodama コマンド。使い方は kodama --help。
var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
Console.OutputEncoding = utf8;
if (Console.IsInputRedirected)
{
    Console.InputEncoding = utf8;
}

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) =>
{
    // Ctrl+C。動いているコマンドをやめて、内線を片付けてから終わる。
    e.Cancel = true;
    stop.Cancel();
};

return await CliApp.RunAsync(args, Console.In, Console.Out, Console.Error, !Console.IsInputRedirected, stop.Token);
