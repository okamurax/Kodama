using Kodama.Core;

namespace Kodama.Tests;

/// <summary>読めなかった分のあるファイルの控え（2026-12-23 のレビュー。前は、読めた分だけで上書きして、残りが消えた）。</summary>
public sealed class OverwriteGuardTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "kodama-guard-" + Guid.NewGuid().ToString("N"));
    private string FilePath => Path.Combine(_folder, "Phones.txt");

    public OverwriteGuardTests() => Directory.CreateDirectory(_folder);

    public void Dispose() => Directory.Delete(_folder, recursive: true);

    [Fact]
    public void 読めていれば_控えは取らない()
    {
        File.WriteAllText(FilePath, "中身");
        Assert.Null(new OverwriteGuard(FilePath).BeforeSave());
        Assert.Single(Directory.GetFiles(_folder));
    }

    [Fact]
    public void 読めなかったら_次に保存する前に_一度だけ控えを取る()
    {
        File.WriteAllText(FilePath, "読めなかった分もある中身");
        var guard = new OverwriteGuard(FilePath);
        guard.Arm();

        var backup = guard.BeforeSave();
        File.WriteAllText(FilePath, "新しい中身");

        Assert.NotNull(backup);
        Assert.Equal(_folder, Path.GetDirectoryName(backup));
        Assert.Matches(@"^Phones\.backup-\d{8}-\d{6}-\d{3}\.txt$", Path.GetFileName(backup)!);
        Assert.Equal("読めなかった分もある中身", File.ReadAllText(backup!));
        Assert.Null(guard.BeforeSave());
        Assert.Equal(2, Directory.GetFiles(_folder).Length);
    }

    [Fact]
    public void ファイルが無ければ_控えも無い()
    {
        var guard = new OverwriteGuard(FilePath);
        guard.Arm();
        Assert.Null(guard.BeforeSave());
        Assert.False(guard.Armed);
    }

    [Fact]
    public void 控えを取れなければ_例外を出し_次にもう一度取る()
    {
        File.WriteAllText(FilePath, "中身");
        var guard = new OverwriteGuard(FilePath);
        guard.Arm();
        using (new FileStream(FilePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.ThrowsAny<IOException>(() => guard.BeforeSave());
        }
        Assert.True(guard.Armed);
        Assert.NotNull(guard.BeforeSave());
    }
}
