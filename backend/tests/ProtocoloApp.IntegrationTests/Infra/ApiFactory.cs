using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using ProtocoloApp.Api.Features.Auth;
using ProtocoloApp.Api.Features.Integrations.Hevy;
using ProtocoloApp.Api.Features.Plans.Extraction;
using ProtocoloApp.Api.Features.Push;
using ProtocoloApp.Api.Shared.Data;
using ProtocoloApp.Api.Shared.Storage;

namespace ProtocoloApp.IntegrationTests.Infra;

/// <summary>
/// The whole API against a database of its own in the shared Postgres (<see cref="PostgresServer"/>). Each test class gets
/// its own factory (<c>IClassFixture</c>), so classes run in parallel; inside a class, each test creates its own data, so
/// nobody cleans up.
/// </summary>
/// <remarks>
/// The auth endpoints are rate limited per client IP (5 per minute), and the limiter lives as long as the factory. Clients
/// from <see cref="CreateClientWithOwnIp"/> send a distinct <c>X-Forwarded-For</c> (the API trusts it, like behind the real
/// proxy), so each test has its own bucket and tests cannot make each other flaky.
/// </remarks>
public sealed class ApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    public const string DefaultPassword = "Senha-de-teste-123";

    private static int _ipCounter;

    private string? _connectionString;

    /// <summary>The storage every test talks to: no R2 settings are needed because this replaces the real one.</summary>
    public FakeFileStorage Storage { get; } = new();

    /// <summary>The plan extractor every test talks to: nothing reaches the Anthropic API.</summary>
    public FakePlanExtractor Extractor { get; } = new();

    /// <summary>The push sender every test talks to: nothing reaches a push service.</summary>
    public FakePushSender Push { get; } = new();

    /// <summary>The Hevy client every test talks to: nothing reaches Hevy.</summary>
    public FakeHevyClient Hevy { get; } = new();

    /// <summary>A fictitious encryption key (bytes 0..31 in base64), only for tests.</summary>
    public const string TestEncryptionKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8=";

    /// <summary>The connector's public origin in tests: the TestServer's own address.</summary>
    public const string McpBaseUrl = "http://localhost";

    public string ConnectionString => _connectionString ?? throw new InvalidOperationException("The factory is not initialized yet.");

    public async Task InitializeAsync()
    {
        _connectionString = await PostgresServer.CreateDatabaseAsync();

        // Same path production takes (the migrations bundle), minus the bundle itself.
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
    }

    async Task IAsyncLifetime.DisposeAsync()
    {
        await base.DisposeAsync();

        // The pools are global to the process: close this database's idle connections so finished classes free their slots.
        if (_connectionString is not null)
        {
            await using var connection = new NpgsqlConnection(_connectionString);
            NpgsqlConnection.ClearPool(connection);
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:Db", ConnectionString);
        // The reminder loop stays off: tests call ReminderScheduler.RunOnceAsync themselves, with the time they want.
        builder.UseSetting("Reminders:Enabled", "false");
        // Nothing reaches ExerciseDB: tests run the sync themselves with a fake client.
        builder.UseSetting("ExerciseCatalog:Enabled", "false");
        // The Hevy scheduler stays off: tests run the import themselves.
        builder.UseSetting("Hevy:Enabled", "false");
        builder.UseSetting("Integrations:EncryptionKey", TestEncryptionKey);
        builder.UseSetting("Auth:SigningKey", "test-only-signing-key-0123456789-abcdefghij");
        // The Claude connector is on in tests (the TestServer's origin); McpDisabledTests turns it off.
        builder.UseSetting("Mcp:Enabled", "true");
        builder.UseSetting("Mcp:PublicBaseUrl", McpBaseUrl);
        builder.ConfigureTestServices(services =>
        {
            services.Replace(ServiceDescriptor.Singleton<IFileStorage>(Storage));
            services.Replace(ServiceDescriptor.Singleton<IPlanExtractor>(Extractor));
            services.Replace(ServiceDescriptor.Singleton<IPushSender>(Push));
            services.Replace(ServiceDescriptor.Singleton<IHevyClient>(Hevy));
        });
    }

    /// <summary>A client whose requests come from an IP no other client of this factory uses (own rate-limit bucket).</summary>
    public HttpClient CreateClientWithOwnIp()
    {
        var n = Interlocked.Increment(ref _ipCounter);
        var client = CreateClient();
        client.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}");
        return client;
    }

    /// <summary>A client with its own IP that does not follow redirects (the OAuth authorization page answers 302).</summary>
    public HttpClient CreateNoRedirectClientWithOwnIp()
    {
        var n = Interlocked.Increment(ref _ipCounter);
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        client.DefaultRequestHeaders.Add("X-Forwarded-For", $"10.{(n >> 16) & 255}.{(n >> 8) & 255}.{n & 255}");
        return client;
    }

    /// <summary>Creates the user when it does not exist yet (the CLI does the same in production).</summary>
    public async Task CreateUserAsync(string email, string password = DefaultPassword)
    {
        await using var scope = Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        if (await users.FindByEmailAsync(email) is not null)
            return;

        var result = await users.CreateAsync(new AppUser { UserName = email, Email = email, EmailConfirmed = true }, password);
        Assert.True(result.Succeeded, string.Join("; ", result.Errors.Select(e => e.Description)));
    }

    /// <summary>A client already logged in as <paramref name="email"/> (created on demand), with its own IP.</summary>
    public async Task<HttpClient> CreateAuthenticatedClientAsync(string email = "teste@example.com")
    {
        await CreateUserAsync(email);

        var client = CreateClientWithOwnIp();
        var response = await client.PostAsJsonAsync(new Uri("/api/auth/login", UriKind.Relative), new LoginRequest(email, DefaultPassword));
        response.EnsureSuccessStatusCode();
        var tokens = await response.Content.ReadFromJsonAsync<TokenResponse>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokens!.AccessToken);
        return client;
    }
}
