using Microsoft.AspNetCore.Mvc.Testing;
using Npgsql;
using DotNet.Testcontainers.Builders;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using Xunit;

public sealed class IntegrationFixture : IAsyncLifetime
{
    private const string DatabaseName = "localdeploydb";
    private const string DatabaseUser = "localdeploy_user";
    private const string DatabasePassword = "localdeploy_password";

    public PostgreSqlContainer PostgreSql { get; private set; } = null!;
    public RedisContainer Redis { get; private set; } = null!;
    public WebApplicationFactory<Program> Api { get; private set; } = null!;
    public HttpClient Client { get; private set; } = null!;
    public string ConnectionString { get; private set; } = string.Empty;

    public async Task InitializeAsync()
    {
        var initSql = FindRepositoryFile("database/init.sql");
        PostgreSql = new PostgreSqlBuilder("postgres:16-alpine")
            .WithDatabase(DatabaseName)
            .WithUsername(DatabaseUser)
            .WithPassword(DatabasePassword)
            .WithResourceMapping(initSql, "/docker-entrypoint-initdb.d/")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(5432))
            .Build();
        Redis = new RedisBuilder("redis:7-alpine")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilInternalTcpPortIsAvailable(6379))
            .Build();

        using var startupTimeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        await PostgreSql.StartAsync(startupTimeout.Token);
        await Redis.StartAsync(startupTimeout.Token);

        ConnectionString = $"Host={PostgreSql.Hostname};Port={PostgreSql.GetMappedPublicPort(5432)};Database={DatabaseName};Username={DatabaseUser};Password={DatabasePassword};GSS Encryption Mode=Disable";
        Environment.SetEnvironmentVariable("DB_HOST", PostgreSql.Hostname);
        Environment.SetEnvironmentVariable("DB_PORT", PostgreSql.GetMappedPublicPort(5432).ToString());
        Environment.SetEnvironmentVariable("DB_NAME", DatabaseName);
        Environment.SetEnvironmentVariable("DB_USER", DatabaseUser);
        Environment.SetEnvironmentVariable("DB_PASSWORD", DatabasePassword);
        Environment.SetEnvironmentVariable("REDIS_HOST", Redis.Hostname);
        Environment.SetEnvironmentVariable("REDIS_PORT", Redis.GetMappedPublicPort(6379).ToString());
        Environment.SetEnvironmentVariable("ACTIVITY_SERVICE_URL", "http://127.0.0.1:9");

        Api = new WebApplicationFactory<Program>();
        Client = Api.CreateClient();
    }

    public async Task ResetTasksAsync()
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("TRUNCATE tasks RESTART IDENTITY;", connection);
        await command.ExecuteNonQueryAsync();
    }

    public async Task DisposeAsync()
    {
        Client?.Dispose();
        Api?.Dispose();

        if (Redis is not null)
        {
            await Redis.DisposeAsync();
        }

        if (PostgreSql is not null)
        {
            await PostgreSql.DisposeAsync();
        }
    }

    private static string FindRepositoryFile(string relativePath)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relativePath);

            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException($"Could not find {relativePath} from {AppContext.BaseDirectory}.");
    }
}
