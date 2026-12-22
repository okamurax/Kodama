namespace Kodama.Tests;

/// <summary>
/// .NET Framework で補っている Task.WaitAsync（src/Shared/TaskWaitAsync.cs）が、新しい .NET と同じにふるまうこと。
/// 待つ相手の失敗は、包まずにそのまま投げる（Polyfill の WaitAsync は、ここが食い違っていた）。
/// </summary>
public class TaskWaitAsyncTests
{
    private static readonly TimeSpan Long = TimeSpan.FromSeconds(10);

    private static async Task FailLaterAsync()
    {
        await Task.Delay(50);
        throw new InvalidOperationException("失敗");
    }

    private static async Task<int> FailLaterAsync<T>()
    {
        await Task.Delay(50);
        throw new InvalidOperationException("失敗");
    }

    [Fact]
    public async Task 待つ相手が失敗したら_その例外をそのまま投げる()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => FailLaterAsync().WaitAsync(Long));
        Assert.Equal("失敗", ex.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() => FailLaterAsync<int>().WaitAsync(Long));
        await Assert.ThrowsAsync<InvalidOperationException>(() => FailLaterAsync().WaitAsync(CancellationToken.None));
        using var cts = new CancellationTokenSource();
        await Assert.ThrowsAsync<InvalidOperationException>(() => FailLaterAsync<int>().WaitAsync(cts.Token));
    }

    [Fact]
    public async Task 終わった相手の失敗も_そのまま投げる()
    {
        var failed = Task.FromException<int>(new ArgumentException("終わっている"));
        await Assert.ThrowsAsync<ArgumentException>(() => failed.WaitAsync(Long));
        await Assert.ThrowsAsync<ArgumentException>(() => ((Task)failed).WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task 結果を返す()
    {
        Assert.Equal(7, await Task.Delay(30).ContinueWith(_ => 7).WaitAsync(Long));
        Assert.Equal(8, await Task.FromResult(8).WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task 時間切れなら_TimeoutException()
    {
        var never = new TaskCompletionSource<int>().Task;
        await Assert.ThrowsAsync<TimeoutException>(() => never.WaitAsync(TimeSpan.FromMilliseconds(50)));
        await Assert.ThrowsAsync<TimeoutException>(() => ((Task)never).WaitAsync(TimeSpan.Zero));
    }

    [Fact]
    public async Task 取り消したら_TaskCanceledException()
    {
        var never = new TaskCompletionSource<int>().Task;
        using var cts = new CancellationTokenSource(50);
        await Assert.ThrowsAsync<TaskCanceledException>(() => never.WaitAsync(cts.Token));
        await Assert.ThrowsAsync<TaskCanceledException>(() => ((Task)never).WaitAsync(Long, cts.Token));
    }

    [Fact]
    public async Task 相手が取り消されたら_TaskCanceledException()
    {
        var tcs = new TaskCompletionSource<int>();
        tcs.SetCanceled();
        await Assert.ThrowsAsync<TaskCanceledException>(() => tcs.Task.WaitAsync(Long));
    }

    [Fact]
    public async Task 時間の範囲がおかしければ_ArgumentOutOfRangeException()
    {
        var never = new TaskCompletionSource<int>().Task;
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => never.WaitAsync(TimeSpan.FromMilliseconds(-2)));
    }
}
