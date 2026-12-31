using System.Text;
using ClickToHandler.AspNetCore.Export;

namespace ClickToHandler.AspNetCore.Tests;

/// <summary>
/// The statements in the first three tables are what EF Core 10, Pomelo 9 and Dapper 2.1 really send, taken from their
/// diagnostic events.
/// </summary>
public class SqlDialectSummaryTests
{
    private static string Summary(string sql, SqlDialect dialect) => SqlSummary.Summarize(sql, dialect);

    [Theory]
    [InlineData("SELECT TOP(1) [o].[Id], [o].[CustomerId], [o].[Note]\nFROM [Orders] AS [o]", "SELECT Orders")]
    [InlineData("SELECT [o0].[Id], [c].[Name]\nFROM (\n    SELECT [o].[Id], [o].[Note]\n    FROM [Orders] AS [o]\n    WHERE [o].[Note] <> N'z' OR [o].[Note] IS NULL\n    ORDER BY [o].[Id]\n    OFFSET @p ROWS FETCH NEXT @p1 ROWS ONLY\n) AS [o0]\nINNER JOIN [Customers] AS [c] ON [o0].[CustomerId] = [c].[Id]\nORDER BY [o0].[Id]", "SELECT Orders Customers")]
    [InlineData("-- from secret\n\nSELECT [c0].[Id]\nFROM (\n    SELECT TOP(@p) [c].[Id]\n    FROM [Customers] AS [c]\n) AS [c0]\nLEFT JOIN [Orders] AS [o] ON [c0].[Id] = [o].[CustomerId]", "SELECT Customers Orders")]
    [InlineData("SELECT CASE\n    WHEN EXISTS (\n        SELECT 1\n        FROM [Customers] AS [c]\n        WHERE EXISTS (\n            SELECT 1\n            FROM [Orders] AS [o]\n            WHERE [c].[Id] = [o].[CustomerId] AND LTRIM(RTRIM([o].[Note])) = N'a')) THEN CAST(1 AS bit)\n    ELSE CAST(0 AS bit)\nEND", "SELECT Customers Orders")]
    [InlineData("SET IMPLICIT_TRANSACTIONS OFF;\nSET NOCOUNT ON;\nINSERT INTO [Customers] ([Name])\nOUTPUT INSERTED.[Id]\nVALUES (@p0);\n", "INSERT Customers")]
    [InlineData("SET IMPLICIT_TRANSACTIONS OFF;\nSET NOCOUNT ON;\nMERGE [Orders] USING (\nVALUES (@p0, @p1, 0),\n(@p2, @p3, 1)) AS i ([CustomerId], [Note], _Position) ON 1=0\nWHEN NOT MATCHED THEN\nINSERT ([CustomerId], [Note])\nVALUES (i.[CustomerId], i.[Note])\nOUTPUT INSERTED.[Id], i._Position;\n", "MERGE Orders")]
    [InlineData("SET IMPLICIT_TRANSACTIONS OFF;\nSET NOCOUNT ON;\nUPDATE [Orders] SET [Note] = @p0\nOUTPUT 1\nWHERE [Id] = @p1;\n", "UPDATE Orders")]
    [InlineData("SET NOCOUNT ON;\nINSERT INTO [Customers] ([Name])\nOUTPUT INSERTED.[Id]\nVALUES (@p0);\nUPDATE [Orders] SET [Note] = @p1\nOUTPUT 1\nWHERE [Id] = @p2;\n", "INSERT Customers Orders")]
    [InlineData("SET IMPLICIT_TRANSACTIONS OFF;\nSET NOCOUNT ON;\nDELETE FROM [Orders]\nOUTPUT 1\nWHERE [Id] = @p0;\n", "DELETE Orders")]
    [InlineData("UPDATE [o]\nSET [o].[Note] = @p\nFROM [Orders] AS [o]\nWHERE [o].[Id] > 2", "UPDATE Orders")]
    [InlineData("DELETE FROM [o]\nFROM [Orders] AS [o]\nWHERE [o].[Id] > 4", "DELETE Orders")]
    [InlineData("DELETE FROM [o]\nFROM [Orders] AS [o]\nINNER JOIN [Customers] AS [c] ON [o].[CustomerId] = [c].[Id]\nWHERE [c].[Name] = N'Q'", "DELETE Orders Customers")]
    [InlineData("EXEC dbo.GetOrders @id=@p0\n", "EXEC dbo.GetOrders")]
    [InlineData("SAVE TRANSACTION [__EFSavePoint];", "SQL")]
    [InlineData("SELECT o.Id FROM Orders o JOIN Customers c ON c.Id=o.CustomerId WHERE c.Name=@n", "SELECT Orders Customers")]
    [InlineData("INSERT INTO Customers(Name) VALUES(@n); SELECT CAST(SCOPE_IDENTITY() AS int)", "INSERT Customers")]
    [InlineData("SELECT Id FROM Orders WHERE Id IN (@ids1,@ids2)", "SELECT Orders")]
    public void SqlServer_statements_of_EF_Core_and_Dapper(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.SqlServer));

    [Theory]
    [InlineData("SELECT \"o0\".\"Id\", \"c\".\"Name\"\nFROM (\n    SELECT \"o\".\"Id\"\n    FROM \"Orders\" AS \"o\"\n    WHERE \"o\".\"Note\" <> 'z' OR \"o\".\"Note\" IS NULL\n    LIMIT @p1 OFFSET @p\n) AS \"o0\"\nINNER JOIN \"Customers\" AS \"c\" ON \"o0\".\"CustomerId\" = \"c\".\"Id\"", "SELECT Orders Customers")]
    [InlineData("INSERT INTO \"Customers\" (\"Name\")\nVALUES (@p0)\nRETURNING \"Id\";\n", "INSERT Customers")]
    [InlineData("UPDATE \"Orders\" SET \"Note\" = @p0\nWHERE \"Id\" = @p1\nRETURNING 1;\n", "UPDATE Orders")]
    [InlineData("DELETE FROM \"Orders\"\nWHERE \"Id\" = @p0\nRETURNING 1;\n", "DELETE Orders")]
    [InlineData("UPDATE \"Orders\" AS \"o\"\nSET \"Note\" = @p\nWHERE \"o\".\"Id\" > 2", "UPDATE Orders")]
    [InlineData("DELETE FROM \"Orders\" AS \"o\"\nWHERE \"o\".\"Id\" IN (\n    SELECT \"o0\".\"Id\"\n    FROM \"Orders\" AS \"o0\"\n    INNER JOIN \"Customers\" AS \"c\" ON \"o0\".\"CustomerId\" = \"c\".\"Id\"\n    WHERE \"c\".\"Name\" = 'Q'\n)", "DELETE Orders Customers")]
    [InlineData("SELECT \"o\".\"Id\"\nFROM (\n    WITH r AS (SELECT * FROM Orders) SELECT * FROM r\n) AS \"o\"\nWHERE \"o\".\"Id\" > 0", "SELECT Orders r")]
    [InlineData("SELECT COUNT(*) FROM \"sqlite_master\" WHERE \"type\" = 'table' AND \"rootpage\" IS NOT NULL;", "SELECT sqlite_master")]
    public void Sqlite_statements_of_EF_Core(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.Sqlite));

    [Theory]
    [InlineData("INSERT INTO `Customers` (`Name`)\nVALUES (@p0);\nSELECT `Id`\nFROM `Customers`\nWHERE ROW_COUNT() = 1 AND `Id` = LAST_INSERT_ID();\n\n", "INSERT Customers")]
    [InlineData("SELECT `o0`.`Id`, `c`.`Name`\nFROM (\n    SELECT `o`.`Id`\n    FROM `Orders` AS `o`\n    WHERE (`o`.`Note` <> 'z') OR `o`.`Note` IS NULL\n    LIMIT @__p_1 OFFSET @__p_0\n) AS `o0`\nINNER JOIN `Customers` AS `c` ON `o0`.`CustomerId` = `c`.`Id`", "SELECT Orders Customers")]
    [InlineData("SET AUTOCOMMIT = 1;\nUPDATE `Orders` SET `Note` = @p0\nWHERE `Id` = @p1;\nSELECT ROW_COUNT();\n\n", "UPDATE Orders")]
    [InlineData("SET AUTOCOMMIT = 1;\nDELETE FROM `Orders`\nWHERE `Id` = @p0;\nSELECT ROW_COUNT();\n\n", "DELETE Orders")]
    [InlineData("UPDATE `Orders` AS `o`\nSET `o`.`Note` = 'k'\nWHERE `o`.`Id` > 2", "UPDATE Orders")]
    [InlineData("DELETE `o`\nFROM `Orders` AS `o`\nWHERE `o`.`Id` > 4", "DELETE Orders")]
    [InlineData("DELETE `o`\nFROM `Orders` AS `o`\nINNER JOIN `Customers` AS `c` ON `o`.`CustomerId` = `c`.`Id`\nWHERE `c`.`Name` = 'Q'", "DELETE Orders Customers")]
    [InlineData("INSERT INTO `orders`(note) VALUES(@n); SELECT LAST_INSERT_ID()", "INSERT orders")]
    [InlineData("KILL QUERY 8", "SQL")]
    public void MySql_statements_of_Pomelo_and_Dapper(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.MySql));

    [Theory]
    [InlineData("SELECT * FROM [a]]b] JOIN \"c\"\"d\" ON 1=1", "SELECT a]b c\"d")]
    [InlineData("SELECT * FROM [my db].[dbo].[Order Lines]", "SELECT my db.dbo.Order Lines")]
    [InlineData("SELECT * FROM shop..Orders", "SELECT shop..Orders")]
    [InlineData(@"SELECT * FROM t WHERE path = 'C:\' AND note = ' from secret '", "SELECT t")]
    [InlineData("SELECT * INTO #temp FROM Orders", "SELECT #temp Orders")]
    [InlineData("INSERT INTO @t SELECT Id FROM Orders", "INSERT Orders")]
    [InlineData("INSERT dbo.Orders (Id) VALUES (1)", "INSERT dbo.Orders")]
    [InlineData("DELETE Orders WHERE Id = 1", "DELETE Orders")]
    [InlineData("DELETE o FROM Orders o WHERE o.Id = 1", "DELETE Orders")]
    [InlineData("DELETE TOP (@p) FROM Orders", "DELETE Orders")]
    [InlineData("UPDATE TOP(5) o SET a = 1 FROM dbo.Orders o", "UPDATE dbo.Orders")]
    [InlineData("MERGE INTO dbo.Stock AS s USING Changes AS c ON s.Id = c.Id WHEN MATCHED THEN UPDATE SET n = c.n WHEN NOT MATCHED BY SOURCE THEN DELETE;", "MERGE dbo.Stock")]
    [InlineData("SET NOCOUNT ON\nUPDATE Orders SET a = 1", "UPDATE Orders")]
    [InlineData("DECLARE @x int = (SELECT 1); DELETE FROM Orders WHERE Id = @x", "DELETE Orders")]
    [InlineData(";WITH recent AS (SELECT * FROM Orders) SELECT * FROM recent", "WITH Orders recent")]
    [InlineData("SELECT * FROM Orders WHERE d BETWEEN @from AND @to", "SELECT Orders")]
    [InlineData("SELECT * FROM Orders WHERE Id IN (SELECT value FROM OPENJSON(@ids) WITH (value int '$'))", "SELECT Orders")]
    [InlineData("SELECT * FROM Orders (NOLOCK)", "SELECT Orders")]
    [InlineData("SELECT * FROM dbo.OrdersOf(@p0) AS o", "SELECT dbo.OrdersOf")]
    [InlineData("SELECT a FROM t /* a /* b */ from secret */ WHERE x = $1.5", "SELECT t")]
    [InlineData("EXECUTE @rc = [dbo].[P] @x = 'secret'", "EXEC dbo.P")]
    [InlineData("EXEC sp_who secret", "EXEC sp_who")]
    [InlineData("EXEC sp_executesql N'SELECT * FROM secret'", "EXEC sp_executesql")]
    [InlineData("EXEC (N'SELECT * FROM secret')", "EXEC")]
    [InlineData("SELECT `a` FROM secret", "SELECT")]
    [InlineData("SELECT * FROM [t", "SELECT")]
    public void SqlServer_rules(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.SqlServer));

    [Theory]
    [InlineData("SELECT * FROM `a``b` JOIN [c d] JOIN \"e\"", "SELECT a`b c d e")]
    [InlineData("INSERT OR REPLACE INTO t (a) VALUES (1)", "INSERT t")]
    [InlineData("REPLACE INTO t VALUES (1)", "REPLACE t")]
    [InlineData(@"SELECT * FROM t WHERE p = 'C:\' AND n = ' from secret '", "SELECT t")]
    [InlineData("SELECT * FROM t /* a /* b */ WHERE x = $from AND y = :from AND z = ?1", "SELECT t")]
    [InlineData("SELECT * FROM t WHERE Id IN (SELECT value FROM json_each(@ids))", "SELECT t")]
    [InlineData("INSERT INTO t (a) VALUES (1) ON CONFLICT (a) DO UPDATE SET b = 1", "INSERT t")]
    [InlineData("SELECT * FROM [a]]b] from secret", "SELECT")]
    public void Sqlite_rules(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.Sqlite));

    [Theory]
    [InlineData("SELECT * FROM t WHERE a = \" from secret \"", "SELECT t")]
    [InlineData("SELECT * FROM t WHERE a = \"x\"\" from secret\"", "SELECT t")]
    [InlineData("SELECT * FROM t WHERE a = 'x\\\\' AND b = ' from secret '", "SELECT t")]
    // Whether this backslash escapes the quote depends on the server's sql_mode.
    [InlineData("SELECT * FROM t WHERE a = 'x\\' OR b = ' from secret '", "SELECT")]
    [InlineData("SELECT * FROM t WHERE a = \"x\\\" from secret\"", "SELECT")]
    [InlineData("SELECT * FROM t # from secret", "SELECT t")]
    [InlineData("SELECT * FROM t -- from secret", "SELECT t")]
    [InlineData("SELECT 5--1 FROM t", "SELECT t")]
    [InlineData("SELECT 1 FROM t --from secret", "SELECT")]
    [InlineData("SELECT /*! '*/ from secret ' */ 1 FROM t", "SELECT")]
    [InlineData("SELECT /*+ MAX_EXECUTION_TIME(1000) */ a FROM t", "SELECT t")]
    [InlineData("INSERT IGNORE INTO shop.t VALUES (1) ON DUPLICATE KEY UPDATE a = 1", "INSERT shop.t")]
    [InlineData("REPLACE t VALUES (1)", "REPLACE t")]
    [InlineData("SELECT * FROM t WHERE d > ?from AND e < @to", "SELECT t")]
    [InlineData("SELECT a INTO OUTFILE '/secret' FROM t", "SELECT t")]
    [InlineData("CALL shop.p1('secret')", "CALL shop.p1")]
    [InlineData("SELECT [a] FROM t", "SELECT")]
    public void MySql_rules(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.MySql));

    [Theory]
    [InlineData("SELECT \"o\".\"Id\" FROM \"Orders\" \"o\" WHERE ROWNUM <= :p_0", "SELECT Orders")]
    [InlineData("UPDATE t SET a = 1", "UPDATE t")]
    [InlineData("SELECT [a] FROM t", "SELECT")]
    [InlineData("SELECT `a` FROM t", "SELECT")]
    [InlineData("SELECT q'[it's from secret]' FROM t", "SELECT")]
    [InlineData("SELECT nQ'{it's from secret}' FROM t", "SELECT")]
    [InlineData(@"SELECT * FROM t WHERE a = 'x\' OR b = ' from secret '", "SELECT")]
    [InlineData(@"SELECT E'it\\' FROM t", "SELECT")]
    [InlineData("SELECT $$ from secret $$ FROM t", "SELECT")]
    [InlineData("SELECT 1 FROM t // from secret", "SELECT")]
    [InlineData("SELECT 1 FROM t # from secret", "SELECT")]
    [InlineData("SELECT 1 /* a /* b */ from secret */ FROM t", "SELECT")]
    [InlineData("SELECT 1 FROM t -- a\r from secret", "SELECT")]
    public void Everything_else_is_read_as_standard_sql(string sql, string expected) => Assert.Equal(expected, Summary(sql, SqlDialect.Standard));

    [Theory]
    [InlineData("dbo.GetOrders", "EXEC dbo.GetOrders")]
    [InlineData("[dbo].[Get Orders]", "EXEC dbo.Get Orders")]
    [InlineData("GetOrders;1", "EXEC GetOrders")]
    [InlineData("dbo.GetOrders 'secret'", "EXEC")]
    [InlineData("", "EXEC")]
    public void The_text_of_a_stored_procedure_command_is_its_name(string text, string expected) =>
        Assert.Equal(expected, SqlSummary.SummarizeProcedure(text, SqlDialect.SqlServer));

    [Fact]
    public void A_stored_procedure_of_another_database_is_called() =>
        Assert.Equal("CALL p1", SqlSummary.SummarizeProcedure("p1", SqlDialect.MySql));

    [Fact]
    public void Postgres_is_read_as_before()
    {
        foreach (var sql in new[] { "SELECT * FROM \"A\" WHERE x = $1", "DELETE t", "CALL p()", "SET x = 1; SELECT 1 FROM t", "SELECT [a] FROM t" })
            Assert.Equal(SqlSummary.Summarize(sql), Summary(sql, SqlDialect.Postgres));
    }

    [Theory]
    [InlineData(nameof(SqlDialect.SqlServer))]
    [InlineData(nameof(SqlDialect.Sqlite))]
    [InlineData(nameof(SqlDialect.MySql))]
    [InlineData(nameof(SqlDialect.Standard))]
    public void Secrets_in_literals_comments_parameters_and_columns_never_leak_across_40000_statements(string name)
    {
        var dialect = Enum.Parse<SqlDialect>(name);
        var rng = new Random(2026);
        T Pick<T>(params T[] of) => of[rng.Next(of.Length)];
        string[] soup =
        [
            "SECRET", " from SECRET ", " update SECRET ", " join SECRET ", " into SECRET ", "; delete SECRET ", "; exec SECRET ", "(insert SECRET ",
            "''", "\"\"", "\"", "``", "`", "[", "]", "]]", "--", "-- ", "#", "/*", "*/", "/*!", "//", "$$", "$a$", "@from ", ":x", "?", "\\", "\\\\",
            "é", "\n", "\r", ";", " ", "(", ")", "E'", "q'[", "it's", "from ", "update ",
        ];
        string Soup(params string[] ban)
        {
            var sb = new StringBuilder();
            for (var i = rng.Next(1, 7); i > 0; i--)
                if (Pick(soup) is var part && !ban.Any(part.Contains)) sb.Append(part);
            return sb.Append("SECRET").ToString();
        }

        // Text as the server of this dialect reads it.
        string Escaped(string text, char quote)
        {
            var doubled = text.Replace($"{quote}", $"{quote}{quote}");
            if (dialect != SqlDialect.MySql) return doubled;
            return rng.Next(2) == 0 ? doubled.Replace("\\", "\\\\") : text.Replace("\\", "\\\\").Replace($"{quote}", $"\\{quote}");
        }
        string Literal() => dialect switch
        {
            SqlDialect.MySql => Pick("'", "\"") is var q ? q + Escaped(Soup(), q[0]) + q : "",
            SqlDialect.Standard when rng.Next(4) == 0 => Pick("q'[", "Nq'[") + Soup("]") + "]'",
            _ => Pick("", "N") + "'" + Escaped(Soup(), '\'') + "'",
        };
        string Comment()
        {
            if (dialect == SqlDialect.MySql && rng.Next(4) == 0) return "#" + Soup("\n") + "\n";
            if (rng.Next(2) == 0) return "-- " + Soup("\n") + Pick("\n", "\r\n");
            var inner = Soup("/*", "*/");
            if (inner[0] is '!' or '+') inner = " " + inner;
            return dialect == SqlDialect.SqlServer && rng.Next(2) == 0 ? $"/* {inner}/*{Soup("/*", "*/")}*/{inner}*/" : $"/* {inner}*/";
        }
        string Quoted(string id) => dialect switch
        {
            SqlDialect.SqlServer => rng.Next(3) == 0 ? "\"" + id.Replace("\"", "\"\"") + "\"" : "[" + id.Replace("]", "]]") + "]",
            SqlDialect.Sqlite => rng.Next(3) switch
            {
                0 => "[" + id.Replace("]", "") + "]",
                1 => "`" + id.Replace("`", "``") + "`",
                _ => "\"" + id.Replace("\"", "\"\"") + "\"",
            },
            SqlDialect.MySql => "`" + id.Replace("`", "``") + "`",
            _ => "\"" + id.Replace("\"", "\"\"") + "\"",
        };
        string Column() => rng.Next(3) == 0 ? "SECRET_a" : Quoted(Soup());
        string Parameter() => (dialect is SqlDialect.Standard ? ":" : "@") + Pick("from", "update", "SECRET", "p0", "join");
        string Blank() => rng.Next(4) == 0 ? " " + Comment() + " " : Pick(" ", "\n", "\t", "\r\n");
        string Value() => rng.Next(5) switch { 0 or 1 => Literal(), 2 => Column(), 3 => Parameter(), _ => Pick("42", "1e5", "0x1F", "1.5") };
        string Table() => Pick("users", "Orders", "shop.items", Quoted("Orders"), Quoted("Audit Logs"));
        string Select(int depth)
        {
            var sb = new StringBuilder($"SELECT{Blank()}{Column()}, {Value()}");
            if (rng.Next(5) == 0) sb.Append($", TRIM(BOTH {Literal()} FROM {Column()})");
            if (rng.Next(5) == 0) sb.Append($", {Column()} IS NOT DISTINCT FROM {Column()}");
            sb.Append(Blank()).Append("FROM").Append(Blank());
            sb.Append(depth == 0 && rng.Next(4) == 0 ? $"({Select(1)}) AS q" : Table() + Pick("", " AS o", " o"));
            if (rng.Next(2) == 0) sb.Append($"{Blank()}LEFT JOIN{Blank()}{Table()} ON {Column()} = {Column()}");
            return sb.Append($"{Blank()}WHERE{Blank()}{Column()} = {Value()} AND {Column()} = {Value()}").ToString();
        }

        var named = 0;
        for (var i = 0; i < 40_000; i++)
        {
            var sql = rng.Next(6) switch
            {
                0 or 1 => Select(0),
                2 => $"INSERT INTO{Blank()}{Table()} ({Column()}){Blank()}VALUES ({Value()}, {Value()})",
                3 => $"UPDATE{Blank()}{Table()}{Blank()}SET{Blank()}{Column()} = {Value()}{Blank()}WHERE {Column()} = {Value()}",
                4 when dialect == SqlDialect.SqlServer => $"EXEC dbo.P @a = {Literal()}, @b = {Parameter()}",
                _ => $"DELETE FROM{Blank()}{Table()}{Blank()}WHERE {Column()} = {Value()}",
            };
            if (rng.Next(3) == 0) sql = Comment() + sql;
            if (rng.Next(3) == 0) sql = $"SET NOCOUNT {Literal()};{Blank()}" + sql;
            if (rng.Next(4) == 0) sql += $";{Blank()}{Select(0)}";
            if (rng.Next(6) == 0) sql = sql[..rng.Next(1, sql.Length)];

            var summary = Summary(sql, dialect);
            Assert.False(summary.Contains("SECRET", StringComparison.Ordinal), $"{summary}\n<- {sql}");
            if (summary.Contains(' ')) named++;
        }
        Assert.True(named > 4_000, $"Only {named} statements kept a table name; the test proves little.");
    }
}
