using MySqlConnector;
using Testcontainers.MySql;

namespace ClickToHandler.AspNetCore.Tests.Support;

public sealed class MySqlFixture : IAsyncLifetime
{
    private readonly MySqlContainer _container = SlowContainers.MySql;

    public string ConnectionString => _container.GetConnectionString();

    public async ValueTask InitializeAsync()
    {
        SlowContainers.Start();
        await SlowContainers.Started(_container);
        await using var connection = new MySqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var create = new MySqlCommand(
            "CREATE TABLE customers (id int AUTO_INCREMENT PRIMARY KEY, name varchar(100) NOT NULL); INSERT INTO customers (name) VALUES ('a'), ('b'); CREATE PROCEDURE find_customers() SELECT * FROM customers",
            connection);
        await create.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

/// <summary>One container for each test run. Systems without Docker leave it out by the trait.</summary>
[CollectionDefinition(Name)]
[Trait("Needs", "Docker")]
public sealed class MySqlCollection : ICollectionFixture<MySqlFixture>
{
    public const string Name = "MySql";
}
