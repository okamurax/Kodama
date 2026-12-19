using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging;

namespace Kodama.Tests;

/// <summary>
/// SIPSorcery が出すログを集める。テストが失敗したときに、SIPSorcery の中で何が起きたかを追うためのもの。
/// SIPSorcery はログの出し先を型ごとに最初の 1 回だけ決めるので、テストが始まる前に差し込む。
/// </summary>
internal static class SipSorceryLog
{
    private const int Max = 5000;
    private static readonly ConcurrentQueue<(DateTime Time, string Text)> Lines = new();

    [ModuleInitializer]
    internal static void Install() => SIPSorcery.LogFactory.Set(new Factory());

    /// <summary>この時刻より後のログ（古い順）。</summary>
    public static IReadOnlyList<string> Since(DateTime time) =>
        Lines.Where(l => l.Time >= time).Select(l => $"{l.Time:HH:mm:ss.fff} {l.Text}").ToArray();

    private sealed class Factory : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => new Logger(categoryName);
        public void AddProvider(ILoggerProvider provider) { }
        public void Dispose() { }
    }

    private sealed class Logger(string category) : ILogger
    {
        private readonly string _name = category[(category.LastIndexOf('.') + 1)..];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel))
            {
                return;
            }
            var text = $"[{logLevel}] {_name}: {formatter(state, exception)}";
            if (exception != null)
            {
                text += " / " + exception.GetType().Name + ": " + exception.Message;
            }
            Lines.Enqueue((DateTime.Now, text));
            while (Lines.Count > Max && Lines.TryDequeue(out _))
            {
            }
        }
    }
}
