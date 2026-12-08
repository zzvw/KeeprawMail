using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using KeeprawMail.Core.Networking;

namespace KeeprawMail.Core.Auth;

/// <summary>
/// 服务商无关的 OAuth 2.0 已安装应用登录：系统浏览器 + 本机回环地址 + PKCE S256。
/// Google 和 Microsoft 只提供端点、scope、身份提取方式等配置；浏览器回调、state 校验、
/// 授权码交换、刷新与错误处理都共用这一个实现。
/// </summary>
public class LoopbackOAuthClient : ITokenRefresher, IInteractiveOAuthLogin
{
    private readonly OAuthLoopbackOptions _options;
    private readonly Func<ProxyEndpoint, HttpClient> _httpClientFactory;
    private readonly IBrowserLauncher _browser;
    private readonly TimeProvider _time;

    public LoopbackOAuthClient(OAuthLoopbackOptions options, Func<ProxyEndpoint, HttpClient> httpClientFactory, IBrowserLauncher browser, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ClientId))
            throw new ArgumentException($"未配置 {options.ProviderDisplayName} OAuth Client ID。", nameof(options));
        _options = options;
        _httpClientFactory = httpClientFactory;
        _browser = browser;
        _time = time ?? TimeProvider.System;
    }

    internal Uri BuildAuthorizationUrl(string redirectUri, string state, string codeChallenge, string? loginHint)
    {
        var q = new List<KeyValuePair<string, string>>
        {
            new("client_id", _options.ClientId),
            new("redirect_uri", redirectUri),
            new("response_type", "code"),
            new("scope", _options.Scopes),
            new("state", state),
            new("code_challenge", codeChallenge),
            new("code_challenge_method", "S256"),
        };
        foreach (var kv in _options.ExtraAuthorizationParameters)
            q.Add(new(kv.Key, kv.Value));
        if (!string.IsNullOrWhiteSpace(loginHint))
            q.Add(new("login_hint", loginHint));

        var query = string.Join("&", q.Select(kv => $"{Uri.EscapeDataString(kv.Key)}={Uri.EscapeDataString(kv.Value)}"));
        return new Uri($"{_options.AuthorizationEndpoint}?{query}");
    }

    public async Task<OAuthLoginResult> LoginAsync(ProxyEndpoint proxy, string? loginHint = null, CancellationToken cancellationToken = default)
    {
        proxy.Validate();

        var verifier = Pkce.CreateVerifier();
        var challenge = Pkce.CreateChallenge(verifier);
        var state = Pkce.CreateState();

        var port = GetFreeLoopbackPort();
        // Microsoft 门户的注册值写作 http://localhost；URI 规范化后根路径就是 "/"，
        // MSAL / Google 桌面流程实际也都使用这种带斜杠的根路径。
        var redirectUri = $"http://{_options.LoopbackHost}:{port}/";

        using var listener = new HttpListener();
        listener.Prefixes.Add(redirectUri);
        listener.Start();

        using var timeoutCts = new CancellationTokenSource(_options.LoginTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, timeoutCts.Token);

        string code;
        try
        {
            _browser.Open(BuildAuthorizationUrl(redirectUri, state, challenge, loginHint));
            code = await WaitForCallbackAsync(listener, state, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new OAuthTimeoutException(_options.LoginTimeout);
        }
        finally
        {
            try { listener.Stop(); } catch (ObjectDisposedException) { }
        }

        var http = _httpClientFactory(proxy);
        var exchanged = await ExchangeCodeAsync(http, code, verifier, redirectUri, cancellationToken).ConfigureAwait(false);
        var email = _options.IdentityMode == OAuthIdentityMode.IdTokenClaims
            ? ReadEmailFromIdToken(exchanged.TokenResponse)
            : await GetEmailAsync(http, exchanged.Tokens.AccessToken!, cancellationToken).ConfigureAwait(false);
        return new OAuthLoginResult(email, exchanged.Tokens);
    }

    private static async Task<string> WaitForCallbackAsync(HttpListener listener, string expectedState, CancellationToken ct)
    {
        await using var reg = ct.Register(() => { try { listener.Stop(); } catch { } });

        while (true)
        {
            HttpListenerContext ctx;
            try
            {
                ctx = await listener.GetContextAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException or InvalidOperationException)
            {
                ct.ThrowIfCancellationRequested();
                throw new OAuthProtocolException("本地回调监听意外中断。", ex);
            }

            var req = ctx.Request;
            if (req.Url is null || req.Url.AbsolutePath != "/")
            {
                Respond(ctx, 404, "Not found");
                continue;
            }

            var qs = req.QueryString;
            var state = qs["state"];
            var error = qs["error"];
            var code = qs["code"];

            if (!Pkce.StateEquals(expectedState, state))
            {
                Respond(ctx, 400, "登录请求校验失败（state 不匹配），已忽略。请回到 Keepraw Mail。");
                continue;
            }

            if (!string.IsNullOrEmpty(error))
            {
                Respond(ctx, 200, error == "access_denied" ? "已取消授权，可以关闭此页面。" : "授权失败，可以关闭此页面并回到 Keepraw Mail 查看原因。");
                if (error == "access_denied")
                    throw new OAuthUserCancelledException();
                throw new OAuthAuthorizationException(error, qs["error_description"]);
            }

            if (string.IsNullOrEmpty(code))
            {
                Respond(ctx, 400, "回调缺少授权码。");
                throw new OAuthAuthorizationException("missing_code");
            }

            Respond(ctx, 200, "登录成功，可以关闭此页面并回到 Keepraw Mail。");
            return code;
        }
    }

    private static void Respond(HttpListenerContext ctx, int status, string message)
    {
        try
        {
            var html = $"<!doctype html><html><head><meta charset=\"utf-8\"><title>Keepraw Mail</title></head><body><h3>{WebUtility.HtmlEncode(message)}</h3></body></html>";
            var bytes = Encoding.UTF8.GetBytes(html);
            ctx.Response.StatusCode = status;
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ctx.Response.ContentLength64 = bytes.Length;
            ctx.Response.OutputStream.Write(bytes);
            ctx.Response.OutputStream.Close();
        }
        catch
        {
            // 浏览器提前关闭不影响登录结果
        }
    }

    private sealed record CodeExchange(OAuthTokenSet Tokens, JsonElement TokenResponse);

    private async Task<CodeExchange> ExchangeCodeAsync(HttpClient http, string code, string verifier, string redirectUri, CancellationToken ct)
    {
        var form = new Dictionary<string, string>
        {
            ["client_id"] = _options.ClientId,
            ["code"] = code,
            ["code_verifier"] = verifier,
            ["redirect_uri"] = redirectUri,
            ["grant_type"] = "authorization_code",
        };
        if (_options.IncludeScopesInTokenExchange)
            form["scope"] = _options.Scopes;
        AddSecret(form);

        using var root = await PostTokenAsync(http, form, ct).ConfigureAwait(false);
        var r = root.RootElement;
        var access = ReadRequired(r, "access_token");
        var refresh = r.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        if (string.IsNullOrEmpty(refresh))
            throw new OAuthProtocolException(_options.MissingRefreshTokenMessage);

        var tokens = new OAuthTokenSet(refresh, access, ComputeExpiry(r), _options.ProviderKey);
        return new CodeExchange(tokens, r.Clone());
    }

    public async Task<TokenRefreshResult> RefreshAsync(string refreshToken, ProxyEndpoint proxy, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrEmpty(refreshToken);
        proxy.Validate();

        var form = new Dictionary<string, string>
        {
            ["client_id"] = _options.ClientId,
            ["refresh_token"] = refreshToken,
            ["grant_type"] = "refresh_token",
        };
        if (_options.IncludeScopesInRefresh)
            form["scope"] = _options.RefreshScopes ?? _options.Scopes;
        AddSecret(form);

        var http = _httpClientFactory(proxy);
        using var doc = await PostTokenAsync(http, form, cancellationToken).ConfigureAwait(false);
        var r = doc.RootElement;
        var access = ReadRequired(r, "access_token");
        var rotated = r.TryGetProperty("refresh_token", out var rt) ? rt.GetString() : null;
        return new TokenRefreshResult(access, ComputeExpiry(r), string.IsNullOrEmpty(rotated) ? null : rotated);
    }

    private void AddSecret(Dictionary<string, string> form)
    {
        if (!string.IsNullOrEmpty(_options.ClientSecret))
            form["client_secret"] = _options.ClientSecret;
    }

    private DateTimeOffset ComputeExpiry(JsonElement r)
    {
        var expiresIn = r.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out var s) ? s : 3600;
        return _time.GetUtcNow().AddSeconds(expiresIn);
    }

    private async Task<JsonDocument> PostTokenAsync(HttpClient http, Dictionary<string, string> form, CancellationToken ct)
    {
        HttpResponseMessage resp;
        try
        {
            resp = await http.PostAsync(_options.TokenEndpoint, new FormUrlEncodedContent(form), ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new OAuthProtocolException($"无法连接 {_options.ProviderDisplayName} Token 服务：{ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new OAuthProtocolException($"连接 {_options.ProviderDisplayName} Token 服务超时。", ex);
        }

        using (resp)
        {
            var body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            JsonDocument? doc = null;
            try { doc = JsonDocument.Parse(body); } catch (JsonException) { }

            if (resp.IsSuccessStatusCode && doc is not null)
                return doc;

            string? error = null, desc = null;
            if (doc is not null)
            {
                if (doc.RootElement.TryGetProperty("error", out var e)) error = e.ValueKind == JsonValueKind.String ? e.GetString() : e.ToString();
                if (doc.RootElement.TryGetProperty("error_description", out var d)) desc = d.GetString();
                doc.Dispose();
            }

            if (error == "invalid_grant")
                throw new OAuthReauthorizationRequiredException(_options.ProviderDisplayName, desc);

            throw new OAuthAuthorizationException(error ?? $"http_{(int)resp.StatusCode}", desc);
        }
    }

    private async Task<string> GetEmailAsync(HttpClient http, string accessToken, CancellationToken ct)
    {
        if (_options.UserInfoEndpoint is null)
            throw new OAuthProtocolException($"{_options.ProviderDisplayName} 未配置 UserInfo 端点。");
        using var req = new HttpRequestMessage(HttpMethod.Get, _options.UserInfoEndpoint);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        HttpResponseMessage resp;
        try
        {
            resp = await http.SendAsync(req, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new OAuthProtocolException($"无法获取 {_options.ProviderDisplayName} 用户信息：{ex.Message}", ex);
        }

        using (resp)
        {
            if (!resp.IsSuccessStatusCode)
                throw new OAuthProtocolException($"获取 {_options.ProviderDisplayName} 用户信息失败（HTTP {(int)resp.StatusCode}）。");
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            var email = doc.RootElement.TryGetProperty("email", out var e) ? e.GetString() : null;
            if (string.IsNullOrWhiteSpace(email))
                throw new OAuthProtocolException($"{_options.ProviderDisplayName} 用户信息中没有邮箱地址（请确认已授予 email 权限）。");
            return email;
        }
    }

    private static string ReadEmailFromIdToken(JsonElement tokenResponse)
    {
        if (!tokenResponse.TryGetProperty("id_token", out var idElement) || idElement.GetString() is not { Length: > 0 } idToken)
            throw new OAuthProtocolException("Microsoft Token 响应缺少 id_token，无法确认登录邮箱。");

        var parts = idToken.Split('.');
        if (parts.Length < 2)
            throw new OAuthProtocolException("Microsoft 返回的 id_token 格式无法识别。");

        JsonDocument payload;
        try
        {
            payload = JsonDocument.Parse(DecodeBase64Url(parts[1]));
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            throw new OAuthProtocolException("Microsoft 返回的 id_token 无法解析。", ex);
        }

        using (payload)
        {
            foreach (var name in new[] { "email", "preferred_username", "upn" })
            {
                if (payload.RootElement.TryGetProperty(name, out var v) && v.GetString() is { Length: > 0 } value && value.Contains('@'))
                    return value;
            }
        }
        throw new OAuthProtocolException("Microsoft id_token 中没有邮箱地址。请确认应用允许 openid/email/profile 登录权限。");
    }

    private static byte[] DecodeBase64Url(string value)
    {
        var s = value.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + ((4 - s.Length % 4) % 4), '=');
        return Convert.FromBase64String(s);
    }

    private static string ReadRequired(JsonElement r, string name) =>
        r.TryGetProperty(name, out var v) && v.GetString() is { Length: > 0 } s
            ? s
            : throw new OAuthProtocolException($"Token 响应缺少 {name}。");

    private static int GetFreeLoopbackPort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        try { return ((IPEndPoint)l.LocalEndpoint).Port; }
        finally { l.Stop(); }
    }
}
