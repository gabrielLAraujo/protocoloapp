using System.Reflection;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using ProtocoloApp.Api.Features.Auth;
using ProtocoloApp.Api.Features.OAuth;

namespace ProtocoloApp.Api.Features.Mcp;

/// <summary>
/// Wires the Claude connector: options, the <see cref="Scheme"/> JWT scheme (audience = the resource URL, so app tokens and
/// connector tokens never open each other's routes), the policy, rate limits, the MCP server (stateless Streamable HTTP)
/// and the OAuth endpoints. Everything is registered always; with <see cref="McpOptions.Enabled"/> false the gate answers 404.
/// </summary>
public static class McpSetup
{
    public const string Scheme = "McpBearer";
    public const string Policy = "mcp";
    public const string RatePolicy = "mcp";
    public const int McpPermitsPerMinute = 120;
    public const int TokenPermitsPerMinute = 20;
    public const int RegisterPermitsPerHour = 10;

    public static IServiceCollection AddMcpConnector(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        var options = services.AddOptions<McpOptions>()
            .Bind(configuration.GetSection(McpOptions.Section))
            .Validate(
                o => o.IsValid(),
                "Mcp: PublicBaseUrl (https), AllowedRedirectUris, MaxDaysBack (1–365) or AccessTokenMinutes (5–1440) invalid.");
        if (!IsBuildTool())
            options.ValidateOnStart();

        services.AddAntiforgery(o =>
        {
            o.Cookie.Name = "protocoloapp_oauth_af";
            o.Cookie.Path = "/oauth";
            o.FormFieldName = "__af";
        });

        services.AddAuthentication().AddJwtBearer(Scheme);
        services.AddOptions<JwtBearerOptions>(Scheme)
            .Configure<IOptions<AuthOptions>, IOptions<McpOptions>>((jwt, auth, mcp) =>
            {
                jwt.MapInboundClaims = false;
                jwt.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidIssuer = auth.Value.Issuer,
                    ValidateAudience = true,
                    ValidAudience = mcp.Value.ResourceUrl,
                    ValidateLifetime = true,
                    ValidateIssuerSigningKey = true,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(auth.Value.SigningKey)),
                    ValidAlgorithms = [SecurityAlgorithms.HmacSha256],
                    ClockSkew = TimeSpan.FromSeconds(30),
                };
                jwt.Events = new JwtBearerEvents
                {
                    // MCP authorization: a 401 points at the protected resource metadata (RFC 9728).
                    OnChallenge = context =>
                    {
                        context.HandleResponse();
                        var header = $"Bearer resource_metadata=\"{mcp.Value.ResourceMetadataUrl}\"";
                        if (context.AuthenticateFailure is not null)
                            header += ", error=\"invalid_token\"";
                        context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                        context.Response.Headers.WWWAuthenticate = header;
                        return Task.CompletedTask;
                    },
                };
            });

        services.AddAuthorizationBuilder()
            .AddPolicy(Policy, policy => policy
                .AddAuthenticationSchemes(Scheme)
                .RequireAuthenticatedUser()
                .RequireAssertion(context => HasScope(context.User)));

        services.Configure<RateLimiterOptions>(o =>
        {
            o.AddPolicy(RatePolicy, http => FixedWindow(http, McpPermitsPerMinute, TimeSpan.FromMinutes(1)));
            o.AddPolicy(OAuthEndpoints.TokenPolicy, http => FixedWindow(http, TokenPermitsPerMinute, TimeSpan.FromMinutes(1)));
            o.AddPolicy(OAuthEndpoints.RegisterPolicy, http => FixedWindow(http, RegisterPermitsPerHour, TimeSpan.FromHours(1)));
        });

        services.AddMcpServer(o =>
            {
                o.ServerInfo = new Implementation { Name = "protocoloapp", Version = "1.0.0" };
                o.ServerInstructions = McpToolCatalog.Instructions;
                o.Handlers.ListToolsHandler = McpTools.ListAsync;
                o.Handlers.CallToolHandler = McpTools.CallAsync;
            })
            .WithHttpTransport(o => o.SessionMode = HttpServerSessionMode.Stateless);

        return services;
    }

    /// <summary>With the connector off, its routes answer 404 before anything else runs.</summary>
    public static IApplicationBuilder UseMcpConnectorGate(this IApplicationBuilder app)
    {
        ArgumentNullException.ThrowIfNull(app);

        return app.Use(async (context, next) =>
        {
            if (IsConnectorPath(context.Request.Path)
                && !context.RequestServices.GetRequiredService<IOptions<McpOptions>>().Value.Enabled)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            await next(context);
        });
    }

    public static void MapMcpConnector(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapOAuth();
        app.MapMcp("/mcp")
            .RequireAuthorization(Policy)
            .RequireRateLimiting(RatePolicy)
            .ExcludeFromDescription();
    }

    internal static bool IsConnectorPath(PathString path) =>
        path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/oauth", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/.well-known/oauth-authorization-server", StringComparison.OrdinalIgnoreCase)
        || path.StartsWithSegments("/.well-known/oauth-protected-resource", StringComparison.OrdinalIgnoreCase);

    private static bool HasScope(System.Security.Claims.ClaimsPrincipal user) =>
        user.FindFirst("scope")?.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(McpOptions.Scope, StringComparer.Ordinal) == true;

    private static RateLimitPartition<string> FixedWindow(HttpContext http, int permits, TimeSpan window) =>
        RateLimitPartition.GetFixedWindowLimiter(
            http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true,
            });

    private static bool IsBuildTool() =>
        Assembly.GetEntryAssembly()?.GetName().Name is "GetDocument.Insider" or "ef" or "dotnet-ef";
}
