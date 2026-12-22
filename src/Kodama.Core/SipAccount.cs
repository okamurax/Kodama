namespace Kodama.Core;

/// <summary>
/// SIP サーバー（Asterisk などの PBX や、IP 電話の会社のサーバー）に登録するときのアカウント。
/// 電話機にこれを付けると、その電話機は SIP サーバーに登録（REGISTER）し、電話機の番号への発信は SIP サーバーを通す。
/// </summary>
/// <param name="Server">SIP サーバーの場所。ホスト名か IP アドレス。ポートを付けるなら「ホスト:ポート」。</param>
/// <param name="User">SIP サーバーでのユーザー名（認証の名前と、登録する番号の両方に使う）。</param>
/// <param name="Password">パスワード。</param>
/// <param name="ExpirySeconds">登録の期限（秒）。期限の前に、自動で登録し直す。</param>
public sealed record SipAccount(string Server, string User, string Password, int ExpirySeconds = SipAccount.DefaultExpirySeconds)
{
    public const int DefaultExpirySeconds = 120;
    public const int MinExpirySeconds = 10;
    public const int MaxExpirySeconds = 86400;
    public const int MaxServerLength = 255;
    public const int MaxPasswordLength = 256;

    /// <summary>この電話機を、SIP サーバーの側から見た URI（sip:ユーザー@サーバー）。</summary>
    public string Uri => $"sip:{User}@{Server}";

    /// <summary>中身を確かめる。おかしければ ArgumentException（電話機を足すときにも、同じ確かめをする）。</summary>
    public void Validate() => Phone.ValidateAccount(this);

    /// <summary>記録などに書くときの形。パスワードは書かない。</summary>
    public override string ToString() => $"{User}@{Server}";

    // record が自動で作る「全部の中身を書く」形で、パスワードが記録に出ないようにする。
    private bool PrintMembers(System.Text.StringBuilder builder)
    {
        builder.Append($"Server = {Server}, User = {User}, Password = ***, ExpirySeconds = {ExpirySeconds}");
        return true;
    }
}

/// <summary>SIP サーバーへの登録の状態。</summary>
public enum RegistrationState
{
    /// <summary>登録しない電話機（アカウントが無い）。</summary>
    None,

    /// <summary>登録を頼んでいる（まだ答えが無い）。</summary>
    Registering,

    /// <summary>登録できている。</summary>
    Registered,

    /// <summary>登録できなかった（わけは RegistrationError）。</summary>
    Failed,
}
