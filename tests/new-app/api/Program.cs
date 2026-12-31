using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);
builder.Services.AddDbContext<Greetings>(o => o.UseSqlite($"Data Source={Path.Combine(AppContext.BaseDirectory, "greetings.db")}"));
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif

var app = builder.Build();
using (var scope = app.Services.CreateScope())
    scope.ServiceProvider.GetRequiredService<Greetings>().Database.EnsureCreated();
app.MapPost("/api/greet", Greet);
app.Run();

static async Task<IResult> Greet(Greetings greetings) =>
    Results.Ok(new { message = (await greetings.Messages.FirstAsync()).Text });

class Greetings(DbContextOptions<Greetings> options) : DbContext(options)
{
    public DbSet<Message> Messages => Set<Message>();

    protected override void OnModelCreating(ModelBuilder model) => model.Entity<Message>().HasData(new Message { Id = 1, Text = "hello" });
}

class Message
{
    public int Id { get; set; }
    public required string Text { get; set; }
}
