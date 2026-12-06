using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using ProtocoloApp.Api.Features.Auth;
using ProtocoloApp.Api.Features.Files;
using ProtocoloApp.Api.Features.Plans;
using ProtocoloApp.Api.Shared.Data;
using ProtocoloApp.IntegrationTests.Infra;
using ProtocoloApp.IntegrationTests.Plans;

namespace ProtocoloApp.IntegrationTests.Mcp;

/// <summary>Helpers for the connector tests: the OAuth dance, connector tokens and raw MCP JSON-RPC calls.</summary>
internal static partial class McpTestApi
{
    public const string Callback = "https://claude.ai/api/mcp/auth_callback";

    public const string ResourceUrl = ApiFactory.McpBaseUrl + "/mcp";

    /// <summary>A fictitious protocol with two meals, a compound, a supplement and daily cardio (no real data).</summary>
    public const string Protocol = """
        {"phaseName":"Fase teste","updateDate":"2099-12-31",
         "meals":[
           {"key":"m1","label":"Refeição 1","items":[{"food":"Arroz","grams":100,"alternatives":[]}]},
           {"key":"m2","label":"Refeição 2","items":[{"food":"Frango","grams":150,"alternatives":[]}]}],
         "items":[
           {"key":"item_a","category":"compound","name":"Composto A","doseText":"1 cápsula","timing":"any","schedule":{"type":"daily"}},
           {"key":"item_b","category":"supplement","name":"Suplemento B","doseText":"5 g","timing":"any","schedule":{"type":"daily"}}],
         "cardio":{"daily":true,"durationMin":30},
         "guidelines":[]}
        """;

    public static (string Verifier, string Challenge) NewPkce()
    {
        var verifier = WebEncoders.Base64UrlEncode(RandomNumberGenerator.GetBytes(32));
        var challenge = WebEncoders.Base64UrlEncode(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
        return (verifier, challenge);
    }

    public static async Task<string> RegisterAsync(HttpClient client, string redirectUri = Callback)
    {
        var response = await client.PostAsJsonAsync(
            new Uri("/oauth/register", UriKind.Relative),
            new Dictionary<string, object> { ["redirect_uris"] = new[] { redirectUri }, ["client_name"] = "Claude", ["token_endpoint_auth_method"] = "client_secret_post" });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("none", body.RootElement.GetProperty("token_endpoint_auth_method").GetString());
        return body.RootElement.GetProperty("client_id").GetString()!;
    }

    public static string AuthorizeUrl(string clientId, string challenge, string state = "estado-teste", string redirectUri = Callback) =>
        QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = clientId,
            ["redirect_uri"] = redirectUri,
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["state"] = state,
            ["scope"] = "protocolo",
            ["resource"] = ResourceUrl,
        });

    /// <summary>GET the page, then POST it with the credentials and the action; returns the POST response.</summary>
    public static async Task<HttpResponseMessage> SubmitAuthorizeAsync(
        HttpClient client, string clientId, string challenge, string email, string password, string action = "allow")
    {
        var page = await client.GetAsync(new Uri(AuthorizeUrl(clientId, challenge), UriKind.Relative));
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();

        var fields = HiddenField().Matches(html).ToDictionary(m => WebUtility.HtmlDecode(m.Groups[1].Value), m => WebUtility.HtmlDecode(m.Groups[2].Value));
        fields["email"] = email;
        fields["password"] = password;
        fields["action"] = action;
        using var form = new FormUrlEncodedContent(fields);
        return await client.PostAsync(new Uri("/oauth/authorize", UriKind.Relative), form);
    }

    /// <summary>The whole flow up to the code: register, authorize (allow). Returns the client id and the code.</summary>
    public static async Task<(string ClientId, string Code, string Verifier)> CodeAsync(HttpClient client, string email)
    {
        var clientId = await RegisterAsync(client);
        var (verifier, challenge) = NewPkce();
        var response = await SubmitAuthorizeAsync(client, clientId, challenge, email, ApiFactory.DefaultPassword);
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var location = response.Headers.Location!.ToString();
        Assert.StartsWith(Callback + "?", location, StringComparison.Ordinal);
        var query = QueryHelpers.ParseQuery(new Uri(location).Query);
        Assert.Equal("estado-teste", query["state"].ToString());
        return (clientId, query["code"].ToString(), verifier);
    }

    public static async Task<HttpResponseMessage> TokenAsync(HttpClient client, params (string Key, string Value)[] fields)
    {
        using var form = new FormUrlEncodedContent(fields.Select(f => new KeyValuePair<string, string>(f.Key, f.Value)));
        return await client.PostAsync(new Uri("/oauth/token", UriKind.Relative), form);
    }

    public static async Task<(string AccessToken, string RefreshToken)> ExchangeAsync(HttpClient client, string clientId, string code, string verifier)
    {
        var response = await TokenAsync(
            client,
            ("grant_type", "authorization_code"),
            ("client_id", clientId),
            ("code", code),
            ("redirect_uri", Callback),
            ("code_verifier", verifier));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("Bearer", body.RootElement.GetProperty("token_type").GetString());
        return (body.RootElement.GetProperty("access_token").GetString()!, body.RootElement.GetProperty("refresh_token").GetString()!);
    }

    public static async Task<string?> ErrorOfAsync(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return body.RootElement.TryGetProperty("error", out var error) ? error.GetString() : null;
    }

    /// <summary>A connector access token minted directly (the tool tests skip the OAuth dance).</summary>
    public static async Task<string> MintTokenAsync(ApiFactory factory, Guid userId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var tokens = scope.ServiceProvider.GetRequiredService<TokenService>();
        var user = (await users.FindByIdAsync(userId.ToString()))!;
        return tokens.CreateAccessToken(user, ResourceUrl, TimeSpan.FromMinutes(60), [new Claim("scope", "protocolo"), new Claim("client_id", "test-client")]).Token;
    }

    /// <summary>One JSON-RPC request to <c>/mcp</c>; the response may be plain JSON or a server-sent event.</summary>
    public static async Task<(HttpStatusCode Status, JsonElement? Message)> RpcAsync(HttpClient client, string? accessToken, string method, object? parameters)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri("/mcp", UriKind.Relative));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        if (accessToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        request.Content = JsonContent.Create(new Dictionary<string, object?>
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 1,
            ["method"] = method,
            ["params"] = parameters ?? new Dictionary<string, object>(),
        });

        using var response = await client.SendAsync(request);
        if (!response.IsSuccessStatusCode)
            return (response.StatusCode, null);

        var text = await response.Content.ReadAsStringAsync();
        var json = text.TrimStart().StartsWith('{')
            ? text
            : string.Join("\n", text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l["data:".Length..].Trim()));
        using var document = JsonDocument.Parse(json);
        return (response.StatusCode, document.RootElement.Clone());
    }

    /// <summary><c>tools/call</c>; returns the result object (with <c>isError</c>, <c>structuredContent</c>).</summary>
    public static async Task<JsonElement> CallToolAsync(HttpClient client, string accessToken, string name, object? arguments = null)
    {
        var (status, message) = await RpcAsync(client, accessToken, "tools/call", new Dictionary<string, object?>
        {
            ["name"] = name,
            ["arguments"] = arguments ?? new Dictionary<string, object?>(),
        });
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(message!.Value.TryGetProperty("result", out var result), message.Value.GetRawText());
        return result;
    }

    public static bool IsError(JsonElement result) =>
        result.TryGetProperty("isError", out var isError) && isError.ValueKind == JsonValueKind.True;

    public static JsonElement Structured(JsonElement result) => result.GetProperty("structuredContent");

    /// <summary>A user with the fictitious protocol active (activated today).</summary>
    public static async Task<PlanApi> UserWithProtocolAsync(ApiFactory factory)
    {
        var api = await PlanApi.CreateAsync(factory);
        var fileId = await api.CreateFileAsync(FileKind.ProtocolPdf);
        var created = await api.CreateDraftAsync(fileId, PlanKind.Protocol, Protocol);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        using var body = JsonDocument.Parse(await created.Content.ReadAsStringAsync());
        var id = body.RootElement.GetProperty("planVersionId").GetGuid();
        var activated = await api.ActivateAsync(id);
        Assert.Equal(HttpStatusCode.OK, activated.StatusCode);
        return api;
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]+)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenField();
}
