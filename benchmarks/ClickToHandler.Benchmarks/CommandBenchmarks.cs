using System.Diagnostics;
using ClickToHandler.AspNetCore;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.SqlClient;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.Benchmarks;

/// <summary>The driver's part is only as much as it does because somebody listens: an activity with its tags, or two events.</summary>
internal static class CommandBenchmarks
{
    public static async Task RunAsync(BenchRunner bench)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.AddClickToHandler(o => o.SinkFactory = _ => new CountingSink());
        await using var app = builder.Build();
        await app.StartAsync();
        using var request = app.Services.GetRequiredService<ActivitySource>().StartActivity(SpanParents.RequestName, ActivityKind.Server);

        using var npgsql = new ActivitySource("Npgsql");
        bench.Run("app/command-npgsql", () =>
        {
            using var activity = npgsql.StartActivity("postgresql", ActivityKind.Client)!;
            activity.SetTag("db.system.name", "postgresql");
            activity.SetTag("db.namespace", "shop");
            activity.SetTag("db.query.text", "SELECT o.\"Id\", c.\"Name\" FROM \"Orders\" AS o INNER JOIN \"Customers\" AS c ON o.\"CustomerId\" = c.\"Id\" WHERE o.\"Id\" = @id");
            activity.SetTag("server.address", "127.0.0.1");
            activity.SetTag("db.npgsql.data_source", "shop");
            activity.SetTag("db.npgsql.connection_id", 1);
        }, warmup: 50, samples: 15, iterationsPerSample: 500);

        using var sqlClient = new DiagnosticListener("SqlClientDiagnosticListener");
        using var sqlConnection = new SqlConnection("Server=127.0.0.1;Database=shop");
        using var sqlCommand = new SqlCommand("SELECT [o].[Id], [c].[Name] FROM [Orders] AS [o] INNER JOIN [Customers] AS [c] ON [o].[CustomerId] = [c].[Id] WHERE [o].[Id] = @id", sqlConnection);
        bench.Run("app/command-sqlclient", () =>
        {
            sqlClient.Write("Microsoft.Data.SqlClient.WriteCommandBefore", new { Command = sqlCommand });
            sqlClient.Write("Microsoft.Data.SqlClient.WriteCommandAfter", new { Command = sqlCommand });
        }, warmup: 50, samples: 15, iterationsPerSample: 500);

        using var entityFramework = new DiagnosticListener("Microsoft.EntityFrameworkCore");
        using var sqliteConnection = new SqliteConnection("Data Source=:memory:");
        using var sqliteCommand = new SqliteCommand("SELECT \"o\".\"Id\", \"c\".\"Name\" FROM \"Orders\" AS \"o\" INNER JOIN \"Customers\" AS \"c\" ON \"o\".\"CustomerId\" = \"c\".\"Id\" WHERE \"o\".\"Id\" = @id", sqliteConnection);
        bench.Run("app/command-ef-core-sqlite", () =>
        {
            entityFramework.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting", new { Command = sqliteCommand });
            entityFramework.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted", new { Command = sqliteCommand });
        }, warmup: 50, samples: 15, iterationsPerSample: 500);
        await app.StopAsync();
    }
}
