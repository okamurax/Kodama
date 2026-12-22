// .NET Framework 4.8 にない Task.WaitAsync を、新しい .NET と同じふるまいで補う（どのプロジェクトにも、ソースとして入る）。
// Polyfill 7.33.0 の WaitAsync は使わない。待つ相手が失敗しても成功として終わる（Task 版）・
// 例外を AggregateException に包む（Task<T> 版）という食い違いがあるため（Directory.Build.targets で外している）。

namespace System.Threading.Tasks;

internal static class TaskWaitAsync
{
    /// <summary>Task.Delay が受け付ける最長の待ち時間（ミリ秒）。</summary>
    private const uint MaxTimeoutMs = uint.MaxValue - 1;

    public static Task WaitAsync(this Task task, CancellationToken cancellationToken) =>
        task.WaitAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    public static Task WaitAsync(this Task task, TimeSpan timeout) =>
        task.WaitAsync(timeout, default);

    /// <summary>
    /// task が終わるか、時間切れになるか、取り消されるまで待つ。
    /// task が失敗したらその例外を、時間切れなら TimeoutException を、取り消されたら TaskCanceledException を投げる。
    /// 時間切れ・取り消しのときも、task そのものは止めない。
    /// </summary>
    public static async Task WaitAsync(this Task task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        if (task is null)
        {
            throw new ArgumentNullException(nameof(task));
        }
        var ms = (long)timeout.TotalMilliseconds;
        if (ms < -1 || ms > MaxTimeoutMs)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout));
        }

        if (!task.IsCompleted)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                throw Canceled(cancellationToken);
            }
            if (timeout == TimeSpan.Zero)
            {
                throw new TimeoutException();
            }
            if (cancellationToken.CanBeCanceled || timeout != Timeout.InfiniteTimeSpan)
            {
                using var stopDelay = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var delay = Task.Delay(timeout, stopDelay.Token);
                if (await Task.WhenAny(task, delay).ConfigureAwait(false) != task)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        throw Canceled(cancellationToken);
                    }
                    throw new TimeoutException();
                }
                stopDelay.Cancel();
            }
        }
        // 終わった task を待って、失敗ならその例外をそのまま投げる。
        await task.ConfigureAwait(false);
    }

    /// <summary>新しい .NET と同じく、取り消しは（OperationCanceledException でなく）TaskCanceledException で知らせる。</summary>
    private static TaskCanceledException Canceled(CancellationToken cancellationToken) =>
        new(Task.FromCanceled(cancellationToken));

    public static Task<TResult> WaitAsync<TResult>(this Task<TResult> task, CancellationToken cancellationToken) =>
        task.WaitAsync(Timeout.InfiniteTimeSpan, cancellationToken);

    public static Task<TResult> WaitAsync<TResult>(this Task<TResult> task, TimeSpan timeout) =>
        task.WaitAsync(timeout, default);

    public static async Task<TResult> WaitAsync<TResult>(this Task<TResult> task, TimeSpan timeout, CancellationToken cancellationToken)
    {
        await ((Task)task).WaitAsync(timeout, cancellationToken).ConfigureAwait(false);
        return await task.ConfigureAwait(false);
    }
}
