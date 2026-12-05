using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using ProtocoloApp.Api.Features.Auth;
using ProtocoloApp.Api.Features.Mcp;
using ProtocoloApp.Api.Shared.Data;
using ProtocoloApp.Api.Shared.Http;

namespace ProtocoloApp.Api.Features.OAuth;

/// <summary>
/// The OAuth 2.1 authorization server of the Claude connector, for one user: metadata (RFC 8414, RFC 9728), dynamic client
/// registration (RFC 7591, public clients only, redirect URIs from <see cref="McpOptions.RedirectUris"/>), the authorization
/// page (authorization code + PKCE S256), the token endpoint (code exchange and refresh with rotation) and revocation
/// (RFC 7009). Outside <c>/api</c> and out of the OpenAPI document. Nothing here logs codes, tokens, verifiers, e-mails or
/// passwords: only the grant type and the error code.
/// </summary>
public static class OAuthEndpoints
{
    public const string TokenPolicy = "oauth-token";
    public const string RegisterPolicy = "oauth-register";
    public const int MaxClients = 20;

    private const string AuthorizationCodeGrant = "authorization_code";
    private const string RefreshTokenGrant = "refresh_token";

    private static readonly TimeSpan StaleClientAge = TimeSpan.FromDays(30);
    private static readonly TimeSpan CodeRetention = TimeSpan.FromDays(1);

    public static void MapOAuth(this IEndpointRouteBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapGet("/.well-known/oauth-authorization-server", AuthorizationServerMetadata).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/.well-known/oauth-protected-resource", ProtectedResourceMetadata).AllowAnonymous().ExcludeFromDescription();
        app.MapGet("/.well-known/oauth-protected-resource/mcp", ProtectedResourceMetadata).AllowAnonymous().ExcludeFromDescription();
        app.MapPost("/oauth/register", RegisterAsync).AllowAnonymous().RequireRateLimiting(RegisterPolicy).ExcludeFromDescription();
        app.MapGet("/oauth/authorize", AuthorizeGetAsync).AllowAnonymous().ExcludeFromDescription();
        app.MapPost("/oauth/authorize", AuthorizePostAsync).AllowAnonymous().RequireRateLimiting(RateLimitSetup.AuthPolicy).ExcludeFromDescription();
        app.MapPost("/oauth/token", TokenAsync).AllowAnonymous().RequireRateLimiting(TokenPolicy).ExcludeFromDescription();
        app.MapPost("/oauth/revoke", RevokeAsync).AllowAnonymous().RequireRateLimiting(TokenPolicy).ExcludeFromDescription();
        app.MapGet(AuthorizePage.StylePath, () => Results.Text(AuthorizePage.Css, "text/css; charset=utf-8")).AllowAnonymous().ExcludeFromDescription();
    }

    private static IResult AuthorizationServerMetadata(IOptions<McpOptions> options)
    {
        var o = options.Value;
        return Results.Json(new Dictionary<string, object>
        {
            ["issuer"] = o.Issuer,
            ["authorization_endpoint"] = o.Issuer + "/oauth/authorize",
            ["token_endpoint"] = o.Issuer + "/oauth/token",
            ["registration_endpoint"] = o.Issuer + "/oauth/register",
            ["revocation_endpoint"] = o.Issuer + "/oauth/revoke",
            ["response_types_supported"] = new[] { "code" },
            ["grant_types_supported"] = new[] { AuthorizationCodeGrant, RefreshTokenGrant },
            ["code_challenge_methods_supported"] = new[] { "S256" },
            ["token_endpoint_auth_methods_supported"] = new[] { "none" },
            ["revocation_endpoint_auth_methods_supported"] = new[] { "none" },
            ["scopes_supported"] = new[] { McpOptions.Scope },
        });
    }

    private static IResult ProtectedResourceMetadata(IOptions<McpOptions> options)
    {
        var o = options.Value;
        return Results.Json(new Dictionary<string, object>
        {
            ["resource"] = o.ResourceUrl,
            ["authorization_servers"] = new[] { o.Issuer },
            ["scopes_supported"] = new[] { McpOptions.Scope },
            ["bearer_methods_supported"] = new[] { "header" },
            ["resource_name"] = "ProtocoloApp",
        });
    }

    private static async Task<IResult> RegisterAsync(HttpContext http, AppDbContext db, IOptions<McpOptions> options, TimeProvider clock, CancellationToken ct)
    {
        JsonDocument document;
        try
        {
            document = await JsonDocument.ParseAsync(http.Request.Body, cancellationToken: ct);
        }
        catch (JsonException)
        {
            return OAuthError("invalid_client_metadata", "Corpo JSON inválido.");
        }

        using (document)
        {
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("redirect_uris", out var uris)
                || uris.ValueKind != JsonValueKind.Array
                || uris.GetArrayLength() == 0)
                return OAuthError("invalid_redirect_uri", "Informe redirect_uris.");

            var allowed = options.Value.RedirectUris;
            var redirectUris = new List<string>();
            foreach (var uri in uris.EnumerateArray())
            {
                var value = uri.ValueKind == JsonValueKind.String ? uri.GetString() : null;
                if (value is null || !allowed.Contains(value, StringComparer.Ordinal))
                    return OAuthError("invalid_redirect_uri", "Endereço de retorno não permitido.");
                if (!redirectUris.Contains(value, StringComparer.Ordinal))
                    redirectUris.Add(value);
            }

            var name = root.TryGetProperty("client_name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()?.Trim() : null;
            if (string.IsNullOrEmpty(name))
                name = "Cliente MCP";
            if (name.Length > OAuthClient.MaxNameLength)
                name = name[..OAuthClient.MaxNameLength];

            var now = clock.GetUtcNow();
            if (await db.OAuthClients.CountAsync(c => c.RevokedAt == null, ct) >= MaxClients)
            {
                // Clients nobody used for a month (their refresh tokens have expired) and disconnected ones make room.
                var cutoff = now - StaleClientAge;
                await db.OAuthClients.Where(c => c.RevokedAt != null || (c.LastUsedAt ?? c.CreatedAt) < cutoff).ExecuteDeleteAsync(ct);
                if (await db.OAuthClients.CountAsync(c => c.RevokedAt == null, ct) >= MaxClients)
                    return OAuthError("invalid_client_metadata", "Limite de apps conectados atingido. Desconecte algum em Configurações → Conexões.");
            }

            // RFC 7591 lets the server replace requested metadata: every client is public (PKCE, no secret).
            var client = new OAuthClient
            {
                Id = Guid.CreateVersion7(),
                ClientId = OAuthCrypto.RandomToken(),
                ClientName = name,
                RedirectUris = redirectUris,
                CreatedAt = now,
            };
            db.OAuthClients.Add(client);
            await db.SaveChangesAsync(ct);

            return Results.Json(
                new Dictionary<string, object>
                {
                    ["client_id"] = client.ClientId,
                    ["client_id_issued_at"] = now.ToUnixTimeSeconds(),
                    ["client_name"] = client.ClientName,
                    ["redirect_uris"] = client.RedirectUris,
                    ["grant_types"] = new[] { AuthorizationCodeGrant, RefreshTokenGrant },
                    ["response_types"] = new[] { "code" },
                    ["token_endpoint_auth_method"] = "none",
                    ["scope"] = McpOptions.Scope,
                },
                statusCode: StatusCodes.Status201Created);
        }
    }

    private static async Task<IResult> AuthorizeGetAsync(
        HttpContext http, AppDbContext db, IOptions<McpOptions> options, IAntiforgery antiforgery, CancellationToken ct)
    {
        var request = AuthorizeRequest.From(key => http.Request.Query[key].ToString());
        var check = await CheckAsync(http, request, db, options.Value, ct);
        if (check.Result is not null)
            return check.Result;

        return AuthorizePage.Form(http, antiforgery, request, check.RedirectUri!, check.Client!.ClientName, null);
    }

    private static async Task<IResult> AuthorizePostAsync(
        HttpContext http,
        AppDbContext db,
        IOptions<McpOptions> options,
        IAntiforgery antiforgery,
        CredentialChecker credentials,
        TimeProvider clock,
        CancellationToken ct)
    {
        if (!http.Request.HasFormContentType)
            return AuthorizePage.Error(http, "Pedido inválido.");

        try
        {
            await antiforgery.ValidateRequestAsync(http);
        }
        catch (AntiforgeryValidationException)
        {
            return AuthorizePage.Error(http, "A página expirou.");
        }

        var form = await http.Request.ReadFormAsync(ct);
        var request = AuthorizeRequest.From(key => form[key].ToString());
        var check = await CheckAsync(http, request, db, options.Value, ct);
        if (check.Result is not null)
            return check.Result;
        var client = check.Client!;
        var redirectUri = check.RedirectUri!;

        if (!string.Equals(form["action"].ToString(), "allow", StringComparison.Ordinal))
            return RedirectWithError(redirectUri, "access_denied", "O acesso foi negado.", request.State);

        var email = form["email"].ToString().Trim();
        var password = form["password"].ToString();
        if (email.Length == 0 || password.Length == 0)
            return AuthorizePage.Form(http, antiforgery, request, redirectUri, client.ClientName, "Informe e-mail e senha.");

        var user = await credentials.CheckAsync(email, password);
        if (user is null)
            return AuthorizePage.Form(http, antiforgery, request, redirectUri, client.ClientName, "E-mail ou senha inválidos.");

        var now = clock.GetUtcNow();
        var cutoff = now - CodeRetention;
        await db.OAuthAuthorizationCodes.Where(c => c.ExpiresAt < cutoff).ExecuteDeleteAsync(ct);

        var code = OAuthCrypto.RandomToken();
        db.OAuthAuthorizationCodes.Add(new OAuthAuthorizationCode
        {
            Id = Guid.CreateVersion7(),
            CodeHash = OAuthCrypto.Hash(code),
            OAuthClientId = client.Id,
            UserId = user.Id,
            RedirectUri = redirectUri,
            CodeChallenge = request.CodeChallenge!,
            Scope = McpOptions.Scope,
            Resource = request.Resource,
            CreatedAt = now,
            ExpiresAt = now + OAuthAuthorizationCode.Lifetime,
        });
        await db.SaveChangesAsync(ct);

        var query = new Dictionary<string, string?> { ["code"] = code };
        if (request.State is not null)
            query["state"] = request.State;
        return Results.Redirect(QueryHelpers.AddQueryString(redirectUri, query));
    }

    /// <summary>
    /// The checks shared by the GET and the POST. A bad client or redirect URI is an error page (never a redirect to an
    /// unverified address); the other errors go back to the client with <c>error=</c>.
    /// </summary>
    private static async Task<AuthorizeCheck> CheckAsync(
        HttpContext http, AuthorizeRequest request, AppDbContext db, McpOptions options, CancellationToken ct)
    {
        var client = request.ClientId is null
            ? null
            : await db.OAuthClients.AsNoTracking().SingleOrDefaultAsync(c => c.ClientId == request.ClientId && c.RevokedAt == null, ct);
        if (client is null)
            return new AuthorizeCheck(AuthorizePage.Error(http, "O app que pediu acesso não está registrado."), null, null);

        var redirectUri = request.RedirectUri ?? (client.RedirectUris.Count == 1 ? client.RedirectUris[0] : null);
        if (redirectUri is null || !client.RedirectUris.Contains(redirectUri, StringComparer.Ordinal))
            return new AuthorizeCheck(AuthorizePage.Error(http, "O endereço de retorno não confere com o registro do app."), null, null);

        if (!string.Equals(request.ResponseType, "code", StringComparison.Ordinal))
            return new AuthorizeCheck(RedirectWithError(redirectUri, "unsupported_response_type", "Só response_type=code.", request.State), null, null);

        if (!string.Equals(request.CodeChallengeMethod, "S256", StringComparison.Ordinal) || !OAuthCrypto.IsValidChallenge(request.CodeChallenge))
            return new AuthorizeCheck(RedirectWithError(redirectUri, "invalid_request", "PKCE com S256 é obrigatório.", request.State), null, null);

        if (request.Resource is not null && !string.Equals(request.Resource.TrimEnd('/'), options.ResourceUrl, StringComparison.Ordinal))
            return new AuthorizeCheck(RedirectWithError(redirectUri, "invalid_target", "Recurso desconhecido.", request.State), null, null);

        return new AuthorizeCheck(null, client, redirectUri);
    }

    private static async Task<IResult> TokenAsync(
        HttpContext http,
        AppDbContext db,
        TokenService tokens,
        UserManager<AppUser> users,
        IOptions<McpOptions> options,
        TimeProvider clock,
        ILoggerFactory loggers,
        CancellationToken ct)
    {
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers.Pragma = "no-cache";
        var logger = loggers.CreateLogger(typeof(OAuthEndpoints));

        if (!http.Request.HasFormContentType)
            return OAuthError("invalid_request", "Use application/x-www-form-urlencoded.");

        var form = await http.Request.ReadFormAsync(ct);
        var grant = form["grant_type"].ToString();
        var client = await FindClientAsync(db, ClientIdOf(http, form), ct);
        if (client is null)
        {
            logger.LogInformation("OAuth token refused: {Error}.", "invalid_client");
            return OAuthError("invalid_client", "Cliente desconhecido ou desconectado.", StatusCodes.Status401Unauthorized);
        }

        var now = clock.GetUtcNow();
        IResult result;
        string outcome;
        switch (grant)
        {
            case AuthorizationCodeGrant:
                (result, outcome) = await ExchangeCodeAsync(form, client, db, tokens, users, options.Value, now, ct);
                break;
            case RefreshTokenGrant:
                (result, outcome) = await RefreshAsync(form, client, db, tokens, users, options.Value, now, ct);
                break;
            default:
                (result, outcome) = (OAuthError("unsupported_grant_type", "Grant não suportado."), "unsupported_grant_type");
                break;
        }

        logger.LogInformation("OAuth token: {Grant} -> {Outcome}.", grant.Length > 32 ? "other" : grant, outcome);
        return result;
    }

    private static async Task<(IResult Result, string Outcome)> ExchangeCodeAsync(
        IFormCollection form, OAuthClient client, AppDbContext db, TokenService tokens, UserManager<AppUser> users, McpOptions options,
        DateTimeOffset now, CancellationToken ct)
    {
        var code = form["code"].ToString();
        if (code.Length == 0)
            return (OAuthError("invalid_request", "Informe o código."), "invalid_request");

        var hash = OAuthCrypto.Hash(code);
        var row = await db.OAuthAuthorizationCodes.AsNoTracking().SingleOrDefaultAsync(c => c.CodeHash == hash, ct);
        if (row is null || row.OAuthClientId != client.Id)
            return (InvalidGrant(), "invalid_grant");

        if (row.UsedAt is not null)
        {
            // A replayed code: whatever it issued is taken down too (RFC 6749 section 4.1.2).
            if (row.RefreshFamilyId is { } issued)
                await tokens.RevokeFamilyByIdAsync(issued, ct);
            return (InvalidGrant(), "code_reused");
        }

        var redirectUri = form["redirect_uri"].ToString();
        if (row.ExpiresAt <= now
            || (redirectUri.Length > 0 && !string.Equals(redirectUri, row.RedirectUri, StringComparison.Ordinal))
            || !OAuthCrypto.VerifyPkce(form["code_verifier"].ToString(), row.CodeChallenge))
            return (InvalidGrant(), "invalid_grant");

        // Single conditional UPDATE: of two concurrent exchanges of the same code only one wins.
        var familyId = Guid.CreateVersion7();
        var spent = await db.OAuthAuthorizationCodes
            .Where(c => c.Id == row.Id && c.UsedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.UsedAt, now).SetProperty(c => c.RefreshFamilyId, familyId), ct);
        if (spent == 0)
            return (InvalidGrant(), "code_reused");

        var user = await users.FindByIdAsync(row.UserId.ToString());
        if (user is null)
            return (InvalidGrant(), "invalid_grant");

        var refreshToken = await tokens.IssueRefreshTokenAsync(user.Id, familyId, client.Id, ct);
        await TouchAsync(db, client.Id, now, ct);
        return (TokenResponse(tokens, user, client, refreshToken, options), "issued");
    }

    private static async Task<(IResult Result, string Outcome)> RefreshAsync(
        IFormCollection form, OAuthClient client, AppDbContext db, TokenService tokens, UserManager<AppUser> users, McpOptions options,
        DateTimeOffset now, CancellationToken ct)
    {
        var raw = form["refresh_token"].ToString();
        if (raw.Length == 0)
            return (OAuthError("invalid_request", "Informe o refresh_token."), "invalid_request");

        try
        {
            var (userId, refreshToken) = await tokens.RotateForClientAsync(raw, client.Id, ct);
            var user = await users.FindByIdAsync(userId.ToString());
            if (user is null)
                return (InvalidGrant(), "invalid_grant");

            await TouchAsync(db, client.Id, now, ct);
            return (TokenResponse(tokens, user, client, refreshToken, options), "refreshed");
        }
        catch (InvalidRefreshTokenException)
        {
            return (InvalidGrant(), "invalid_grant");
        }
    }

    private static async Task<IResult> RevokeAsync(HttpContext http, AppDbContext db, TokenService tokens, CancellationToken ct)
    {
        if (!http.Request.HasFormContentType)
            return OAuthError("invalid_request", "Use application/x-www-form-urlencoded.");

        var form = await http.Request.ReadFormAsync(ct);
        var raw = form["token"].ToString();
        var client = await FindClientAsync(db, ClientIdOf(http, form), ct);
        // RFC 7009: an unknown token (or one of another client) is answered like a revoked one.
        if (client is not null && raw.Length > 0 && await tokens.FindClientOfAsync(raw, ct) == client.Id)
            await tokens.RevokeFamilyAsync(raw, ct);
        return Results.Ok();
    }

    private static IResult TokenResponse(TokenService tokens, AppUser user, OAuthClient client, string refreshToken, McpOptions options)
    {
        var lifetime = TimeSpan.FromMinutes(options.AccessTokenMinutes);
        var (accessToken, _) = tokens.CreateAccessToken(
            user,
            options.ResourceUrl,
            lifetime,
            [new Claim("scope", McpOptions.Scope), new Claim("client_id", client.ClientId)]);
        return Results.Json(new Dictionary<string, object>
        {
            ["access_token"] = accessToken,
            ["token_type"] = "Bearer",
            ["expires_in"] = (int)lifetime.TotalSeconds,
            ["refresh_token"] = refreshToken,
            ["scope"] = McpOptions.Scope,
        });
    }

    private static Task<OAuthClient?> FindClientAsync(AppDbContext db, string? clientId, CancellationToken ct) =>
        string.IsNullOrEmpty(clientId)
            ? Task.FromResult<OAuthClient?>(null)
            : db.OAuthClients.AsNoTracking().SingleOrDefaultAsync(c => c.ClientId == clientId && c.RevokedAt == null, ct);

    /// <summary>The <c>client_id</c> of the body, or the user part of HTTP Basic (a client may authenticate that way).</summary>
    private static string? ClientIdOf(HttpContext http, IFormCollection form)
    {
        var fromForm = form["client_id"].ToString();
        if (fromForm.Length > 0)
            return fromForm;

        if (!AuthenticationHeaderValue.TryParse(http.Request.Headers.Authorization, out var header)
            || !string.Equals(header.Scheme, "Basic", StringComparison.OrdinalIgnoreCase)
            || header.Parameter is null)
            return null;

        try
        {
            var decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header.Parameter));
            var colon = decoded.IndexOf(':', StringComparison.Ordinal);
            return Uri.UnescapeDataString(colon < 0 ? decoded : decoded[..colon]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static Task<int> TouchAsync(AppDbContext db, Guid clientId, DateTimeOffset now, CancellationToken ct) =>
        db.OAuthClients.Where(c => c.Id == clientId).ExecuteUpdateAsync(s => s.SetProperty(c => c.LastUsedAt, now), ct);

    private static IResult RedirectWithError(string redirectUri, string error, string description, string? state)
    {
        var query = new Dictionary<string, string?> { ["error"] = error, ["error_description"] = description };
        if (state is not null)
            query["state"] = state;
        return Results.Redirect(QueryHelpers.AddQueryString(redirectUri, query));
    }

    private static IResult InvalidGrant() => OAuthError("invalid_grant", "Código ou refresh token inválido, expirado ou já usado.");

    private static IResult OAuthError(string error, string description, int statusCode = StatusCodes.Status400BadRequest) =>
        Results.Json(new Dictionary<string, string> { ["error"] = error, ["error_description"] = description }, statusCode: statusCode);

    private sealed record AuthorizeCheck(IResult? Result, OAuthClient? Client, string? RedirectUri);
}
