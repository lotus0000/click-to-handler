using System.ComponentModel.DataAnnotations;
using ClickToHandler.AspNetCore.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace ClickToHandler.AspNetCore.Tests;

[ApiController]
public class ErrorController : ControllerBase
{
    [HttpGet("/controller-error")]
    public string Get() => $"controller {Response.StatusCode}";
}

/// <summary>
/// ASP.NET Core skips a handler whose endpoint has a filter when the response already has an error status. An error page
/// that is run again starts with one, so our filter must not be the reason that its handler does not run.
/// </summary>
public class HandlerSpanTests
{
    private static async Task<(string Answer, List<string> Steps)> GetAsync(
        string path, bool withClickToHandler, Action<WebApplication> map, Action<WebApplicationBuilder>? configure = null)
    {
        await using var app = await TestApp.StartAsync(map, configure, addClickToHandler: withClickToHandler);
        var (response, traceId) = await app.SendAsync(HttpMethod.Get, path);
        var answer = $"{(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}";
        if (!withClickToHandler) return (answer, []);
        var spans = await app.Sink.WaitForTraceAsync(traceId);
        return (answer, [.. spans.Where(s => (string?)s.Attr("click_to_handler.component") == "handler").Select(s => s.Name)]);
    }

    public static TheoryData<string, string, int> ErrorPages => new()
    {
        // error page, its answer without click-to-handler, handler steps
        { "/plain", "plain 500 True", 1 },
        { "/no-context", "no context", 1 },
        { "/request-delegate", "request delegate 500", 1 },
        { "/task", "task 500", 1 },
        { "/group/twice", "twice 500", 2 },
        { "/controller-error", "controller 500", 1 },
        // The app's own filters make ASP.NET Core skip the handler, with and without us.
        { "/app-filter", "", 0 },
    };

    private static void MapErrorPages(WebApplication app)
    {
        app.MapGet("/plain", (HttpContext c) => $"plain {c.Response.StatusCode} {ReferenceEquals(c, c.RequestServices.GetRequiredService<IHttpContextAccessor>().HttpContext)}").WithClickToHandlerSpan();
        app.MapGet("/no-context", () => "no context").WithClickToHandlerSpan();
        app.MapGet("/request-delegate", (HttpContext c) => c.Response.WriteAsync($"request delegate {c.Response.StatusCode}")).WithClickToHandlerSpan();
        app.MapGet("/task", (Delegate)((HttpContext c) => c.Response.WriteAsync($"task {c.Response.StatusCode}"))).WithClickToHandlerSpan();
        app.MapGroup("/group").WithClickToHandlerSpan().MapGet("/twice", (HttpResponse r) => $"twice {r.StatusCode}").WithClickToHandlerSpan();
        app.MapControllers().WithClickToHandlerSpan();
        app.MapGet("/app-filter", () => "never").AddEndpointFilter((c, next) => next(c)).WithClickToHandlerSpan();
        app.MapGet("/validated", ([Range(1, 5)] int id = 3) => "never").WithClickToHandlerSpan();
        app.MapGet("/boom", (Func<string>)(() => throw new InvalidOperationException("boom")));
    }

    private static void AddServices(WebApplicationBuilder b)
    {
        b.Services.AddControllers();
        b.Services.AddHttpContextAccessor();
    }

    [Theory]
    [MemberData(nameof(ErrorPages))]
    public async Task An_error_page_answers_as_without_ClickToHandler(string page, string body, int steps)
    {
        void Map(WebApplication app)
        {
            app.UseExceptionHandler(page);
            MapErrorPages(app);
        }

        var without = await GetAsync("/boom", false, Map, AddServices);
        var with = await GetAsync("/boom", true, Map, AddServices);

        Assert.Equal($"500 {body}", without.Answer);
        Assert.Equal(without.Answer, with.Answer);
        Assert.Equal(steps, with.Steps.Count);
    }

    // With AddValidation() some endpoints get a filter from ASP.NET Core, which then skips their handlers, with and without us.
    [Theory]
    [InlineData("/validated", "", 0)]
    [InlineData("/no-context", "no context", 1)]
    public async Task An_error_page_answers_as_without_ClickToHandler_in_an_app_with_validation(string page, string body, int steps)
    {
        void Map(WebApplication app)
        {
            app.UseExceptionHandler(page);
            MapErrorPages(app);
        }
        static void AddValidation(WebApplicationBuilder b)
        {
            AddServices(b);
            b.Services.AddValidation();
        }

        var without = await GetAsync("/boom", false, Map, AddValidation);
        var with = await GetAsync("/boom", true, Map, AddValidation);

        Assert.Equal($"500 {body}", without.Answer);
        Assert.Equal(without.Answer, with.Answer);
        Assert.Equal(steps, with.Steps.Count);
    }

    [Fact]
    public async Task A_request_delegate_that_fails_marks_its_step()
    {
        await using var app = await TestApp.StartAsync(a =>
            a.MapGet("/", (HttpContext c) => c.Request.Path == "/" ? throw new InvalidOperationException("boom") : Task.CompletedTask).WithClickToHandlerSpan());

        var (_, traceId) = await app.SendAsync(HttpMethod.Get, "/");

        var handler = (await app.Sink.WaitForTraceAsync(traceId)).Single(s => (string?)s.Attr("click_to_handler.component") == "handler");
        Assert.Equal("boom", handler.Span.Status.Message);
    }

    [Fact]
    public async Task A_status_code_page_answers_as_without_ClickToHandler()
    {
        static void Map(WebApplication app)
        {
            app.UseStatusCodePagesWithReExecute("/plain");
            MapErrorPages(app);
        }

        var without = await GetAsync("/missing", false, Map, AddServices);
        var with = await GetAsync("/missing", true, Map, AddServices);

        Assert.Equal("404 plain 404 True", without.Answer);
        Assert.Equal(without.Answer, with.Answer);
        Assert.Single(with.Steps);
    }

    [Theory]
    [InlineData("/number?id=abc")]
    [InlineData("/group/number?id=abc")]
    public async Task A_failed_binding_has_no_handler_step(string path)
    {
        var (answer, steps) = await GetAsync(path, true,
            app =>
            {
                app.MapGet("/number", (int id) => id).WithClickToHandlerSpan();
                app.MapGroup("/group").WithClickToHandlerSpan().MapGet("/number", (int id) => id).AddEndpointFilter((c, next) => next(c));
            },
            b => b.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false));

        Assert.Equal("400 ", answer);
        Assert.Empty(steps);
    }

    public sealed record Item(string? Name);

    public static TheoryData<string, string, int> BadBodies => new()
    {
        // endpoint, content type of the body, answer without click-to-handler
        { "/json", "text/plain", 415 },
        { "/json-optional", "text/plain", 415 },
        { "/json-and-query", "text/plain", 415 },
        { "/json", "application/json", 400 },
        { "/form", "application/json", 415 },
        { "/form-optional", "application/json", 415 },
        { "/file", "application/json", 415 },
        { "/files-optional", "application/json", 415 },
        { "/form", "multipart/form-data", 400 },
        { "/json-as-text", "text/plain", 415 }, // the router lets it pass, the binding refuses it
    };

    [Theory]
    [MemberData(nameof(BadBodies))]
    public async Task A_body_that_cannot_be_bound_does_not_reach_the_handler(string path, string contentType, int status)
    {
        var ran = 0;
        async Task<(int Status, string Body)> SendAsync(bool withClickToHandler)
        {
            await using var app = await TestApp.StartAsync(
                a =>
                {
                    a.MapPost("/json", (Item item) => { ran++; return item?.Name; }).WithClickToHandlerSpan();
                    a.MapPost("/json-optional", (Item? item) => { ran++; return item?.Name; }).WithClickToHandlerSpan();
                    a.MapPost("/json-and-query", (Item? item, int? id) => { ran++; return item?.Name; }).WithClickToHandlerSpan();
                    a.MapPost("/form", ([FromForm] string name) => { ran++; return name; }).DisableAntiforgery().WithClickToHandlerSpan();
                    a.MapPost("/form-optional", ([FromForm] string? name) => { ran++; return name; }).DisableAntiforgery().WithClickToHandlerSpan();
                    a.MapPost("/file", (IFormFile file) => { ran++; return file?.Name; }).DisableAntiforgery().WithClickToHandlerSpan();
                    a.MapPost("/files-optional", (IFormFileCollection? files) => { ran++; return files?.Count; }).DisableAntiforgery().WithClickToHandlerSpan();
                    a.MapPost("/json-as-text", (Item? item) => { ran++; return item?.Name; }).Accepts<Item>("text/plain").WithClickToHandlerSpan();
                },
                b => b.Services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = false), addClickToHandler: withClickToHandler);
            using var content = new StringContent("{ not json");
            content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(contentType);
            using var response = await app.Client.PostAsync(path, content);
            return ((int)response.StatusCode, await response.Content.ReadAsStringAsync());
        }

        var without = await SendAsync(false);
        var with = await SendAsync(true);

        Assert.Equal((status, 0), (without.Status, ran));
        Assert.Equal(without, with);
        Assert.Equal(0, ran);
    }
}
