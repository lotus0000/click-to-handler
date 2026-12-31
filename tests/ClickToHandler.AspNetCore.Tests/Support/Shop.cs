using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Proto.Trace.V1;

namespace ClickToHandler.AspNetCore.Tests.Support;

public sealed class Customer
{
    public int Id { get; set; }
    public required string Name { get; set; }
}

public sealed class Shop(DbContextOptions<Shop> options) : DbContext(options)
{
    public DbSet<Customer> Customers => Set<Customer>();

    protected override void OnModelCreating(ModelBuilder model) => model.Entity<Customer>().HasIndex(c => c.Name).IsUnique();
    protected override void ConfigureConventions(ModelConfigurationBuilder conventions) => conventions.Properties<string>().HaveMaxLength(100);

    /// <summary>The same requests for every database that EF Core reaches.</summary>
    public static void Map(WebApplication app)
    {
        app.MapGet("/query", async (Shop shop) => await shop.Customers.Where(c => c.Name != "SECRET").ToListAsync()).WithClickToHandlerSpan();
        app.MapGet("/query-sync", (Shop shop) => shop.Customers.Where(c => c.Name != "SECRET").ToList()).WithClickToHandlerSpan();
        app.MapGet("/write", async (Shop shop) =>
        {
            shop.Add(new Customer { Name = Guid.NewGuid().ToString() });
            await shop.SaveChangesAsync();
        }).WithClickToHandlerSpan();
        app.MapGet("/write-sync", (Shop shop) =>
        {
            shop.Add(new Customer { Name = Guid.NewGuid().ToString() });
            shop.SaveChanges();
        }).WithClickToHandlerSpan();
        app.MapGet("/fail", async (Shop shop) => { await shop.Database.ExecuteSqlRawAsync("DELETE FROM Missing WHERE Note = 'SECRET'"); }).WithClickToHandlerSpan();
        app.MapGet("/fail-sync", (Shop shop) => { shop.Database.ExecuteSqlRaw("DELETE FROM Missing WHERE Note = 'SECRET'"); }).WithClickToHandlerSpan();
        app.MapGet("/parallel", (IServiceScopeFactory scopes) => Task.WhenAll(Enumerable.Range(0, 5).Select(async _ =>
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<Shop>().Customers.CountAsync();
        }))).WithClickToHandlerSpan();
    }
}

internal static class Tree
{
    /// <summary>Each step with its parent and its exception, such as "SELECT Customers &lt; handler".</summary>
    public static string[] Of(IReadOnlyList<RecordedSpan> spans) => spans.Select(span =>
    {
        var parent = spans.FirstOrDefault(p => p.SpanId == span.ParentSpanId);
        var above = parent is not null ? Name(parent) : span.Span.Kind == Span.Types.SpanKind.Server ? "caller" : "MISSING";
        return $"{Name(span)} < {above}{(span.IsError ? " !" : "")}";
    }).Order(StringComparer.Ordinal).ToArray();

    private static string Name(RecordedSpan span) =>
        span.Span.Kind == Span.Types.SpanKind.Server ? "request" : span.Attr("click_to_handler.component") as string ?? span.Name;

    public static string[] WithCalls(params string[] calls) => WithCallsAnd(failed: false, calls);

    public static string[] WithCallsAnd(bool failed, params string[] calls)
    {
        var end = failed ? " !" : "";
        return [.. calls.Append("request < caller" + end).Append("endpoint < request" + end).Append("handler < endpoint" + end).Order(StringComparer.Ordinal)];
    }

    public static RecordedSpan Call(this IReadOnlyList<RecordedSpan> spans) => spans.Single(s => s.Attr("db.system.name") is not null);

    public static string? Exception(this RecordedSpan span, string field) =>
        span.Span.Events.SingleOrDefault(e => e.Name == "exception")?.Attributes.Single(a => a.Key == "exception." + field).Value.StringValue;
}
