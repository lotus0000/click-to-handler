var builder = WebApplication.CreateBuilder(args);
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif

var app = builder.Build();
app.MapPost("/api/greet", Greet);
app.Run();

static IResult Greet() => Results.Ok(new { message = "hello" });
