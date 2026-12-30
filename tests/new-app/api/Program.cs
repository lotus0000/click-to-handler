var builder = WebApplication.CreateBuilder(args);
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif

var app = builder.Build();
var greet = app.MapPost("/api/greet", Greet);
#if CLICK_TO_HANDLER
greet.WithClickToHandlerSpan();
#endif
app.Run();

static IResult Greet() => Results.Ok(new { message = "hello" });
