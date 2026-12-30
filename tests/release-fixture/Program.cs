#if CLICK_TO_HANDLER
using ClickToHandler.AspNetCore;
#endif
using OpenTelemetry.Metrics;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddOpenTelemetry().WithMetrics(m => m.AddMeter("Fixture").AddOtlpExporter());
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif

var app = builder.Build();
app.MapGet("/ping", () => "pong");
app.Run();
