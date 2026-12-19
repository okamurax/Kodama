namespace Kodama.Core;

/// <summary>
/// PBX（SIP のサーバー）に登録するときのアカウント。
/// 内線にこれを付けると、その内線は PBX に登録（REGISTER）し、内線番号への発信は PBX を通す。
/// </summary>
/// <param name="Server">PBX の場所。ホスト名か IP アドレス。ポートを付けるなら「ホスト:ポート」。</param>
/// <param name="User">PBX でのユーザー名（認証の名前と、登録する番号の両方に使う）。</param>
/// <param name="Password">パスワード。</param>
/// <param name="ExpirySeconds">登録の期限（秒）。期限の前に、自動で登録し直す。</param>
public sealed record SipAccount(string Server, string User, string Password, int ExpirySeconds = SipAccount.DefaultExpirySeconds)
{
    public const int DefaultExpirySeconds = 120;
    public const int MinExpirySeconds = 10;
    public const int MaxExpirySeconds = 86400;
    public const int MaxServerLength = 255;
    public const int MaxPasswordLength = 256;

    /// <summary>この内線を、PBX の側から見た URI（sip:ユーザー@サーバー）。</summary>
    public string Uri => $"sip:{User}@{Server}";

    /// <summary>中身を確かめる。おかしければ ArgumentException（内線を足すときにも、同じ確かめをする）。</summary>
    public void Validate() => Extension.ValidateAccount(this);

    /// <summary>記録などに書くときの形。パスワードは書かない。</summary>
    public override string ToString() => $"{User}@{Server}";

    // record が自動で作る「全部の中身を書く」形で、パスワードが記録に出ないようにする。
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Server = {Server}, User = {User}, Password = ***, ExpirySeconds = {ExpirySeconds}");
        return true;
    }
}

/// <summary>PBX への登録の状態。</summary>
public enum RegistrationState
{
    /// <summary>登録しない内線（アカウントが無い）。</summary>
    None,

    /// <summary>登録を頼んでいる（まだ答えが無い）。</summary>
    Registering,

    /// <summary>登録できている。</summary>
    Registered,

    /// <summary>登録できなかった（わけは RegistrationError）。</summary>
    Failed,
}
