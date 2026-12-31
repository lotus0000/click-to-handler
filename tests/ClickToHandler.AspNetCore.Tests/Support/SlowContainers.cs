using System.Collections.Concurrent;
using DotNet.Testcontainers.Containers;
using Testcontainers.MsSql;
using Testcontainers.MySql;

namespace ClickToHandler.AspNetCore.Tests.Support;

/// <summary>
/// SQL Server and MySQL need up to half a minute. Both start as soon as the first test class that needs Docker does, so
/// that they get ready while other tests run.
/// </summary>
internal static class SlowContainers
{
    private static readonly ConcurrentDictionary<IContainer, Lazy<Task>> Starting = new();

    public static readonly MsSqlContainer SqlServer = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
    public static readonly MySqlContainer MySql =
        new MySqlBuilder("mysql:8.4").WithDatabase("shop").WithUsername("shop_user").WithPassword("not-in-any-step").Build();

    public static void Start()
    {
        _ = Started(SqlServer);
        _ = Started(MySql);
    }

    public static Task Started(IContainer container) => Starting.GetOrAdd(container, c => new Lazy<Task>(() => c.StartAsync())).Value;
}
