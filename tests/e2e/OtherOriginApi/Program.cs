var builder = WebApplication.CreateBuilder(args);
builder.Services.AddCors(cors => cors.AddDefaultPolicy(policy => policy
    .WithOrigins(builder.Configuration["PageOrigin"]!).WithMethods("POST").WithHeaders("content-type")));
builder.AddClickToHandler();

var app = builder.Build();
app.UseCors();
app.MapGet("/ready", () => "ready");
app.MapPost("/api/reservations", () => Results.Json(new { reserved = true }));
app.Run();
