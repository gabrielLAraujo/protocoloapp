using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using ProtocoloApp.Api.Features.Auth;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.OAuth;

/// <summary>An app connected through OAuth (the Claude connector), as Configurações → Conexões lists it.</summary>
public sealed record ConnectionResponse(Guid Id, string ClientName, DateTimeOffset ConnectedAt, DateTimeOffset? LastUsedAt);

/// <summary>
/// <c>GET /api/oauth/connections</c> lists the clients with a live refresh token of the user; <c>DELETE
/// /api/oauth/connections/{id}</c> disconnects one: its families are revoked and the client can no longer exchange codes nor
/// refresh. Online only (not synced).
/// </summary>
public static class ConnectionEndpoints
{
    public static void MapOAuthConnections(this IEndpointRouteBuilder api)
    {
        ArgumentNullException.ThrowIfNull(api);

        var group = api.MapGroup("/oauth/connections").WithTags("Connections");
        group.MapGet("", ListAsync);
        group.MapDelete("/{id:guid}", DeleteAsync);
    }

    private static async Task<Ok<List<ConnectionResponse>>> ListAsync(
        ClaimsPrincipal principal, AppDbContext db, TimeProvider clock, CancellationToken ct)
    {
        var userId = principal.GetUserId();
        var now = clock.GetUtcNow();
        var clientIds = await db.RefreshTokens.AsNoTracking()
            .Where(t => t.UserId == userId && t.OAuthClientId != null && t.RevokedAt == null && t.ExpiresAt > now)
            .Select(t => t.OAuthClientId!.Value)
            .Distinct()
            .ToListAsync(ct);

        var connections = await db.OAuthClients.AsNoTracking()
            .Where(c => clientIds.Contains(c.Id) && c.RevokedAt == null)
            .OrderBy(c => c.CreatedAt)
            .Select(c => new ConnectionResponse(c.Id, c.ClientName, c.CreatedAt, c.LastUsedAt))
            .ToListAsync(ct);
        return TypedResults.Ok(connections);
    }

    private static async Task<Results<NoContent, NotFound>> DeleteAsync(
        Guid id, ClaimsPrincipal principal, AppDbContext db, TokenService tokens, TimeProvider clock, CancellationToken ct)
    {
        var userId = principal.GetUserId();
        // Only a client this user ever got tokens for is theirs to disconnect.
        var owned = await db.RefreshTokens.AsNoTracking().AnyAsync(t => t.UserId == userId && t.OAuthClientId == id, ct);
        if (!owned)
            return TypedResults.NotFound();

        await tokens.RevokeClientFamiliesAsync(id, userId, ct);
        var now = clock.GetUtcNow();
        await db.OAuthClients.Where(c => c.Id == id && c.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.RevokedAt, now), ct);
        return TypedResults.NoContent();
    }
}
