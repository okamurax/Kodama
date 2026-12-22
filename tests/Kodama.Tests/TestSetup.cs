using System.Runtime.CompilerServices;

namespace Kodama.Tests;

internal static class TestSetup
{
    /// <summary>
    /// テストは、たくさんの電話機を並べて動かす。SIPSorcery は、答えを待つ間スレッドを止める所があるので、
    /// スレッドの下限を上げておく（上げないと、スレッドが増えるのを待って、全体が秒単位で止まる）。
    /// アプリ（Kodama.Mcp・kodama）も、起動のときに同じことをしている。
    /// </summary>
    [ModuleInitializer]
    internal static void Init()
    {
        ThreadPool.GetMinThreads(out var worker, out var io);
        ThreadPool.SetMinThreads(Math.Max(worker, 64), Math.Max(io, 64));
    }
}