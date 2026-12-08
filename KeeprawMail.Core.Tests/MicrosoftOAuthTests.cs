using System.Text;
using KeeprawMail.Core.Auth;
using KeeprawMail.Core.Networking;
using KeeprawMail.Core.Security;
using KeeprawMail.Core.Tests.Fakes;

namespace KeeprawMail.Core.Tests;

public class MicrosoftOAuthTests : IDisposable
{
    private readonly FakeOAuthServer _oauth = new();
    private readonly NetworkClientFactory _factory = new();
    private readonly InMemoryCredentialStore _store = new();
    private const string AccountId = "microsoft-account-id";

    public void Dispose()
    {
        _oauth.Dispose();
        _factory.Dispose();
    }

    private (MicrosoftOAuthClient Client, FakeBrowser Browser) NewClient(string email = "user@example.test")
    {
        _oauth.TokenHandler = form => form.GetValueOrDefault("grant_type") switch
        {
            "authorization_code" => (200, "{\"access_token\":\"ms-access-1\",\"refresh_token\":\"ms-refresh-1\",\"expires_in\":3600,\"token_type\":\"Bearer\",\"id_token\":\"" + IdToken(email) + "\"}"),
            "refresh_token" when form.GetValueOrDefault("refresh_token") == "revoked" => (400, "{\"error\":\"invalid_grant\",\"error_description\":\"AADSTS700082: refresh token expired\"}"),
            "refresh_token" => (200, "{\"access_token\":\"ms-access-r\",\"refresh_token\":\"ms-refresh-2\",\"expires_in\":3600,\"token_type\":\"Bearer\"}"),
            _ => (400, "{\"error\":\"unsupported_grant_type\"}"),
        };
        var browser = new FakeBrowser { Callbacks = q => [$"?code=abc&state={Uri.EscapeDataString(q["state"]!)}"] };
        var client = new MicrosoftOAuthClient(new MicrosoftOAuthOptions
        {
            ClientId = "microsoft-client-id",
            TokenEndpoint = new Uri($"http://127.0.0.1:{_oauth.Port}/token"),
            LoopbackHost = "127.0.0.1",
            LoginTimeout = TimeSpan.FromSeconds(20),
        }, _factory.CreateHttpClient, browser);
        return (client, browser);
    }

    private static string IdToken(string email)
    {
        static string B64(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return B64("{\"alg\":\"none\",\"typ\":\"JWT\"}") + "." + B64("{\"email\":\"" + email + "\"}") + ".";
    }

    private void SeedRevokedMicrosoft() =>
        _store.Data[CredentialKeys.OAuthTokens(AccountId)] = new OAuthTokenSet("revoked", "old", DateTimeOffset.UtcNow.AddMinutes(-1), OAuthProviders.Microsoft).Serialize();

    [Fact]
    public async Task Login_UsesMicrosoftScopesPkceScopeInExchange_AndReadsEmailFromIdToken()
    {
        var (client, browser) = NewClient();

        var result = await client.LoginAsync(ProxyEndpoint.Direct, "hint@example.test");

        var q = browser.Query;
        Assert.Equal("microsoft-client-id", q["client_id"]);
        Assert.Equal("select_account", q["prompt"]);
        Assert.Equal("hint@example.test", q["login_hint"]);
        Assert.Equal(
            "https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access openid email profile",
            q["scope"]);
        Assert.StartsWith("http://127.0.0.1:", q["redirect_uri"]);

        var form = Assert.Single(_oauth.TokenRequests);
        Assert.Equal("authorization_code", form["grant_type"]);
        Assert.Equal(q["scope"], form["scope"]);
        Assert.Equal(q["code_challenge"], Pkce.CreateChallenge(form["code_verifier"]));
        Assert.False(form.ContainsKey("client_secret"));
        Assert.Equal("user@example.test", result.Email);
        Assert.Equal(OAuthProviders.Microsoft, result.Tokens.Provider);
        Assert.Equal(0, _oauth.UserInfoRequests);
    }

    [Fact]
    public async Task Refresh_UsesMicrosoftEndpointAndScopes()
    {
        var (client, _) = NewClient();

        var result = await client.RefreshAsync("ms-refresh-1", ProxyEndpoint.Direct, default);

        Assert.Equal("ms-access-r", result.AccessToken);
        var form = Assert.Single(_oauth.TokenRequests);
        Assert.Equal("refresh_token", form["grant_type"]);
        Assert.Equal("ms-refresh-1", form["refresh_token"]);
        Assert.Equal("https://outlook.office.com/IMAP.AccessAsUser.All https://outlook.office.com/SMTP.Send offline_access", form["scope"]);
        Assert.DoesNotContain("openid", form["scope"]);
        Assert.DoesNotContain("profile", form["scope"]);
    }


    [Fact]
    public async Task TokenManager_UsesMicrosoftRefresher_AndPreservesProviderAcrossRotation()
    {
        var (client, _) = NewClient();
        _store.Data[CredentialKeys.OAuthTokens(AccountId)] = new OAuthTokenSet("ms-refresh-1", "expired", DateTimeOffset.UtcNow.AddMinutes(-1), OAuthProviders.Microsoft).Serialize();
        var tokens = new TokenManager(_store, provider => provider == OAuthProviders.Microsoft ? client : throw new InvalidOperationException("wrong provider"));

        var access = await tokens.GetAccessTokenAsync(AccountId, "user@example.test", ProxyEndpoint.Direct);

        Assert.Equal("ms-access-r", access);
        var saved = OAuthTokenSet.Deserialize(_store.Data[CredentialKeys.OAuthTokens(AccountId)]);
        Assert.Equal("ms-refresh-2", saved.RefreshToken);
        Assert.Equal(OAuthProviders.Microsoft, saved.Provider);
    }

    [Fact]
    public async Task RevokedRefresh_RequiresReauthorization_ThenSameEmailSavesNewTokens()
    {
        SeedRevokedMicrosoft();
        var (client, browser) = NewClient();
        var tokens = new TokenManager(_store, provider => provider == OAuthProviders.Microsoft ? client : throw new InvalidOperationException("wrong provider"));

        await Assert.ThrowsAsync<OAuthReauthorizationRequiredException>(
            () => tokens.GetAccessTokenAsync(AccountId, "user@example.test", ProxyEndpoint.Direct));

        var result = await AccountReauthorizer.ReauthorizeAsync(client, tokens, AccountId, "user@example.test", ProxyEndpoint.Direct);

        Assert.Equal("user@example.test", result.Email);
        Assert.Equal("user@example.test", browser.Query["login_hint"]);
        var saved = OAuthTokenSet.Deserialize(_store.Data[CredentialKeys.OAuthTokens(AccountId)]);
        Assert.Equal("ms-refresh-1", saved.RefreshToken);
        Assert.Equal(OAuthProviders.Microsoft, saved.Provider);
        Assert.Single(_store.Data);
    }

    [Fact]
    public async Task Reauthorize_DifferentMicrosoftAccount_RejectedAndNothingSaved()
    {
        SeedRevokedMicrosoft();
        var before = _store.Data[CredentialKeys.OAuthTokens(AccountId)];
        var (client, _) = NewClient(email: "other@example.test");

        var ex = await Assert.ThrowsAsync<OAuthAccountMismatchException>(() =>
            AccountReauthorizer.ReauthorizeAsync(client, new TokenManager(_store, client), AccountId, "user@example.test", ProxyEndpoint.Direct));

        Assert.Equal("user@example.test", ex.ExpectedEmail);
        Assert.Equal("other@example.test", ex.ActualEmail);
        Assert.Equal(before, _store.Data[CredentialKeys.OAuthTokens(AccountId)]);
        Assert.Single(_store.Data);
    }
}
