using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using ProtocoloApp.Api.Shared.Data;

namespace ProtocoloApp.Api.Features.Auth;

/// <summary>Issues the short-lived access JWT and the rotating, hash-only refresh tokens.</summary>
public sealed class TokenService(AppDbContext db, IOptions<AuthOptions> options, TimeProvider clock)
{
    public static readonly TimeSpan AccessTokenLifetime = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan RefreshTokenLifetime = TimeSpan.FromDays(30);

    /// <summary>
    /// How long after a token was spent its owner may present it again (the response with the successor was lost: weak
    /// signal at the gym) as long as that successor was never used.
    /// </summary>
    public static readonly TimeSpan ReuseGrace = TimeSpan.FromSeconds(60);

    private const int RefreshTokenBytes = 32;

    public (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(AppUser user)
    {
        ArgumentNullException.ThrowIfNull(user);

        return CreateAccessToken(
            user,
            options.Value.Audience,
            AccessTokenLifetime,
            [new Claim(JwtRegisteredClaimNames.Email, user.Email ?? "")]);
    }

    /// <summary>
    /// An access token for another audience (the MCP connector: <c>aud</c> = its resource URL), with its own lifetime and extra
    /// claims (<c>scope</c>, <c>client_id</c>). Same issuer and key as the app's tokens; the audience keeps them apart.
    /// </summary>
    public (string Token, DateTimeOffset ExpiresAt) CreateAccessToken(
        AppUser user, string audience, TimeSpan lifetime, IEnumerable<Claim> extraClaims)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentException.ThrowIfNullOrEmpty(audience);
        ArgumentNullException.ThrowIfNull(extraClaims);

        var settings = options.Value;
        var now = clock.GetUtcNow();
        var expiresAt = now + lifetime;

        var descriptor = new SecurityTokenDescriptor
        {
            Subject = new ClaimsIdentity(
            [
                new Claim(JwtRegisteredClaimNames.Sub, user.Id.ToString()),
                new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString()),
                .. extraClaims,
            ]),
            Issuer = settings.Issuer,
            Audience = audience,
            NotBefore = now.UtcDateTime,
            Expires = expiresAt.UtcDateTime,
            SigningCredentials = new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes(settings.SigningKey)), SecurityAlgorithms.HmacSha256),
        };

        return (new JsonWebTokenHandler().CreateToken(descriptor), expiresAt);
    }

    /// <summary>Creates a refresh token (a new family when <paramref name="familyId"/> is null) and returns its raw value, shown only once.</summary>
    public async Task<string> IssueRefreshTokenAsync(Guid userId, Guid? familyId = null, CancellationToken cancellationToken = default) =>
        (await IssueAsync(userId, familyId ?? Guid.CreateVersion7(), null, cancellationToken)).Raw;

    /// <summary>Creates the first refresh token of a family issued to an OAuth client (the MCP connector).</summary>
    public async Task<string> IssueRefreshTokenAsync(Guid userId, Guid familyId, Guid oauthClientId, CancellationToken cancellationToken) =>
        (await IssueAsync(userId, familyId, oauthClientId, cancellationToken)).Raw;

    /// <summary>
    /// Spends <paramref name="rawToken"/> and issues the next one in its family. A token that was already spent is a reuse
    /// (leak or race): the whole family is revoked and the call fails, except within <see cref="ReuseGrace"/> of the spend
    /// while its successor was never used. Then the successor is revoked and the family rotates again, so at most one live
    /// refresh token exists per family at any time (two simultaneous refreshes both succeed, but only the later one's
    /// token stays alive; using the earlier one afterwards is a reuse).
    /// </summary>
    /// <exception cref="InvalidRefreshTokenException">Unknown, expired, revoked or reused token.</exception>
    public Task<(Guid UserId, string RefreshToken)> RotateAsync(string rawToken, CancellationToken cancellationToken = default) =>
        RotateCoreAsync(rawToken, null, cancellationToken);

    /// <summary>
    /// <see cref="RotateAsync"/> for a token of an OAuth client: the token must belong to a family issued to
    /// <paramref name="oauthClientId"/>. A token of another client (or of the app) fails without revoking anything.
    /// </summary>
    /// <exception cref="InvalidRefreshTokenException">Unknown, expired, revoked, reused or another client's token.</exception>
    public Task<(Guid UserId, string RefreshToken)> RotateForClientAsync(string rawToken, Guid oauthClientId, CancellationToken cancellationToken) =>
        RotateCoreAsync(rawToken, oauthClientId, cancellationToken);

    private async Task<(Guid UserId, string RefreshToken)> RotateCoreAsync(string rawToken, Guid? oauthClientId, CancellationToken cancellationToken)
    {
        var token = await FindAsync(rawToken, cancellationToken) ?? throw new InvalidRefreshTokenException();
        // The app's refresh and the connector's refresh never accept each other's tokens; nothing is revoked (no reuse here).
        if (token.OAuthClientId != oauthClientId)
            throw new InvalidRefreshTokenException();
        var now = clock.GetUtcNow();

        // Rotation and family revocation serialize on the family's advisory lock, so a token issued here can never
        // survive a concurrent revoke of its family.
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockFamilyAsync(token.FamilyId, cancellationToken);

        // Single conditional UPDATE: of two concurrent uses of the same token only one wins.
        var spent = await db.RefreshTokens
            .Where(t => t.Id == token.Id && t.RevokedAt == null && t.ExpiresAt > now)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);

        if (spent == 0)
        {
            // Read again under the lock: the copy above may predate the spend.
            var current = await db.RefreshTokens.AsNoTracking().SingleAsync(t => t.Id == token.Id, cancellationToken);
            if (await TryRevokeUnusedSuccessorAsync(current, now, cancellationToken))
            {
                var retried = await IssueSuccessorAsync(current, cancellationToken);
                await transaction.CommitAsync(cancellationToken);
                return (current.UserId, retried);
            }

            // The row was unrevoked when read, so 0 rows means someone spent or revoked it in between: that is a reuse
            // too. Only a plainly expired token fails without taking the family down.
            if (current.ExpiresAt > now)
                await RevokeFamilyRowsAsync(current.FamilyId, cancellationToken);

            await transaction.CommitAsync(cancellationToken);
            throw new InvalidRefreshTokenException();
        }

        var nextRaw = await IssueSuccessorAsync(token, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (token.UserId, nextRaw);
    }

    /// <summary>
    /// The grace for a lost response: <paramref name="token"/> was spent (not revoked: it has a successor) at most
    /// <see cref="ReuseGrace"/> ago, and its successor is still unused. Revokes that successor and returns true.
    /// </summary>
    private async Task<bool> TryRevokeUnusedSuccessorAsync(RefreshToken token, DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (token.ExpiresAt <= now || token.RevokedAt is not { } spentAt || token.ReplacedById is not { } successorId)
            return false;
        if (now - spentAt > ReuseGrace)
            return false;

        // Unused = never spent nor revoked. Conditional, under the family lock: nobody can use it meanwhile.
        var revoked = await db.RefreshTokens
            .Where(t => t.Id == successorId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);
        return revoked == 1;
    }

    /// <summary>Issues the next token of <paramref name="token"/>'s family and records it as its successor.</summary>
    private async Task<string> IssueSuccessorAsync(RefreshToken token, CancellationToken cancellationToken)
    {
        var (nextId, nextRaw) = await IssueAsync(token.UserId, token.FamilyId, token.OAuthClientId, cancellationToken);
        await db.RefreshTokens.Where(t => t.Id == token.Id)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.ReplacedById, nextId), cancellationToken);
        return nextRaw;
    }

    /// <summary>Logout: revokes the family of the token. Unknown tokens are ignored (idempotent, reveals nothing).</summary>
    public async Task RevokeFamilyAsync(string rawToken, CancellationToken cancellationToken = default)
    {
        var token = await FindAsync(rawToken, cancellationToken);
        if (token is null)
            return;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockFamilyAsync(token.FamilyId, cancellationToken);
        await RevokeFamilyRowsAsync(token.FamilyId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Revokes a whole family by its id (a replayed authorization code takes down what it issued). Idempotent.</summary>
    public async Task RevokeFamilyByIdAsync(Guid familyId, CancellationToken cancellationToken = default)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await LockFamilyAsync(familyId, cancellationToken);
        await RevokeFamilyRowsAsync(familyId, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>Revokes every live refresh token of <paramref name="userId"/> issued to an OAuth client ("Desconectar").</summary>
    public async Task RevokeClientFamiliesAsync(Guid oauthClientId, Guid userId, CancellationToken cancellationToken = default)
    {
        var now = clock.GetUtcNow();
        await db.RefreshTokens
            .Where(t => t.OAuthClientId == oauthClientId && t.UserId == userId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);
    }

    /// <summary>The OAuth client of a refresh token, or null (unknown token, or a token of the app).</summary>
    public async Task<Guid?> FindClientOfAsync(string rawToken, CancellationToken cancellationToken = default) =>
        (await FindAsync(rawToken, cancellationToken))?.OAuthClientId;

    private async Task<(Guid Id, string Raw)> IssueAsync(Guid userId, Guid familyId, Guid? oauthClientId, CancellationToken cancellationToken)
    {
        var raw = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(RefreshTokenBytes));
        var id = Guid.CreateVersion7();
        db.RefreshTokens.Add(new RefreshToken
        {
            Id = id,
            UserId = userId,
            FamilyId = familyId,
            OAuthClientId = oauthClientId,
            TokenHash = Hash(raw),
            ExpiresAt = clock.GetUtcNow() + RefreshTokenLifetime,
        });
        await db.SaveChangesAsync(cancellationToken);
        return (id, raw);
    }

    // Transaction-scoped: released on commit or rollback.
    private Task<int> LockFamilyAsync(Guid familyId, CancellationToken cancellationToken)
    {
        var key = familyId.ToString();
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtext({key}))", cancellationToken);
    }

    private async Task RevokeFamilyRowsAsync(Guid familyId, CancellationToken cancellationToken)
    {
        var now = clock.GetUtcNow();
        await db.RefreshTokens
            .Where(t => t.FamilyId == familyId && t.RevokedAt == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedAt, now), cancellationToken);
    }

    private Task<RefreshToken?> FindAsync(string rawToken, CancellationToken cancellationToken)
    {
        var hash = Hash(rawToken);
        return db.RefreshTokens.AsNoTracking().SingleOrDefaultAsync(t => t.TokenHash == hash, cancellationToken);
    }

    // Uppercase hex SHA-256 (64 chars): the token is random, so no salt is needed.
    private static string Hash(string rawToken) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(rawToken)));
}
