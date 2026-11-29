using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Web;
using Kite.Core.Models;
using Kite.Core.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Kite.Management.Web;

public sealed record HeadlessAdminOptions(
    int Port = 0,
    string? UnixSocketPath = null,
    string? BearerToken = null,
    string? BasicAuthCredentials = null,
    string ListenHost = "127.0.0.1",
    bool EnableSessionCookie = true,
    int SessionCookieMaxAgeSeconds = 28_800,
    string SessionCookieName = "kite_admin_session")
{
    public static HeadlessAdminOptions FromConfig(AdminUiConfig cfg)
    {
        ArgumentNullException.ThrowIfNull(cfg);
        string? basic = !string.IsNullOrWhiteSpace(cfg.BasicAuthUsername) && cfg.BasicAuthPassword is not null
            ? $"{cfg.BasicAuthUsername}:{cfg.BasicAuthPassword}"
            : null;
        return new HeadlessAdminOptions(
            Port: cfg.Port,
            UnixSocketPath: cfg.UnixSocketPath,
            BearerToken: cfg.BearerToken,
            BasicAuthCredentials: basic,
            ListenHost: string.IsNullOrWhiteSpace(cfg.ListenHost) ? "127.0.0.1" : cfg.ListenHost.Trim(),
            EnableSessionCookie: cfg.EnableSessionCookie,
            SessionCookieMaxAgeSeconds: Math.Clamp(cfg.SessionCookieMaxAgeSeconds, 60, 2_592_000),
            SessionCookieName: string.IsNullOrWhiteSpace(cfg.SessionCookieName) ? "kite_admin_session" : cfg.SessionCookieName.Trim());
    }
}

/// <summary>
/// Opt-in headless web host for <see cref="KiteInMemoryHost"/> designed for Linux/macOS/Docker
/// deployments where WinForms/WebView2 is unavailable. Binds to loopback (or a configured IP / Unix domain socket),
/// supports HTTP Basic Auth, Bearer tokens, and browser login forms, and issues HMAC-SHA256 signed
/// <c>HttpOnly; SameSite=Strict</c> session cookies.
/// </summary>
public sealed class HeadlessAdminHost : IAsyncDisposable
{
    private readonly KiteInMemoryHost _inMemoryHost;
    private readonly HeadlessAdminOptions _options;
    private readonly byte[] _sessionHmacKey = RandomNumberGenerator.GetBytes(32);
    private readonly string _credentialsFingerprint;
    private WebApplication? _app;

    public HeadlessAdminHost(KiteHomeLayout layout, HeadlessAdminOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(layout);
        _inMemoryHost = new KiteInMemoryHost(layout);
        _options = options ?? new HeadlessAdminOptions();
        _credentialsFingerprint = Convert.ToHexString(SHA256.HashData(
            Encoding.UTF8.GetBytes($"{_options.BasicAuthCredentials ?? ""}|{_options.BearerToken ?? ""}")));
    }

    public int ListeningPort { get; private set; }
    public string ListenSummary { get; private set; } = string.Empty;

    private bool HasAuthConfigured =>
        !string.IsNullOrWhiteSpace(_options.BasicAuthCredentials) ||
        !string.IsNullOrWhiteSpace(_options.BearerToken);

    private string EffectiveCookieName =>
        string.IsNullOrWhiteSpace(_options.SessionCookieName) ? "kite_admin_session" : _options.SessionCookieName.Trim();

    private int EffectiveCookieMaxAge =>
        Math.Clamp(_options.SessionCookieMaxAgeSeconds, 60, 2_592_000);

    public async Task StartAsync(CancellationToken ct = default)
    {
        await _inMemoryHost.StartAsync(seedDefaults: true, ct).ConfigureAwait(false);

        WebApplicationBuilder builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            if (!string.IsNullOrWhiteSpace(_options.UnixSocketPath))
            {
                if (File.Exists(_options.UnixSocketPath))
                {
                    File.Delete(_options.UnixSocketPath);
                }
                kestrel.ListenUnixSocket(_options.UnixSocketPath);
            }
            else
            {
                int port = _options.Port > 0 ? _options.Port : 0;
                IPAddress ip = IPAddress.TryParse(_options.ListenHost, out IPAddress? parsed)
                    ? parsed
                    : IPAddress.Loopback;
                kestrel.Listen(ip, port);
            }
        });

        WebApplication app = builder.Build();
        app.Run(HandleRequestAsync);
        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;

        if (!string.IsNullOrWhiteSpace(_options.UnixSocketPath))
        {
            ListenSummary = $"unix:{_options.UnixSocketPath}";
        }
        else
        {
            string? addr = app.Urls.FirstOrDefault(u => u.StartsWith("http://", StringComparison.OrdinalIgnoreCase));
            if (addr is not null && Uri.TryCreate(addr, UriKind.Absolute, out Uri? uri))
            {
                ListeningPort = uri.Port;
                ListenSummary = addr;
            }
        }
    }

    private async Task HandleRequestAsync(HttpContext context)
    {
        string reqPath = context.Request.Path.Value ?? "/";

        if (reqPath.Equals("/__kite/admin/logout", StringComparison.OrdinalIgnoreCase))
        {
            ExpireSessionCookie(context);
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = "/";
            return;
        }

        if (reqPath.Equals("/__kite/admin/login", StringComparison.OrdinalIgnoreCase) &&
            HttpMethods.IsPost(context.Request.Method))
        {
            await HandleFormLoginAsync(context).ConfigureAwait(false);
            return;
        }

        if (HasAuthConfigured)
        {
            if (HasValidSessionCookie(context.Request))
            {
                // Already authenticated via HttpOnly session cookie
            }
            else if (HasValidAuthorizationHeader(context.Request))
            {
                if (_options.EnableSessionCookie)
                {
                    IssueSessionCookie(context);
                }
            }
            else
            {
                await WriteUnauthorizedChallengeAsync(context, errorMessage: null).ConfigureAwait(false);
                return;
            }
        }

        string pathAndQuery = reqPath + context.Request.QueryString.Value;
        using InMemoryUiResponse uiResp = await _inMemoryHost.SendAsync(
            context.Request.Method,
            pathAndQuery,
            context.Request.ContentLength > 0 ? context.Request.Body : null,
            context.Request.ContentType,
            context.RequestAborted).ConfigureAwait(false);

        context.Response.StatusCode = uiResp.StatusCode;
        context.Response.ContentType = uiResp.ContentType;
        foreach (var kvp in uiResp.Headers)
        {
            context.Response.Headers[kvp.Key] = kvp.Value;
        }

        uiResp.BodyStream.Position = 0;
        context.Response.ContentLength = uiResp.BodyStream.Length;
        await uiResp.BodyStream.CopySegmentsToAsync(context.Response.Body, context.RequestAborted).ConfigureAwait(false);
    }

    private async Task HandleFormLoginAsync(HttpContext context)
    {
        using var reader = new StreamReader(context.Request.Body, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, bufferSize: 1024, leaveOpen: true);
        string rawBody = await reader.ReadToEndAsync(context.RequestAborted).ConfigureAwait(false);
        var form = HttpUtility.ParseQueryString(rawBody);

        string username = form["username"] ?? string.Empty;
        string password = form["password"] ?? string.Empty;
        string token = form["token"] ?? string.Empty;
        string returnUrl = SanitizeReturnUrl(form["returnUrl"]);

        bool ok = false;
        if (!string.IsNullOrWhiteSpace(_options.BasicAuthCredentials) && !string.IsNullOrEmpty(username))
        {
            ok = FixedTimeEqualsUtf8($"{username}:{password}", _options.BasicAuthCredentials);
        }
        if (!ok && !string.IsNullOrWhiteSpace(_options.BearerToken) && !string.IsNullOrEmpty(token))
        {
            ok = FixedTimeEqualsUtf8(token.Trim(), _options.BearerToken);
        }

        if (!ok)
        {
            await WriteUnauthorizedChallengeAsync(context, errorMessage: "Invalid credentials.", suppressBasicDialog: true).ConfigureAwait(false);
            return;
        }

        IssueSessionCookie(context);
        context.Response.StatusCode = StatusCodes.Status303SeeOther;
        context.Response.Headers.Location = returnUrl;
    }

    private async Task WriteUnauthorizedChallengeAsync(HttpContext context, string? errorMessage, bool suppressBasicDialog = false)
    {
        bool hasBasic = !string.IsNullOrWhiteSpace(_options.BasicAuthCredentials);
        bool hasBearer = !string.IsNullOrWhiteSpace(_options.BearerToken);

        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
        context.Response.Headers.CacheControl = "no-store";

        if (!suppressBasicDialog)
        {
            if (hasBasic)
            {
                context.Response.Headers.WWWAuthenticate = "Basic realm=\"Kite Headless Admin\", charset=\"UTF-8\"";
            }
            else if (hasBearer)
            {
                context.Response.Headers.WWWAuthenticate = "Bearer realm=\"Kite Headless Admin\"";
            }
        }

        string accept = context.Request.Headers.Accept.ToString();
        bool wantsHtml = accept.Contains("text/html", StringComparison.OrdinalIgnoreCase) || !string.IsNullOrEmpty(errorMessage);
        if (!wantsHtml)
        {
            context.Response.ContentType = "text/plain; charset=utf-8";
            await context.Response.WriteAsync("Unauthorized", context.RequestAborted).ConfigureAwait(false);
            return;
        }

        string returnUrl = SanitizeReturnUrl((context.Request.Path.Value ?? "/") + context.Request.QueryString.Value);
        if (returnUrl.StartsWith("/__kite/admin/", StringComparison.OrdinalIgnoreCase))
        {
            returnUrl = "/";
        }

        string errBanner = string.IsNullOrEmpty(errorMessage)
            ? string.Empty
            : $"""<div style="background:rgba(147,0,10,0.3);border:1px solid rgba(255,180,171,0.4);color:#ffb4ab;padding:8px 12px;border-radius:6px;font-size:12px;margin-bottom:14px;">{WebUtility.HtmlEncode(errorMessage)}</div>""";

        string basicFields = hasBasic
            ? """
              <div style="margin-bottom:12px;">
                  <label style="display:block;font-size:11px;color:#b9cacb;margin-bottom:4px;">Username</label>
                  <input type="text" name="username" autocomplete="username" style="width:100%;box-sizing:border-box;background:#0e0e12;border:1px solid rgba(255,255,255,0.14);color:#e4e1e7;padding:8px 10px;border-radius:4px;font-family:monospace;" />
              </div>
              <div style="margin-bottom:14px;">
                  <label style="display:block;font-size:11px;color:#b9cacb;margin-bottom:4px;">Password</label>
                  <input type="password" name="password" autocomplete="current-password" style="width:100%;box-sizing:border-box;background:#0e0e12;border:1px solid rgba(255,255,255,0.14);color:#e4e1e7;padding:8px 10px;border-radius:4px;font-family:monospace;" />
              </div>
              """
            : string.Empty;

        string divider = (hasBasic && hasBearer)
            ? """<div style="text-align:center;color:#849495;font-size:10px;margin:8px 0 12px;text-transform:uppercase;letter-spacing:0.08em;">— or sign in with token —</div>"""
            : string.Empty;

        string tokenField = hasBearer
            ? """
              <div style="margin-bottom:14px;">
                  <label style="display:block;font-size:11px;color:#b9cacb;margin-bottom:4px;">Admin Bearer Token</label>
                  <input type="password" name="token" autocomplete="off" placeholder="Paste --admin-token secret" style="width:100%;box-sizing:border-box;background:#0e0e12;border:1px solid rgba(255,255,255,0.14);color:#e4e1e7;padding:8px 10px;border-radius:4px;font-family:monospace;" />
              </div>
              """
            : string.Empty;

        string html = $$"""
            <!DOCTYPE html>
            <html lang="en">
            <head>
                <meta charset="utf-8" />
                <meta name="viewport" content="width=device-width, initial-scale=1.0" />
                <title>Sign In — Kite Manager Studio</title>
            </head>
            <body style="margin:0;min-height:100vh;display:flex;align-items:center;justify-content:center;background:#0e0e12;color:#e4e1e7;font-family:Inter,system-ui,-apple-system,sans-serif;">
                <form method="post" action="/__kite/admin/login" style="width:100%;max-width:360px;background:#1b1b1f;border:1px solid rgba(255,255,255,0.1);border-radius:10px;padding:24px;box-shadow:0 16px 48px rgba(0,0,0,0.75);">
                    <div style="margin-bottom:16px;border-bottom:1px solid rgba(255,255,255,0.08);padding-bottom:12px;">
                        <div style="font-size:15px;font-weight:600;color:#e0fdff;">Kite Manager Studio v{{WebUtility.HtmlEncode(KiteInMemoryHost.AppVersion)}}</div>
                        <div style="font-size:11px;color:#b9cacb;font-family:monospace;margin-top:2px;">Headless Control Plane • HttpOnly Session Auth</div>
                    </div>
                    {{errBanner}}
                    <input type="hidden" name="returnUrl" value="{{WebUtility.HtmlEncode(returnUrl)}}" />
                    {{basicFields}}
                    {{divider}}
                    {{tokenField}}
                    <button type="submit" style="width:100%;background:#00f2fe;color:#002022;border:0;border-radius:5px;padding:9px 14px;font-weight:600;font-size:13px;cursor:pointer;">Sign In</button>
                </form>
            </body>
            </html>
            """;

        context.Response.ContentType = "text/html; charset=utf-8";
        await context.Response.WriteAsync(html, context.RequestAborted).ConfigureAwait(false);
    }

    private void IssueSessionCookie(HttpContext context)
    {
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        string sig = ComputeSessionHmac(nowUnix);
        string cookieValue = $"{nowUnix.ToString(CultureInfo.InvariantCulture)}.{sig}";
        string secureFlag = context.Request.IsHttps ? "; Secure" : string.Empty;
        context.Response.Headers.Append(
            "Set-Cookie",
            $"{EffectiveCookieName}={cookieValue}; Path=/; Max-Age={EffectiveCookieMaxAge.ToString(CultureInfo.InvariantCulture)}; HttpOnly; SameSite=Strict{secureFlag}");
    }

    private void ExpireSessionCookie(HttpContext context)
    {
        string secureFlag = context.Request.IsHttps ? "; Secure" : string.Empty;
        context.Response.Headers.Append(
            "Set-Cookie",
            $"{EffectiveCookieName}=; Path=/; Max-Age=0; Expires=Thu, 01 Jan 1970 00:00:00 GMT; HttpOnly; SameSite=Strict{secureFlag}");
    }

    private bool HasValidSessionCookie(HttpRequest request)
    {
        if (!_options.EnableSessionCookie)
        {
            return false;
        }

        if (!request.Cookies.TryGetValue(EffectiveCookieName, out string? rawCookie) || string.IsNullOrWhiteSpace(rawCookie))
        {
            return false;
        }

        int dotIdx = rawCookie.IndexOf('.');
        if (dotIdx <= 0 || dotIdx >= rawCookie.Length - 1)
        {
            return false;
        }

        if (!long.TryParse(rawCookie.AsSpan(0, dotIdx), NumberStyles.Integer, CultureInfo.InvariantCulture, out long issuedUnix))
        {
            return false;
        }

        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        if (issuedUnix > nowUnix + 60 || (nowUnix - issuedUnix) > EffectiveCookieMaxAge)
        {
            return false;
        }

        string presentedSig = rawCookie[(dotIdx + 1)..];
        string expectedSig = ComputeSessionHmac(issuedUnix);
        return FixedTimeEqualsUtf8(presentedSig, expectedSig);
    }

    private string ComputeSessionHmac(long issuedUnixSeconds)
    {
        byte[] data = Encoding.UTF8.GetBytes($"{issuedUnixSeconds.ToString(CultureInfo.InvariantCulture)}:{_credentialsFingerprint}");
        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(_sessionHmacKey, data, mac);
        return Convert.ToHexString(mac);
    }

    private bool HasValidAuthorizationHeader(HttpRequest request)
    {
        bool hasBearer = !string.IsNullOrWhiteSpace(_options.BearerToken);
        bool hasBasic = !string.IsNullOrWhiteSpace(_options.BasicAuthCredentials);
        if (!hasBearer && !hasBasic)
        {
            return true;
        }

        string authHeader = request.Headers.Authorization.ToString();
        if (string.IsNullOrWhiteSpace(authHeader))
        {
            return false;
        }

        if (hasBearer && authHeader.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            string presented = authHeader["Bearer ".Length..].Trim();
            if (FixedTimeEqualsUtf8(presented, _options.BearerToken!))
            {
                return true;
            }
        }

        if (hasBasic && authHeader.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
        {
            string encoded = authHeader["Basic ".Length..].Trim();
            try
            {
                string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                if (FixedTimeEqualsUtf8(decoded, _options.BasicAuthCredentials!))
                {
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    private static string SanitizeReturnUrl(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "/";
        }

        string trimmed = raw.Trim();
        return trimmed.StartsWith('/') && !trimmed.StartsWith("//", StringComparison.Ordinal)
            ? trimmed
            : "/";
    }

    private static bool FixedTimeEqualsUtf8(string a, string b)
    {
        byte[] ab = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ab.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ab, bb);
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is not null)
        {
            try { await _app.StopAsync().ConfigureAwait(false); } catch { }
            await _app.DisposeAsync().ConfigureAwait(false);
        }

        await _inMemoryHost.DisposeAsync().ConfigureAwait(false);
    }
}
