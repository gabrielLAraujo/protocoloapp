namespace ProtocoloApp.Api.Features.OAuth;

/// <summary>
/// A client registered through dynamic client registration (RFC 7591): always public (PKCE, no secret), with redirect URIs
/// from the allowed list. Server-only (not a sync entity).
/// </summary>
public sealed class OAuthClient
{
    public const int MaxNameLength = 100;

    public Guid Id { get; set; }

    /// <summary>The public <c>client_id</c>: 32 random bytes in base64url.</summary>
    public string ClientId { get; set; } = "";

    public string ClientName { get; set; } = "";

    public List<string> RedirectUris { get; set; } = [];

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The last token issued to the client (code exchange or refresh).</summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    /// <summary>Disconnected in the app: the client can no longer exchange codes nor refresh.</summary>
    public DateTimeOffset? RevokedAt { get; set; }
}
