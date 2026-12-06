using ProtocoloApp.Api.Features.Mcp;
using ProtocoloApp.Api.Features.OAuth;

namespace ProtocoloApp.UnitTests.Mcp;

public sealed class OAuthCryptoTests
{
    // RFC 7636, appendix B.
    private const string Verifier = "dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk";
    private const string Challenge = "E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM";

    [Fact]
    public void Pkce_matches_the_rfc_vector()
    {
        Assert.True(OAuthCrypto.VerifyPkce(Verifier, Challenge));
        Assert.True(OAuthCrypto.IsValidChallenge(Challenge));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("curto")]
    [InlineData("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXK")]
    [InlineData("dBjftJeZ4CVP-mB92K27uhbUJU1p1r_wW1gFWFOEjXk!")]
    public void Pkce_refuses_a_wrong_or_malformed_verifier(string? verifier) =>
        Assert.False(OAuthCrypto.VerifyPkce(verifier, Challenge));

    [Theory]
    [InlineData(null)]
    [InlineData("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-c")]
    [InlineData("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-c=")]
    [InlineData("E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw+cM")]
    public void Challenge_must_look_like_s256(string? challenge) =>
        Assert.False(OAuthCrypto.IsValidChallenge(challenge));

    [Fact]
    public void Random_tokens_are_long_and_distinct()
    {
        var a = OAuthCrypto.RandomToken();
        var b = OAuthCrypto.RandomToken();
        Assert.Equal(43, a.Length);
        Assert.NotEqual(a, b);
        Assert.Equal(64, OAuthCrypto.Hash(a).Length);
    }
}

public sealed class McpOptionsTests
{
    [Fact]
    public void Disabled_is_always_valid()
    {
        Assert.True(new McpOptions().IsValid());
    }

    [Theory]
    [InlineData("https://protocolo.example.com", true)]
    [InlineData("https://protocolo.example.com/", true)]
    [InlineData("http://localhost", true)]
    [InlineData("http://protocolo.example.com", false)]
    [InlineData("https://protocolo.example.com/app", false)]
    [InlineData("", false)]
    public void Enabled_needs_an_https_origin(string baseUrl, bool valid)
    {
        Assert.Equal(valid, new McpOptions { Enabled = true, PublicBaseUrl = baseUrl }.IsValid());
    }

    [Fact]
    public void Resource_and_metadata_urls_derive_from_the_origin()
    {
        var options = new McpOptions { Enabled = true, PublicBaseUrl = "https://protocolo.example.com/" };

        Assert.Equal("https://protocolo.example.com", options.Issuer);
        Assert.Equal("https://protocolo.example.com/mcp", options.ResourceUrl);
        Assert.Equal("https://protocolo.example.com/.well-known/oauth-protected-resource/mcp", options.ResourceMetadataUrl);
        Assert.Equal(McpOptions.DefaultRedirectUris, options.RedirectUris);
    }

    [Fact]
    public void Configured_redirect_uris_replace_the_defaults()
    {
        var options = new McpOptions { AllowedRedirectUris = ["https://cliente.example.com/cb"] };

        Assert.Equal(["https://cliente.example.com/cb"], options.RedirectUris);
    }
}
