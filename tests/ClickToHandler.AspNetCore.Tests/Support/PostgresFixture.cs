using Npgsql;
using Testcontainers.PostgreSql;

namespace ClickToHandler.AspNetCore.Tests.Support;

public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18").Build();

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        SlowContainers.Start();
        await _container.StartAsync();
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand("CREATE TABLE products (sku text PRIMARY KEY, name text NOT NULL); INSERT INTO products VALUES ('SECRET-SKU-123', 'Apple')", connection);
        await create.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

/// <summary>One database for all test classes that need one. Systems without Docker leave them out by the trait.</summary>
[CollectionDefinition(Name)]
[Trait("Needs", "Docker")]
public sealed class PostgresCollection : ICollectionFixture<PostgresFixture>
{
    public const string Name = "Postgres";
}
