using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ProtocoloApp.Api.Features.OAuth;
using ProtocoloApp.Api.Shared.Data;
using ProtocoloApp.IntegrationTests.Auth;
using ProtocoloApp.IntegrationTests.Infra;

namespace ProtocoloApp.IntegrationTests.Mcp;

public sealed class OAuthFlowTests(ApiFactory factory) : IClassFixture<ApiFactory>
{
    private async Task<(HttpClient Client, string Email)> NewUserAsync()
    {
        var email = AuthApi.NewEmail();
        await factory.CreateUserAsync(email);
        return (factory.CreateNoRedirectClientWithOwnIp(), email);
    }

    [Fact]
    public async Task Metadata_documents_describe_the_server_and_the_resource()
    {
        using var client = factory.CreateClientWithOwnIp();

        using var server = JsonDocument.Parse(await client.GetStringAsync(new Uri("/.well-known/oauth-authorization-server", UriKind.Relative)));
        Assert.Equal("http://localhost", server.RootElement.GetProperty("issuer").GetString());
        Assert.Equal("http://localhost/oauth/token", server.RootElement.GetProperty("token_endpoint").GetString());
        Assert.Equal("http://localhost/oauth/register", server.RootElement.GetProperty("registration_endpoint").GetString());
        Assert.Equal("S256", Assert.Single(server.RootElement.GetProperty("code_challenge_methods_supported").EnumerateArray()).GetString());

        foreach (var path in new[] { "/.well-known/oauth-protected-resource", "/.well-known/oauth-protected-resource/mcp" })
        {
            using var resource = JsonDocument.Parse(await client.GetStringAsync(new Uri(path, UriKind.Relative)));
            Assert.Equal("http://localhost/mcp", resource.RootElement.GetProperty("resource").GetString());
            Assert.Equal("http://localhost", Assert.Single(resource.RootElement.GetProperty("authorization_servers").EnumerateArray()).GetString());
        }
    }

    [Fact]
    public async Task Mcp_without_a_token_is_401_pointing_at_the_resource_metadata()
    {
        using var client = factory.CreateClientWithOwnIp();

        var (status, _) = await McpTestApi.RpcAsync(client, null, "tools/list", null);

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/mcp", UriKind.Relative)) { Content = JsonContent.Create(new { jsonrpc = "2.0", id = 1, method = "tools/list" }) };
        using var response = await client.SendAsync(request);
        var challenge = response.Headers.WwwAuthenticate.ToString();
        Assert.Contains("resource_metadata=\"http://localhost/.well-known/oauth-protected-resource/mcp\"", challenge, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Full_flow_register_authorize_exchange_list_tools_and_refresh()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;

        var (clientId, code, verifier) = await McpTestApi.CodeAsync(client, email);
        var (access, refresh) = await McpTestApi.ExchangeAsync(client, clientId, code, verifier);

        var (status, message) = await McpTestApi.RpcAsync(client, access, "tools/list", null);
        Assert.Equal(HttpStatusCode.OK, status);
        var names = message!.Value.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        Assert.Contains("get_day", names);
        Assert.Contains("save_morning_checkin", names);

        var refreshed = await McpTestApi.TokenAsync(client, ("grant_type", "refresh_token"), ("client_id", clientId), ("refresh_token", refresh));
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        using var body = JsonDocument.Parse(await refreshed.Content.ReadAsStringAsync());
        var next = body.RootElement.GetProperty("refresh_token").GetString()!;
        Assert.NotEqual(refresh, next);

        // The connector's refresh token is not the app's: /api/auth/refresh refuses it.
        var appRefresh = await client.PostAsJsonAsync(new Uri("/api/auth/refresh", UriKind.Relative), new { refreshToken = next });
        Assert.Equal(HttpStatusCode.Unauthorized, appRefresh.StatusCode);
    }

    [Fact]
    public async Task App_token_does_not_open_mcp_and_connector_token_does_not_open_the_api()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var (clientId, code, verifier) = await McpTestApi.CodeAsync(client, email);
        var (access, _) = await McpTestApi.ExchangeAsync(client, clientId, code, verifier);

        using var appClient = await factory.CreateAuthenticatedClientAsync(email);
        var appToken = appClient.DefaultRequestHeaders.Authorization!.Parameter!;
        var (status, _) = await McpTestApi.RpcAsync(client, appToken, "tools/list", null);
        Assert.Equal(HttpStatusCode.Unauthorized, status);

        using var me = new HttpRequestMessage(HttpMethod.Get, new Uri("/api/auth/me", UriKind.Relative));
        me.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(me)).StatusCode);
    }

    [Fact]
    public async Task Register_refuses_a_redirect_uri_outside_the_allowed_list()
    {
        using var client = factory.CreateClientWithOwnIp();

        var response = await client.PostAsJsonAsync(
            new Uri("/oauth/register", UriKind.Relative),
            new Dictionary<string, object> { ["redirect_uris"] = new[] { "https://evil.example.com/callback" } });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_redirect_uri", await McpTestApi.ErrorOfAsync(response));
    }

    [Fact]
    public async Task Unknown_client_gets_an_error_page_and_no_redirect()
    {
        using var client = factory.CreateNoRedirectClientWithOwnIp();
        var (_, challenge) = McpTestApi.NewPkce();

        var response = await client.GetAsync(new Uri(McpTestApi.AuthorizeUrl("cliente-inexistente", challenge), UriKind.Relative));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
        Assert.Contains("não está registrado", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Wrong_password_shows_the_page_again_without_a_code()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var clientId = await McpTestApi.RegisterAsync(client);
        var (_, challenge) = McpTestApi.NewPkce();

        var response = await McpTestApi.SubmitAuthorizeAsync(client, clientId, challenge, email, "senha-errada-123");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("E-mail ou senha inválidos.", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Cancel_redirects_with_access_denied()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var clientId = await McpTestApi.RegisterAsync(client);
        var (_, challenge) = McpTestApi.NewPkce();

        var response = await McpTestApi.SubmitAuthorizeAsync(client, clientId, challenge, email, "", action: "deny");

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Contains("error=access_denied", response.Headers.Location!.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Post_without_the_antiforgery_token_is_refused()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var clientId = await McpTestApi.RegisterAsync(client);
        var (_, challenge) = McpTestApi.NewPkce();

        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = McpTestApi.Callback,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["email"] = email,
            ["password"] = ApiFactory.DefaultPassword,
            ["action"] = "allow",
        });
        var response = await client.PostAsync(new Uri("/oauth/authorize", UriKind.Relative), form);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Null(response.Headers.Location);
    }

    [Fact]
    public async Task Wrong_verifier_is_invalid_grant()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var (clientId, code, _) = await McpTestApi.CodeAsync(client, email);
        var (otherVerifier, _) = McpTestApi.NewPkce();

        var response = await McpTestApi.TokenAsync(
            client, ("grant_type", "authorization_code"), ("client_id", clientId), ("code", code), ("code_verifier", otherVerifier));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("invalid_grant", await McpTestApi.ErrorOfAsync(response));
    }

    [Fact]
    public async Task Replayed_code_is_refused_and_revokes_what_it_issued()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var (clientId, code, verifier) = await McpTestApi.CodeAsync(client, email);
        var (_, refresh) = await McpTestApi.ExchangeAsync(client, clientId, code, verifier);

        var replay = await McpTestApi.TokenAsync(
            client, ("grant_type", "authorization_code"), ("client_id", clientId), ("code", code), ("code_verifier", verifier));
        Assert.Equal("invalid_grant", await McpTestApi.ErrorOfAsync(replay));

        var refreshed = await McpTestApi.TokenAsync(client, ("grant_type", "refresh_token"), ("client_id", clientId), ("refresh_token", refresh));
        Assert.Equal("invalid_grant", await McpTestApi.ErrorOfAsync(refreshed));
    }

    [Fact]
    public async Task Disconnecting_lists_and_revokes_the_connection()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var (clientId, code, verifier) = await McpTestApi.CodeAsync(client, email);
        var (_, refresh) = await McpTestApi.ExchangeAsync(client, clientId, code, verifier);
        using var appClient = await factory.CreateAuthenticatedClientAsync(email);

        var list = await appClient.GetFromJsonAsync<List<ConnectionResponse>>(new Uri("/api/oauth/connections", UriKind.Relative));
        var connection = Assert.Single(list!);
        Assert.Equal("Claude", connection.ClientName);

        var deleted = await appClient.DeleteAsync(new Uri($"/api/oauth/connections/{connection.Id}", UriKind.Relative));
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
        Assert.Empty((await appClient.GetFromJsonAsync<List<ConnectionResponse>>(new Uri("/api/oauth/connections", UriKind.Relative)))!);

        var refreshed = await McpTestApi.TokenAsync(client, ("grant_type", "refresh_token"), ("client_id", clientId), ("refresh_token", refresh));
        Assert.Equal(HttpStatusCode.Unauthorized, refreshed.StatusCode);
        Assert.Equal("invalid_client", await McpTestApi.ErrorOfAsync(refreshed));
    }

    [Fact]
    public async Task Codes_and_tokens_are_stored_only_as_hashes()
    {
        var (client, email) = await NewUserAsync();
        using var owned = client;
        var (clientId, code, verifier) = await McpTestApi.CodeAsync(client, email);
        var (_, refresh) = await McpTestApi.ExchangeAsync(client, clientId, code, verifier);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.True(await db.OAuthAuthorizationCodes.AnyAsync(c => c.CodeHash == OAuthCrypto.Hash(code)));
        Assert.False(await db.OAuthAuthorizationCodes.AnyAsync(c => c.CodeHash == code));
        Assert.False(await db.RefreshTokens.AnyAsync(t => t.TokenHash == refresh));
    }

    [Fact]
    public async Task Connector_routes_are_404_when_disabled()
    {
        await using var disabled = factory.WithWebHostBuilder(b => b.UseSetting("Mcp:Enabled", "false"));
        using var client = disabled.CreateClient();

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri("/.well-known/oauth-authorization-server", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync(new Uri("/oauth/authorize", UriKind.Relative))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync(new Uri("/mcp", UriKind.Relative), null)).StatusCode);
    }
}
