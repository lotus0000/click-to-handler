using System.Collections.Concurrent;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using ClickToHandler.AspNetCore.Export;
using Microsoft.Extensions.Logging;
using OpenTelemetry;

namespace ClickToHandler.AspNetCore.Tracing;

/// <summary>
/// Steps for the commands of databases whose driver has no <see cref="ActivitySource"/>: SQL Server, from the events of both
/// SqlClients, and what EF Core sends to any other driver. Needs no reference to them; the payloads are read by property name.
/// These events are raised inside the app's database call, and an exception here would land in it, so nothing may escape.
/// </summary>
internal sealed class DatabaseCommands(ClickToHandlerRuntime runtime, ILogger logger) : IObserver<DiagnosticListener>, IObserver<KeyValuePair<string, object?>>, IDisposable
{
    private const string EntityFramework = "Microsoft.EntityFrameworkCore";

    private enum Moment { None, Start, End, Failure, Cancellation }

    private sealed record Payload(MethodInvoker Command, MethodInvoker? Exception);

    /// <param name="ReportsItself">The driver has events or activities of its own, so the one from EF Core would be a second step.</param>
    private sealed record Driver(string System, SqlDialect Dialect, bool ReportsItself = false);

    private static readonly Driver SqlServer = new("microsoft.sql_server", SqlDialect.SqlServer, ReportsItself: true);
    private static readonly ConcurrentDictionary<Type, Driver> Drivers = new();
    private static readonly ConcurrentDictionary<Type, Payload?> Payloads = new();

    // By command, because the end can come on another thread and in another async context. Weak, because it may never come.
    private readonly ConditionalWeakTable<DbCommand, Step> _running = new();
    private readonly List<IDisposable> _subscriptions = [];
    private bool _disposed;
    private int _logged;

    public void Start() => Keep(DiagnosticListener.AllListeners.Subscribe(this));

    // Called for every listener there is, and later wherever the app creates one.
    void IObserver<DiagnosticListener>.OnNext(DiagnosticListener listener)
    {
        try
        {
            if (listener.Name is "SqlClientDiagnosticListener" or EntityFramework)
                Keep(listener.Subscribe(this, static name => MomentOf(name) != Moment.None));
        }
        catch (Exception e) { LogOnce(e); }
    }

    // The filter above is only a hint: with another observer around, its events arrive here too.
    void IObserver<KeyValuePair<string, object?>>.OnNext(KeyValuePair<string, object?> e)
    {
        try
        {
            var moment = MomentOf(e.Key);
            if (moment != Moment.None) Observe(moment, e.Key, e.Value);
        }
        catch (Exception exception) { LogOnce(exception); }
    }

    private static Moment MomentOf(string name) => name switch
    {
        "Microsoft.Data.SqlClient.WriteCommandBefore" or "System.Data.SqlClient.WriteCommandBefore" => Moment.Start,
        "Microsoft.Data.SqlClient.WriteCommandAfter" or "System.Data.SqlClient.WriteCommandAfter" => Moment.End,
        "Microsoft.Data.SqlClient.WriteCommandError" or "System.Data.SqlClient.WriteCommandError" => Moment.Failure,
        "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuting" => Moment.Start,
        "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted" => Moment.End,
        "Microsoft.EntityFrameworkCore.Database.Command.CommandError" => Moment.Failure,
        "Microsoft.EntityFrameworkCore.Database.Command.CommandCanceled" => Moment.Cancellation,
        _ => Moment.None,
    };

    private void Observe(Moment moment, string eventName, object? value)
    {
        // Outside a request nothing starts, and most of what follows can be saved.
        if (moment == Moment.Start && SpanParents.NearestExported(Activity.Current) is null) return;

        if (value is null || Payloads.GetOrAdd(value.GetType(), ReadersFor) is not { } payload || payload.Command.Invoke(value) is not DbCommand command)
        {
            LogOnce(null, eventName);
            return;
        }

        if (moment == Moment.Start)
        {
            Start(command, eventName);
            return;
        }
        if (!_running.Remove(command, out var step)) return;
        if (moment == Moment.Failure)
        {
            if (payload.Exception?.Invoke(value) is not Exception exception)
            {
                LogOnce(null, eventName); // without the step: it would look as if the call had succeeded
                return;
            }
            step.Fail(exception);
        }
        else if (moment == Moment.Cancellation) step.Fail(new OperationCanceledException()); // the event has none
        step.Dispose();
    }

    private void Start(DbCommand command, string eventName)
    {
        _running.Remove(command); // of a run whose end was never reported
        var fromEntityFramework = eventName.StartsWith(EntityFramework, StringComparison.Ordinal);
        var driver = fromEntityFramework ? Drivers.GetOrAdd(command.GetType(), DriverOf) : SqlServer;
        if (fromEntityFramework && driver.ReportsItself || Sdk.SuppressInstrumentation) return;

        var sql = command.CommandText ?? "";
        var summary = command.CommandType == CommandType.StoredProcedure
            ? SqlSummary.SummarizeProcedure(sql, driver.Dialect)
            : SqlSummary.Summarize(sql, driver.Dialect);
        var scope = fromEntityFramework ? EntityFramework : eventName[..eventName.LastIndexOf('.')];
        if (runtime.StartDatabaseStep(summary, scope) is not { } step) return;
        step.SetTag("db.system.name", driver.System);
        step.SetTag("db.query.summary", summary);
        if (DatabaseOf(command) is { Length: > 0 } database) step.SetTag("db.namespace", database);
        if (runtime.Options.KeepDbStatements) step.SetTag("db.query.text", sql);
        _running.AddOrUpdate(command, step);
    }

    private static string? DatabaseOf(DbCommand command)
    {
        try { return command.Connection?.Database; }
        catch (Exception) { return null; } // a driver may not support it
    }

    private static Payload? ReadersFor(Type type)
    {
        static MethodInvoker? Getter(Type type, string property) =>
            type.GetProperty(property, BindingFlags.Public | BindingFlags.Instance)?.GetMethod is { } getter ? MethodInvoker.Create(getter) : null;
        return Getter(type, "Command") is { } command ? new Payload(command, Getter(type, "Exception")) : null;
    }

    // The names are those of the OpenTelemetry conventions.
    private static Driver DriverOf(Type command) => command.Namespace switch
    {
        "Microsoft.Data.SqlClient" or "System.Data.SqlClient" => SqlServer,
        "Npgsql" => new("postgresql", SqlDialect.Postgres, ReportsItself: true),
        "MySqlConnector" => new("mysql", SqlDialect.MySql, ReportsItself: true),
        "Microsoft.Data.Sqlite" or "System.Data.SQLite" => new("sqlite", SqlDialect.Sqlite),
        "MySql.Data.MySqlClient" => new("mysql", SqlDialect.MySql),
        "Oracle.ManagedDataAccess.Client" => new("oracle.db", SqlDialect.Standard),
        "FirebirdSql.Data.FirebirdClient" => new("firebirdsql", SqlDialect.Standard),
        _ => new("other_sql", SqlDialect.Standard),
    };

    private void LogOnce(Exception? exception, string? eventName = null)
    {
        if (Interlocked.Exchange(ref _logged, 1) != 0) return;
        try { logger.LogDebug(exception, "click-to-handler could not read a database event ({Event}) and leaves out such calls. The application is not affected.", eventName ?? "unknown"); }
        catch (Exception) { } // a logger of the app
    }

    private void Keep(IDisposable subscription)
    {
        lock (_subscriptions)
        {
            if (!_disposed)
            {
                _subscriptions.Add(subscription);
                return;
            }
        }
        subscription.Dispose();
    }

    public void Dispose()
    {
        IDisposable[] subscriptions;
        lock (_subscriptions)
        {
            _disposed = true;
            subscriptions = [.. _subscriptions];
            _subscriptions.Clear();
        }
        foreach (var subscription in subscriptions) subscription.Dispose();
    }

    void IObserver<DiagnosticListener>.OnCompleted() { }
    void IObserver<DiagnosticListener>.OnError(Exception error) { }
    void IObserver<KeyValuePair<string, object?>>.OnCompleted() { }
    void IObserver<KeyValuePair<string, object?>>.OnError(Exception error) { }
}
