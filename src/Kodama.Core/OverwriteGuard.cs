namespace Kodama.Core;

/// <summary>
/// 読めなかった分のあるファイルを、上書きで失わないための控え（2026-12-23 のレビュー。前は、電話機・アドレス帳・接続先の
/// ファイルを読めなかったとき、次に保存すると、読めた分だけ（読めなければ空）で上書きし、残りが消えた）。
/// 読めなかったときに <see cref="Arm"/> を、保存する前にいつも <see cref="BeforeSave"/> を呼ぶ。
/// </summary>
public sealed class OverwriteGuard(string path)
{
    /// <summary>次に保存する前に、控えを取るか。</summary>
    public bool Armed { get; private set; }

    /// <summary>ファイルに、読めなかった分がある。次に保存する前に控えを取る。</summary>
    public void Arm() => Armed = true;

    /// <summary>
    /// 読めなかった分があれば、今のファイルを、同じフォルダの「名前.backup-日時.拡張子」に写す。写したらその場所を返す（要らなければ null）。
    /// 写せなければ例外を出すので、呼んだ側は保存しない（控えは、次に保存するときにもう一度取る）。
    /// </summary>
    public string? BeforeSave()
    {
        if (!Armed)
        {
            return null;
        }
        string? backup = null;
        if (File.Exists(path))
        {
            var name = $"{Path.GetFileNameWithoutExtension(path)}.backup-{DateTime.Now:yyyyMMdd-HHmmss-fff}{Path.GetExtension(path)}";
            backup = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(path))!, name);
            File.Copy(path, backup, overwrite: false);
        }
        Armed = false;
        return backup;
    }
}
