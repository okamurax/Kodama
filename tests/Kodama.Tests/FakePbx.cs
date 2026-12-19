using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using SIPSorcery.SIP;

namespace Kodama.Tests;

/// <summary>
/// テスト用の小さな PBX。本物の PBX（Asterisk など）の代わりに、次のことだけをする。
/// ・REGISTER を受ける。ダイジェスト認証（401 で問い、答えを確かめる）をして、ユーザーの居場所（Contact）を覚える。
/// ・INVITE を受ける。ダイジェスト認証（407）をして、宛先のユーザーの居場所へそのまま取り次ぐ（状態を持たない取り次ぎ）。
///   通話が始まったあとのやり取り（ACK・BYE・保留の INVITE）は、電話機同士が直接する。
/// </summary>
internal sealed class FakePbx : IAsyncDisposable
{
    public const string Realm = "kodama-test";

    private readonly SIPTransport _transport = new();
    private readonly IPEndPoint _local;
    private readonly ConcurrentDictionary<string, string> _nonces = new();
    private readonly ConcurrentDictionary<string, byte> _forwarded = new();
    private int _registers;
    private int _invitesForwarded;

    /// <summary>ユーザー名とパスワード。</summary>
    public ConcurrentDictionary<string, string> Users { get; } = new();

    /// <summary>登録されているユーザーの居場所。</summary>
    public ConcurrentDictionary<string, SIPURI> Bindings { get; } = new();

    /// <summary>登録の答えに書く期限（秒）。null なら、頼まれたとおり。</summary>
    public int? ForcedExpiry { get; set; }

    /// <summary>受け付けた（認証の済んだ）REGISTER の数。期限 0（登録の取り消し）も数える。</summary>
    public int Registers => Volatile.Read(ref _registers);

    /// <summary>取り次いだ INVITE の数。</summary>
    public int InvitesForwarded => Volatile.Read(ref _invitesForwarded);

    public int Port { get; }

    /// <summary>内線のアカウントに書く、PBX の場所。</summary>
    public string Server => $"127.0.0.1:{Port}";

    public FakePbx()
    {
        var channel = new SIPUDPChannel(new IPEndPoint(IPAddress.Loopback, 0));
        _transport.AddSIPChannel(channel);
        Port = channel.Port;
        _local = new IPEndPoint(IPAddress.Loopback, Port);
        _transport.SIPTransportRequestReceived += OnRequest;
        _transport.SIPTransportResponseReceived += OnResponse;
    }

    private async Task OnRequest(SIPEndPoint local, SIPEndPoint remote, SIPRequest request)
    {
        try
        {
            switch (request.Method)
            {
                case SIPMethodsEnum.REGISTER:
                    await OnRegister(request);
                    break;
                case SIPMethodsEnum.INVITE when string.IsNullOrEmpty(request.Header.To.ToTag):
                    await OnInvite(request);
                    break;
                case SIPMethodsEnum.ACK or SIPMethodsEnum.CANCEL:
                    // 取り次いだ INVITE の続きだけを、同じ宛先へ取り次ぐ（こちらが断った INVITE への ACK は、ここで終わり）。
                    if (_forwarded.ContainsKey(request.Header.Vias.TopViaHeader.Branch)
                        && Bindings.TryGetValue(request.URI.User, out var contact))
                    {
                        await Forward(request, contact);
                    }
                    break;
                default:
                    await Reply(request, SIPResponseStatusCodesEnum.MethodNotAllowed);
                    break;
            }
        }
        catch (Exception)
        {
            // テストの道具の失敗で、テストのプロセスを落とさない（テストは、答えが来ないことで失敗する）。
        }
    }

    private async Task OnRegister(SIPRequest request)
    {
        if (!await Authenticate(request, SIPAuthorisationHeadersEnum.WWWAuthenticate, SIPResponseStatusCodesEnum.Unauthorised))
        {
            return;
        }
        var user = request.Header.To.ToURI.User;
        var contact = request.Header.Contact?.FirstOrDefault();
        var expires = contact?.Expires >= 0 ? contact.Expires : request.Header.Expires;
        if (expires > 0 && ForcedExpiry is { } forced)
        {
            expires = forced;
        }
        Interlocked.Increment(ref _registers);
        var ok = SIPResponse.GetResponse(request, SIPResponseStatusCodesEnum.Ok, null);
        if (contact == null || expires <= 0)
        {
            Bindings.TryRemove(user, out _);
            ok.Header.Expires = 0;
        }
        else
        {
            Bindings[user] = contact.ContactURI.CopyOf();
            ok.Header.Contact = [new SIPContactHeader(null, contact.ContactURI.CopyOf()) { Expires = expires }];
            ok.Header.Expires = expires;
        }
        await _transport.SendResponseAsync(ok);
    }

    private async Task OnInvite(SIPRequest request)
    {
        if (!await Authenticate(request, SIPAuthorisationHeadersEnum.ProxyAuthenticate, SIPResponseStatusCodesEnum.ProxyAuthenticationRequired))
        {
            return;
        }
        if (!Bindings.TryGetValue(request.URI.User, out var contact))
        {
            await Reply(request, SIPResponseStatusCodesEnum.NotFound);
            return;
        }
        _forwarded[request.Header.Vias.TopViaHeader.Branch] = 0;
        Interlocked.Increment(ref _invitesForwarded);
        await Forward(request, contact);
    }

    /// <summary>要求を、宛先を居場所に書き換え、自分の Via を足して送る。</summary>
    private async Task Forward(SIPRequest request, SIPURI contact)
    {
        var forward = request.Copy();
        forward.URI = contact.CopyOf();
        // Via の印は、元の印から決める（再送・ACK・CANCEL が、同じやり取りのものと分かるように）。
        using var sha1 = SHA1.Create();
        var hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(request.Header.Vias.TopViaHeader.Branch));
        var branch = "z9hG4bK" + BitConverter.ToString(hash).Replace("-", "")[..24];
        forward.Header.Vias.PushViaHeader(new SIPViaHeader(_local, branch));
        await _transport.SendRequestAsync(new SIPEndPoint(SIPProtocolsEnum.udp, NetFxShims.ParseEndPoint(contact.Host)), forward);
    }

    /// <summary>取り次いだ要求への答えを、自分の Via を外して、元の送り手へ返す。</summary>
    private async Task OnResponse(SIPEndPoint local, SIPEndPoint remote, SIPResponse response)
    {
        try
        {
            if (response.Header.Vias.Length < 2)
            {
                return;
            }
            response.Header.Vias.PopTopViaHeader();
            await _transport.SendResponseAsync(response);
        }
        catch (Exception)
        {
            // 上と同じ。
        }
    }

    /// <summary>ダイジェスト認証。通れば true。通らなければ、問い（401・407）か 403 を返して false。</summary>
    private async Task<bool> Authenticate(SIPRequest request, SIPAuthorisationHeadersEnum challengeType, SIPResponseStatusCodesEnum challengeStatus)
    {
        var given = request.Header.AuthenticationHeaders.FirstOrDefault()?.SIPDigest;
        if (given == null || string.IsNullOrEmpty(given.Response))
        {
            var nonce = Guid.NewGuid().ToString("N");
            _nonces[nonce] = "";
            var challenge = SIPResponse.GetResponse(request, challengeStatus, null);
            challenge.Header.AuthenticationHeaders.Add(new SIPAuthenticationHeader(challengeType, Realm, nonce));
            await _transport.SendResponseAsync(challenge);
            return false;
        }
        var good = false;
        if (given.Realm == Realm && _nonces.ContainsKey(given.Nonce ?? "")
            && Users.TryGetValue(given.Username ?? "", out var password))
        {
            var expected = given.CopyOf();
            expected.SetCredentials(given.Username, password, given.URI, request.Method.ToString());
            good = string.Equals(expected.GetDigest(), given.Response, StringComparison.OrdinalIgnoreCase);
        }
        if (!good)
        {
            await Reply(request, SIPResponseStatusCodesEnum.Forbidden);
        }
        return good;
    }

    private Task Reply(SIPRequest request, SIPResponseStatusCodesEnum status) =>
        _transport.SendResponseAsync(SIPResponse.GetResponse(request, status, null));

    public ValueTask DisposeAsync()
    {
        _transport.Shutdown();
        return default;
    }
}
