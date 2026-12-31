namespace ClickToHandler.AspNetCore.Export;

/// <summary>How a database reads quotes, comments and names. <see cref="Standard"/> is for every database not named here.</summary>
internal enum SqlDialect { Postgres, SqlServer, Sqlite, MySql, Standard }
