using Microsoft.EntityFrameworkCore;
using Testcontainers.MsSql;

namespace ClickToHandler.AspNetCore.Tests.Support;

public sealed class SqlServerFixture : IAsyncLifetime
{
    private readonly MsSqlContainer _container = SlowContainers.SqlServer;

    public string ConnectionString { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        SlowContainers.Start();
        await SlowContainers.Started(_container);
        ConnectionString = _container.GetConnectionString().Replace("Database=master", "Database=shop");
        await using var shop = new Shop(new DbContextOptionsBuilder<Shop>().UseSqlServer(ConnectionString).Options);
        await shop.Database.EnsureCreatedAsync();
        await shop.Database.ExecuteSqlRawAsync("CREATE PROCEDURE dbo.FindCustomers @name nvarchar(100) AS SELECT * FROM Customers WHERE Name = @name");
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}

/// <summary>One container for each test run. Systems without Docker leave it out by the trait.</summary>
[CollectionDefinition(Name)]
[Trait("Needs", "Docker")]
public sealed class SqlServerCollection : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}
