namespace ProtocoloApp.Api.Features.OAuth;

/// <summary>
/// An authorization code: single use, short-lived, bound to the client, the redirect URI and the PKCE challenge. Only the
/// SHA-256 of the code is stored. Server-only (not a sync entity).
/// </summary>
public sealed class OAuthAuthorizationCode
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);

    public Guid Id { get; set; }

    public string CodeHash { get; set; } = "";

    /// <summary>The <see cref="OAuthClient.Id"/> (not the public <c>client_id</c>).</summary>
    public Guid OAuthClientId { get; set; }

    public Guid UserId { get; set; }

    public string RedirectUri { get; set; } = "";

    /// <summary>BASE64URL(SHA256(code_verifier)), S256 only.</summary>
    public string CodeChallenge { get; set; } = "";

    public string Scope { get; set; } = "";

    /// <summary>The RFC 8707 <c>resource</c> the client asked for, if any.</summary>
    public string? Resource { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset ExpiresAt { get; set; }

    public DateTimeOffset? UsedAt { get; set; }

    /// <summary>The refresh-token family issued with this code: a replayed code revokes it.</summary>
    public Guid? RefreshFamilyId { get; set; }
}
