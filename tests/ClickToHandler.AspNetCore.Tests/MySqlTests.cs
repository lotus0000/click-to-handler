using System.Data;
using System.Text;
using ClickToHandler.AspNetCore.Tests.Support;
using Dapper;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using MySqlConnector;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>With the newest MySqlConnector. What 2.x writes is in <see cref="SpanSerializerTests"/>.</summary>
[Collection(MySqlCollection.Name)]
public class MySqlTests(MySqlFixture db)
{
    private async Task<IReadOnlyList<RecordedSpan>> RunAsync(Func<MySqlConnection, Task> handler)
    {
        await using var app = await TestApp.StartAsync(a => a.MapGet("/", async () =>
        {
            await using var connection = new MySqlConnection(db.ConnectionString);
            await handler(connection);
        }).WithClickToHandlerSpan());
        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/");
        var spans = await app.Sink.WaitForTraceAsync(traceId, 20_000);
        var wire = string.Join("\n", app.Sink.Requests.Select(r => Encoding.UTF8.GetString(r.ToByteArray())));
        Assert.DoesNotContain("SECRET", wire);
        Assert.DoesNotContain(new MySqlConnectionStringBuilder(db.ConnectionString).Password, wire);
        return spans;
    }

    [Fact]
    public async Task Commands_are_steps_and_the_opening_of_connections_is_not()
    {
        var spans = await RunAsync(async connection =>
        {
            await connection.QueryAsync("SELECT * FROM customers WHERE name = @name", new { name = "SECRET" });
            connection.Query("SELECT id FROM `customers` WHERE name = \"SECRET\"");
            await connection.ExecuteScalarAsync("INSERT INTO customers (name) VALUES (@name); SELECT LAST_INSERT_ID()", new { name = "SECRET" });
        });

        Assert.Equal(Tree.WithCalls("SELECT customers < handler", "SELECT customers < handler", "INSERT customers < handler"), Tree.Of(spans));
        Assert.All(spans.Where(s => s.Scope == "MySqlConnector"), s => Assert.Equal(("mysql", "shop"), (s.Attr("db.system.name"), s.Attr("db.namespace"))));
    }

    [Fact]
    public async Task A_stored_procedure_has_its_name()
    {
        var spans = await RunAsync(connection => connection.QueryAsync("find_customers", commandType: CommandType.StoredProcedure));

        Assert.Contains("CALL find_customers < handler", Tree.Of(spans));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failing_command_has_the_error_that_the_driver_writes(bool sync)
    {
        var spans = await RunAsync(async connection =>
        {
            if (sync) connection.Execute("DELETE FROM missing WHERE name = 'SECRET'");
            else await connection.ExecuteAsync("DELETE FROM missing WHERE name = 'SECRET'");
        });

        Assert.Equal(Tree.WithCallsAnd(failed: true, "DELETE missing < handler !"), Tree.Of(spans));
        Assert.Equal("NoSuchTable", spans.Call().Span.Status.Message);
        // Documented in docs/limitations.md. When this fails, MySqlConnector writes the exception again: change the text there.
        Assert.Empty(spans.Call().Span.Events);
        Assert.Contains("doesn't exist", spans.Single(s => (string?)s.Attr("click_to_handler.component") == "handler").Exception("message"));
    }

    [Fact]
    public async Task A_cancelled_command_failed()
    {
        var spans = await RunAsync(async connection =>
        {
            using var soon = new CancellationTokenSource(300);
            await connection.ExecuteAsync(new CommandDefinition("UPDATE customers SET name = name WHERE SLEEP(10) = 0", cancellationToken: soon.Token));
        });

        Assert.Contains("UPDATE customers < handler !", Tree.Of(spans));
    }

    [Fact]
    public async Task Parallel_commands_are_siblings()
    {
        var spans = await RunAsync(_ => Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var connection = new MySqlConnection(db.ConnectionString);
            await connection.QueryAsync("SELECT * FROM customers");
        })));

        Assert.Equal(Tree.WithCalls([.. Enumerable.Repeat("SELECT customers < handler", 5)]), Tree.Of(spans));
    }
}
