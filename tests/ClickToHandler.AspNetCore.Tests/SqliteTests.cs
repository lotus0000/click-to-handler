using System.Text;
using ClickToHandler.AspNetCore.Tests.Support;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Trace.V1;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>SQLite has no diagnostics of its own: its commands are known from EF Core. Needs no Docker.</summary>
public sealed class SqliteTests : IDisposable
{
    private readonly string _connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private readonly SqliteConnection _keepsDatabase;

    public SqliteTests()
    {
        _keepsDatabase = new SqliteConnection(_connectionString);
        _keepsDatabase.Open();
    }

    public void Dispose() => _keepsDatabase.Dispose();

    private async Task<TestApp> StartAsync(Action<ClickToHandlerOptions>? options = null, Action<WebApplication>? map = null)
    {
        var app = await TestApp.StartAsync(
            a => { Shop.Map(a); map?.Invoke(a); },
            b => b.Services.AddDbContext<Shop>(o => o.UseSqlite(_connectionString)),
            options);
        await using var scope = app.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Shop>().Database.EnsureCreatedAsync();
        return app;
    }

    [Theory]
    [InlineData("/query", "SELECT Customers")]
    [InlineData("/query-sync", "SELECT Customers")]
    [InlineData("/write", "INSERT Customers")]
    [InlineData("/write-sync", "INSERT Customers")]
    public async Task A_command_is_one_step_below_the_handler(string path, string name)
    {
        await using var app = await StartAsync();

        var (response, traceId) = await app.SendAsync(HttpMethod.Get, path);

        Assert.True(response.IsSuccessStatusCode);
        var spans = await app.Sink.WaitForTraceAsync(traceId);
        Assert.Equal(Tree.WithCalls($"{name} < handler"), Tree.Of(spans));
        var call = spans.Call();
        Assert.Equal("Microsoft.EntityFrameworkCore", call.Scope);
        Assert.Equal(Span.Types.SpanKind.Client, call.Span.Kind);
        Assert.Equal("sqlite", call.Attr("db.system.name"));
        Assert.Equal(name, call.Attr("db.query.summary"));
        Assert.Equal("main", call.Attr("db.namespace"));
        Assert.Null(call.Attr("db.query.text"));
        Assert.DoesNotContain("SECRET", string.Join("\n", app.Sink.Requests.Select(r => Encoding.UTF8.GetString(r.ToByteArray()))));
    }

    [Theory]
    [InlineData("/fail")]
    [InlineData("/fail-sync")]
    public async Task A_failing_command_has_its_message_and_exception(string path)
    {
        await using var app = await StartAsync();

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, path);

        var spans = await app.Sink.WaitForTraceAsync(traceId);
        Assert.Equal(Tree.WithCallsAnd(failed: true, "DELETE Missing < handler !"), Tree.Of(spans));
        var call = spans.Call();
        Assert.Contains("no such table: Missing", call.Span.Status.Message);
        Assert.Equal("Microsoft.Data.Sqlite.SqliteException", call.Exception("type"));
        Assert.Contains("no such table: Missing", call.Exception("message"));
        Assert.Contains("   at Microsoft.Data.Sqlite", call.Exception("stacktrace"));
    }

    [Fact]
    public async Task A_cancelled_command_says_so()
    {
        await using var app = await StartAsync(map: a => a.MapGet("/cancel", async (Shop shop) =>
        {
            await shop.Database.OpenConnectionAsync();
            await shop.Customers.ToListAsync(new CancellationToken(canceled: true));
        }).WithClickToHandlerSpan());

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/cancel");

        var call = (await app.Sink.WaitForTraceAsync(traceId)).Call();
        Assert.True(call.IsError);
        Assert.Equal("SELECT Customers", call.Name);
        Assert.Equal("System.OperationCanceledException", call.Exception("type"));
    }

    [Fact]
    public async Task Parallel_commands_are_siblings()
    {
        await using var app = await StartAsync();

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/parallel");

        Assert.Equal(Tree.WithCalls([.. Enumerable.Repeat("SELECT Customers < handler", 5)]), Tree.Of(await app.Sink.WaitForTraceAsync(traceId)));
    }

    [Fact]
    public async Task The_text_can_be_kept_but_parameters_never_leave()
    {
        await using var app = await StartAsync(o => o.KeepDbStatements = true, a => a.MapGet("/find/{name}", async (Shop shop, string name) =>
            await shop.Customers.CountAsync(c => c.Name == name)));

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/find/SECRET");

        var spans = await app.Sink.WaitForTraceAsync(traceId);
        Assert.Contains("WHERE \"c\".\"Name\" = @name", (string?)spans.Call().Attr("db.query.text"));
        Assert.DoesNotContain("SECRET", spans.Call().Span.ToString());
    }

    [Fact]
    public async Task Commands_outside_a_request_are_not_recorded()
    {
        await using var app = await StartAsync();
        await using var scope = app.App.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<Shop>().Customers.CountAsync();
        await Task.Delay(100);

        Assert.Empty(app.Sink.Spans);
    }
}
