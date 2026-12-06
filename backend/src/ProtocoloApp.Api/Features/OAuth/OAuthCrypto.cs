using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace ProtocoloApp.Api.Features.OAuth;

/// <summary>Random values, hashes and PKCE for the authorization server.</summary>
public static class OAuthCrypto
{
    /// <summary><paramref name="bytes"/> random bytes in base64url (no padding).</summary>
    public static string RandomToken(int bytes = 32) => WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(bytes));

    /// <summary>Uppercase hex SHA-256 (64 chars), as the refresh tokens: the values are random, so no salt is needed.</summary>
    public static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    /// <summary>
    /// PKCE S256 (RFC 7636): BASE64URL(SHA256(ASCII(verifier))) equals <paramref name="challenge"/>, compared in constant time.
    /// The verifier must be 43–128 characters of the unreserved set.
    /// </summary>
    public static bool VerifyPkce(string? verifier, string challenge)
    {
        ArgumentNullException.ThrowIfNull(challenge);

        if (verifier is null || verifier.Length is < 43 or > 128 || !verifier.All(IsUnreserved))
            return false;

        var computed = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(computed), Encoding.ASCII.GetBytes(challenge));
    }

    /// <summary>A code challenge as S256 produces it: 43 base64url characters.</summary>
    public static bool IsValidChallenge(string? challenge) =>
        challenge is { Length: 43 } && challenge.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool IsUnreserved(char c) => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' or '_' or '~';
}
