using System.Data;
using System.Data.Common;
using System.Diagnostics;
using ClickToHandler.AspNetCore.Tests.Support;
using ClickToHandler.AspNetCore.Tracing;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Logging;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>What the drivers and EF Core never send in a normal run. The events here only have their names.</summary>
public class DatabaseCommandsTests
{
    private const string Before = "Microsoft.Data.SqlClient.WriteCommandBefore";
    private const string After = "Microsoft.Data.SqlClient.WriteCommandAfter";
    private const string Executing = "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting";
    private const string Error = "Microsoft.Data.SqlClient.WriteCommandError";

    private static readonly DiagnosticListener SqlClient = new("SqlClientDiagnosticListener");
    private static readonly DiagnosticListener EntityFramework = new("Microsoft.EntityFrameworkCore");

    private static async Task<(IReadOnlyList<RecordedSpan> Calls, List<string> Logs, bool Succeeded)> RunAsync(Action handler)
    {
        var logs = new AlwaysOnLoggerProvider();
        await using var app = await TestApp.StartAsync(
            a => a.MapGet("/", () => { handler(); return "ok"; }).WithClickToHandlerSpan(), b => b.Logging.AddProvider(logs).AddFilter((_, _) => true));
        var (response, traceId) = await app.SendAsync(HttpMethod.Get, "/");
        var spans = await app.Sink.WaitForTraceAsync(traceId);
        return ([.. spans.Where(s => s.Attr("db.system.name") is not null)],
            [.. logs.Messages.Where(m => m.Contains("click-to-handler could not read"))], response.IsSuccessStatusCode);
    }

    private sealed class ThrowingPayload
    {
        public DbCommand Command => throw new InvalidOperationException("getter");
        public Exception Exception => throw new InvalidOperationException("getter");
    }

    [Fact]
    public async Task Payloads_of_an_unknown_shape_never_reach_the_app_and_are_logged_once()
    {
        var run = await RunAsync(() =>
        {
            foreach (var payload in new object?[] { new ThrowingPayload(), new { Other = 1 }, new { Command = "text" }, new { Command = (DbCommand?)null }, "text", null })
            foreach (var name in new[] { Before, After, Error })
            {
                SqlClient.Write(name, payload);
                EntityFramework.Write(Executing, payload);
            }
        });

        Assert.True(run.Succeeded);
        Assert.Empty(run.Calls);
        Assert.StartsWith("Debug: ", Assert.Single(run.Logs));
    }

    [Fact]
    public async Task A_command_whose_properties_throw_is_not_disturbed()
    {
        var run = await RunAsync(() =>
        {
            var command = new FakeCommand { Throws = true };
            SqlClient.Write(Before, new { Command = command });
            SqlClient.Write(After, new { Command = command });
        });

        Assert.True(run.Succeeded);
        Assert.Empty(run.Calls);
        Assert.Single(run.Logs);
    }

    [Fact]
    public async Task An_exception_whose_message_throws_is_not_a_problem()
    {
        var run = await RunAsync(() =>
        {
            var command = new FakeCommand { CommandText = "SELECT 1 FROM t" };
            SqlClient.Write(Before, new { Command = command });
            SqlClient.Write(Error, new { Command = command, Exception = new BadException() });
        });

        Assert.True(run.Succeeded);
        Assert.True(Assert.Single(run.Calls).IsError);
    }

    [Fact]
    public async Task A_failure_that_cannot_be_read_does_not_look_like_a_success()
    {
        var run = await RunAsync(() =>
        {
            var command = new FakeCommand { CommandText = "SELECT 1 FROM t" };
            SqlClient.Write(Before, new { Command = command });
            SqlClient.Write(Error, new { Command = command });
        });

        Assert.Empty(run.Calls);
        Assert.Single(run.Logs);
    }

    private sealed class BadException : Exception
    {
        public override string Message => throw new InvalidOperationException("message");
    }

    [Fact]
    public async Task Events_without_their_counterpart_leave_nothing_behind()
    {
        var run = await RunAsync(() =>
        {
            var command = new FakeCommand { CommandText = "SELECT 1 FROM lost" };
            SqlClient.Write(After, new { Command = command }); // never started
            SqlClient.Write(Before, new { Command = command }); // never ended
            command.CommandText = "SELECT 1 FROM kept";
            SqlClient.Write(Before, new { Command = command }); // used again
            SqlClient.Write(After, new { Command = command });
            SqlClient.Write(After, new { Command = command }); // ended twice
        });

        Assert.Equal("SELECT kept", Assert.Single(run.Calls).Name);
        Assert.Empty(run.Logs);
    }

    [Fact]
    public async Task A_command_that_never_ends_can_be_collected()
    {
        WeakReference? weak = null;
        await RunAsync(() => weak = Start());
        for (var i = 0; i < 10 && weak!.IsAlive; i++) { GC.Collect(); GC.WaitForPendingFinalizers(); }

        Assert.False(weak!.IsAlive);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        static WeakReference Start()
        {
            var command = new FakeCommand { CommandText = "SELECT 1 FROM t" };
            SqlClient.Write(Before, new { Command = command });
            return new WeakReference(command);
        }
    }

    [Fact]
    public async Task Only_the_command_events_are_asked_for()
    {
        // The SqlClient instrumentation of OpenTelemetry stays subscribed after other tests that use it.
        var before = (SqlClient.IsEnabled(Before), EntityFramework.IsEnabled(Executing));
        List<string> enabled = [];
        await RunAsync(() => enabled =
        [
            .. new[] { Before, After, Error, "System.Data.SqlClient.WriteCommandBefore", "Microsoft.Data.SqlClient.WriteConnectionOpenBefore" }.Where(SqlClient.IsEnabled),
            .. new[] { "CommandCreating", "CommandExecuting", "CommandExecuted", "CommandError", "CommandCanceled", "DataReaderDisposing" }
                .Where(e => EntityFramework.IsEnabled("Microsoft.EntityFrameworkCore.Database.Command." + e)),
        ]);

        Assert.Equal([Before, After, Error, "System.Data.SqlClient.WriteCommandBefore", "CommandExecuting", "CommandExecuted", "CommandError", "CommandCanceled"], enabled);
        Assert.Equal(before, (SqlClient.IsEnabled(Before), EntityFramework.IsEnabled(Executing))); // the app has stopped
    }

    // The drivers themselves, without a server: a command on a closed connection.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Both_SqlClients_report_a_command_and_its_exception(bool old)
    {
        var run = await RunAsync(() =>
        {
            using DbConnection connection = old ? new System.Data.SqlClient.SqlConnection() : new Microsoft.Data.SqlClient.SqlConnection();
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT 1 FROM [Orders]";
            Assert.Throws<InvalidOperationException>(() => command.ExecuteReader());
        });

        var call = Assert.Single(run.Calls);
        Assert.Equal("SELECT Orders", call.Name);
        Assert.Equal(old ? "System.Data.SqlClient" : "Microsoft.Data.SqlClient", call.Scope);
        Assert.Equal("System.InvalidOperationException", call.Exception("type"));
    }

    [Fact]
    public async Task A_stored_procedure_has_its_name()
    {
        var run = await RunAsync(() =>
        {
            var command = new FakeCommand { CommandText = "dbo.GetOrders", CommandType = CommandType.StoredProcedure };
            SqlClient.Write(Before, new { Command = command });
            SqlClient.Write(After, new { Command = command });
        });

        Assert.Equal("EXEC dbo.GetOrders", Assert.Single(run.Calls).Name);
    }

    [Fact]
    public async Task EF_Core_is_ignored_when_the_driver_reports_the_command_itself()
    {
        var run = await RunAsync(() =>
        {
            foreach (var command in new DbCommand[] { new Npgsql.NpgsqlCommand("SELECT 1 FROM t"), new MySqlConnector.MySqlCommand("SELECT 1 FROM t"), new Microsoft.Data.SqlClient.SqlCommand("SELECT 1 FROM t"), new System.Data.SqlClient.SqlCommand("SELECT 1 FROM t") })
            {
                EntityFramework.Write(Executing, new { Command = command });
                EntityFramework.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted", new { Command = command });
            }
        });

        Assert.Empty(run.Calls);
        Assert.Empty(run.Logs);
    }

    [Fact]
    public async Task An_unknown_database_is_read_as_standard_sql()
    {
        var run = await RunAsync(() =>
        {
            var command = new FakeCommand { CommandText = "SELECT \"a\" FROM \"Orders\"" };
            EntityFramework.Write(Executing, new { Command = command });
            EntityFramework.Write("Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted", new { Command = command });
        });

        var call = Assert.Single(run.Calls);
        Assert.Equal("SELECT Orders", call.Name);
        Assert.Equal("other_sql", call.Attr("db.system.name"));
    }

    [Fact]
    public async Task A_step_of_a_command_never_becomes_the_current_step()
    {
        Step? before = null, during = null, after = null;
        await RunAsync(() =>
        {
            var command = new FakeCommand { CommandText = "SELECT 1 FROM t" };
            before = Step.Current;
            SqlClient.Write(Before, new { Command = command });
            during = Step.Current;
            SqlClient.Write(After, new { Command = command });
            after = Step.Current;
        });

        Assert.NotNull(before);
        Assert.Same(before, during);
        Assert.Same(before, after);
    }

    private sealed class FakeCommand : DbCommand
    {
        private string _text = "";
        public bool Throws { get; init; }

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public override string CommandText { get => Throws ? throw new InvalidOperationException("text") : _text; set => _text = value ?? ""; }
        public override int CommandTimeout { get; set; }
        public override CommandType CommandType { get; set; } = CommandType.Text;
        public override bool DesignTimeVisible { get; set; }
        public override UpdateRowSource UpdatedRowSource { get; set; }
        protected override DbConnection? DbConnection { get => throw new InvalidOperationException("connection"); set { } }
        protected override DbParameterCollection DbParameterCollection => throw new NotSupportedException();
        protected override DbTransaction? DbTransaction { get; set; }
        public override void Cancel() { }
        public override int ExecuteNonQuery() => 0;
        public override object? ExecuteScalar() => null;
        public override void Prepare() { }
        protected override DbParameter CreateDbParameter() => throw new NotSupportedException();
        protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw new NotSupportedException();
    }
}
