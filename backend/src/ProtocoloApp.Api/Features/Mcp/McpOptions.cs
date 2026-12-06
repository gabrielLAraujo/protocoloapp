namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>
/// The Claude connector (MCP server at <c>/mcp</c> and its OAuth authorization server). Off by default: with
/// <see cref="Enabled"/> false every route of the connector answers 404.
/// </summary>
public sealed class McpOptions
{
    public const string Section = "Mcp";

    /// <summary>The only scope: read the day and the cycle, write check-ins, marks, cardio and deviations.</summary>
    public const string Scope = "protocolo";

    /// <summary>Where Claude's hosted surfaces send the user back after the authorization page.</summary>
    public static readonly IReadOnlyList<string> DefaultRedirectUris =
    [
        "https://claude.ai/api/mcp/auth_callback",
        "https://claude.com/api/mcp/auth_callback",
    ];

    public bool Enabled { get; set; }

    /// <summary>The public origin of the app (<c>https://protocolo.frauchesgabriel.work</c>); required when enabled.</summary>
    public string PublicBaseUrl { get; set; } = "";

    /// <summary>Redirect URIs a client may register; null or empty uses <see cref="DefaultRedirectUris"/>.</summary>
    public string[]? AllowedRedirectUris { get; set; }

    /// <summary>How many days back the tools accept a date.</summary>
    public int MaxDaysBack { get; set; } = 35;

    /// <summary>Lifetime of the connector's access tokens.</summary>
    public int AccessTokenMinutes { get; set; } = 60;

    /// <summary>The issuer of the authorization server: <see cref="PublicBaseUrl"/> without a trailing slash.</summary>
    public string Issuer => PublicBaseUrl.TrimEnd('/');

    /// <summary>The protected resource (and the audience of its tokens): <c>{base}/mcp</c>.</summary>
    public string ResourceUrl => Issuer + "/mcp";

    /// <summary>The protected resource metadata document advertised in the 401 challenge.</summary>
    public string ResourceMetadataUrl => Issuer + "/.well-known/oauth-protected-resource/mcp";

    public IReadOnlyList<string> RedirectUris =>
        AllowedRedirectUris is { Length: > 0 } configured ? configured : DefaultRedirectUris;

    /// <summary>Whether the options are usable: always when disabled; when enabled, a valid base URL, redirect URIs and limits.</summary>
    public bool IsValid()
    {
        if (!Enabled)
            return true;

        return IsAllowedOrigin(PublicBaseUrl)
            && RedirectUris.All(u => Uri.TryCreate(u, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback))
            && MaxDaysBack is >= 1 and <= 365
            && AccessTokenMinutes is >= 5 and <= 1440;
    }

    // https, or http only on a loopback host (tests).
    private static bool IsAllowedOrigin(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri)
        && (uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback))
        && uri.AbsolutePath is "/" or ""
        && string.IsNullOrEmpty(uri.Query);
}
