using System.Data;
using System.Data.Common;
using System.Text;
using ClickToHandler.AspNetCore.Tests.Support;
using Dapper;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace ClickToHandler.AspNetCore.Tests;

[Collection(SqlServerCollection.Name)]
public class SqlServerTests(SqlServerFixture db)
{
    private const string Current = "Microsoft.Data.SqlClient";
    private const string Old = "System.Data.SqlClient";

    private DbConnection Connect(string driver) => driver == Old
        ? new System.Data.SqlClient.SqlConnection(db.ConnectionString)
        : new Microsoft.Data.SqlClient.SqlConnection(db.ConnectionString);

    private async Task<(IReadOnlyList<RecordedSpan> Spans, TestApp App)> RunAsync(string path, Action<WebApplication>? map = null)
    {
        await using var app = await TestApp.StartAsync(
            a => { Shop.Map(a); map?.Invoke(a); },
            b => b.Services.AddDbContext<Shop>(o => o.UseSqlServer(db.ConnectionString)));
        var (_, traceId) = await app.SendAsync(HttpMethod.Get, path);
        var spans = await app.Sink.WaitForTraceAsync(traceId, 20_000);
        Assert.DoesNotContain("SECRET", string.Join("\n", app.Sink.Requests.Select(r => Encoding.UTF8.GetString(r.ToByteArray()))));
        return (spans, app);
    }

    private Task<(IReadOnlyList<RecordedSpan> Spans, TestApp App)> RunAsync(string driver, Func<DbConnection, Task> handler) =>
        RunAsync("/test", a => a.MapGet("/test", async () =>
        {
            await using var connection = Connect(driver);
            await handler(connection);
        }).WithClickToHandlerSpan());

    [Theory]
    [InlineData("/query", "SELECT Customers")]
    [InlineData("/query-sync", "SELECT Customers")]
    [InlineData("/write", "INSERT Customers")]
    [InlineData("/write-sync", "INSERT Customers")]
    public async Task A_command_of_EF_Core_is_one_step_reported_by_the_driver(string path, string name)
    {
        var (spans, _) = await RunAsync(path);

        Assert.Equal(Tree.WithCalls($"{name} < handler"), Tree.Of(spans));
        Assert.Equal(Current, spans.Call().Scope);
        Assert.Equal("microsoft.sql_server", spans.Call().Attr("db.system.name"));
        Assert.Equal("shop", spans.Call().Attr("db.namespace"));
    }

    [Theory]
    [InlineData("/fail")]
    [InlineData("/fail-sync")]
    public async Task A_failing_command_of_EF_Core_has_its_message_and_exception(string path)
    {
        var (spans, _) = await RunAsync(path);

        Assert.Equal(Tree.WithCallsAnd(failed: true, "DELETE Missing < handler !"), Tree.Of(spans));
        Assert.Equal("Invalid object name 'Missing'.", spans.Call().Span.Status.Message);
        Assert.Equal("Microsoft.Data.SqlClient.SqlException", spans.Call().Exception("type"));
    }

    [Fact]
    public async Task Parallel_commands_are_siblings()
    {
        var (spans, _) = await RunAsync("/parallel");

        Assert.Equal(Tree.WithCalls([.. Enumerable.Repeat("SELECT Customers < handler", 5)]), Tree.Of(spans));
    }

    // Documented in docs/limitations.md: SqlClient has reported success before the server's error arrives with the rows.
    [Fact]
    public async Task An_error_that_arrives_with_the_rows_is_on_the_handler_only()
    {
        var (spans, _) = await RunAsync("/twice", a => a.MapGet("/twice", async (Shop shop) =>
        {
            var name = Guid.NewGuid().ToString();
            shop.Add(new Customer { Name = name });
            await shop.SaveChangesAsync();
            shop.Add(new Customer { Name = name });
            await shop.SaveChangesAsync();
        }).WithClickToHandlerSpan());

        Assert.Equal(Tree.WithCallsAnd(failed: true, "INSERT Customers < handler", "INSERT Customers < handler"), Tree.Of(spans));
        Assert.Contains("SqlException", spans.Single(s => (string?)s.Attr("click_to_handler.component") == "handler").Exception("stacktrace"));
    }

    // Documented in docs/limitations.md: SqlClient does not report the end of such a command, so there is no step.
    [Fact]
    public async Task A_scalar_that_fails_after_its_first_row_is_on_the_handler_only()
    {
        var (spans, _) = await RunAsync(Current, connection => connection.ExecuteScalarAsync("SELECT 1 FROM Customers; THROW 50000, 'too late', 1"));

        Assert.Equal(Tree.WithCallsAnd(failed: true), Tree.Of(spans));
        Assert.Contains("too late", spans.Single(s => (string?)s.Attr("click_to_handler.component") == "handler").Exception("message"));
    }

    [Fact]
    public async Task Each_attempt_of_a_command_that_EF_Core_repeats_is_a_step()
    {
        var (spans, _) = await RunAsync("/again", a => a.MapGet("/again", async () =>
        {
            await using var shop = new Shop(new DbContextOptionsBuilder<Shop>().UseSqlServer(db.ConnectionString,
                o => o.EnableRetryOnFailure(1, TimeSpan.FromMilliseconds(1), [50001])).Options);
            var name = Guid.NewGuid().ToString();
            await shop.Customers.FromSql($"""
                UPDATE Customers SET Name = Name WHERE Name = {name};
                IF @@ROWCOUNT = 0 BEGIN INSERT INTO Customers (Name) VALUES ({name}); THROW 50001, 'once more', 1 END;
                SELECT Id, Name FROM Customers WHERE Name = {name}
                """).ToListAsync();
        }).WithClickToHandlerSpan());

        var calls = spans.Where(s => s.Attr("db.system.name") is not null).OrderBy(s => s.Span.StartTimeUnixNano).Select(s => (s.Name, (string?)s.Exception("message")));
        Assert.Equal([("UPDATE Customers", "once more"), ("UPDATE Customers", null)], calls);
    }

    [Theory]
    [InlineData(Current)]
    [InlineData(Old)]
    public async Task Dapper_and_plain_commands_are_steps(string driver)
    {
        var (spans, _) = await RunAsync(driver, async connection =>
        {
            await connection.QueryAsync("SELECT * FROM Customers WHERE Name = @name", new { name = "SECRET" });
            connection.Query("SELECT Id FROM [Customers] c WHERE c.Name = 'SECRET'");
            await connection.QueryAsync("dbo.FindCustomers", new { name = "SECRET" }, commandType: CommandType.StoredProcedure);
            await connection.ExecuteAsync("DELETE FROM Customers WHERE Name = @name", new[] { new { name = "SECRET1" }, new { name = "SECRET2" } });
        });

        Assert.Equal(
            Tree.WithCalls("SELECT Customers < handler", "SELECT Customers < handler", "EXEC dbo.FindCustomers < handler", "DELETE Customers < handler", "DELETE Customers < handler"),
            Tree.Of(spans));
        Assert.All(spans.Where(s => s.Attr("db.system.name") is not null), s => Assert.Equal(driver, s.Scope));
    }

    [Theory]
    [InlineData(Current)]
    [InlineData(Old)]
    public async Task A_cancelled_command_failed(string driver)
    {
        var (spans, _) = await RunAsync(driver, async connection =>
        {
            using var soon = new CancellationTokenSource(300);
            await connection.ExecuteAsync(new CommandDefinition("WAITFOR DELAY '00:00:20'; SELECT 1 FROM Customers", cancellationToken: soon.Token));
        });

        var call = spans.Call();
        Assert.Equal(Tree.WithCallsAnd(failed: true, "SQL < handler !"), Tree.Of(spans));
        Assert.EndsWith("SqlException", call.Exception("type"));
        Assert.InRange(call.Span.EndTimeUnixNano - call.Span.StartTimeUnixNano, 200_000_000ul, 10_000_000_000ul);
    }
}
