using System.Text;
using ClickToHandler.AspNetCore.Export;

namespace ClickToHandler.AspNetCore.Tests;

public class SqlSummaryTests
{
    [Theory]
    [InlineData("SELECT p.id FROM products AS p WHERE p.sku = @p0", "SELECT products")]
    [InlineData("INSERT INTO \"audit_logs\" (a) VALUES ($1);\nINSERT INTO products (sku) VALUES ($2)", "INSERT audit_logs products")]
    [InlineData("UPDATE users SET name = $1 WHERE id = $2", "UPDATE users")]
    [InlineData("DELETE FROM refresh_tokens WHERE expires < now()", "DELETE refresh_tokens")]
    [InlineData("WITH recent AS (SELECT 1) SELECT * FROM orders o JOIN customers c ON c.id = o.customer_id", "WITH orders customers")]
    [InlineData("SELECT o.id FROM public.\"Orders\" AS o", "SELECT public.Orders")]
    [InlineData("SELECT 1", "SELECT")]
    [InlineData("VACUUM", "SQL")]
    public void Keeps_only_operation_and_tables(string sql, string expected) =>
        Assert.Equal(expected, SqlSummary.Summarize(sql));

    [Theory]
    [InlineData("SELECT * FROM t WHERE note = 'from secret_table'")]
    [InlineData("SELECT * FROM t -- join secret_table\n")]
    [InlineData("SELECT * FROM t /* from secret_table */")]
    public void Words_inside_literals_and_comments_never_appear(string sql)
    {
        var summary = SqlSummary.Summarize(sql);

        Assert.Equal("SELECT t", summary);
        Assert.DoesNotContain("secret", summary);
    }

    // Fail closed: when the text has constructs the summarizer cannot read reliably, keep only the operation.
    [Theory]
    [InlineData(@"INSERT INTO notes VALUES (E'it\'s from Alice')", "INSERT")]
    [InlineData("SELECT $$ from secret_table $$ FROM t", "SELECT")]
    [InlineData("SELECT $body$ join secret_table $body$ FROM t", "SELECT")]
    [InlineData("SELECT * FROM t WHERE a = 'unterminated from secret_table", "SELECT")]
    [InlineData("SELECT * FROM t /* unterminated from secret_table", "SELECT")]
    [InlineData("vacuum from secret_table", "SQL")]
    public void Unreliable_text_yields_only_the_operation(string sql, string expected)
    {
        var summary = SqlSummary.Summarize(sql);

        Assert.Equal(expected, summary);
        Assert.DoesNotContain("secret", summary);
        Assert.DoesNotContain("Alice", summary);
    }

    [Fact]
    public void Positional_parameters_are_not_mistaken_for_dollar_quotes() =>
        Assert.Equal("SELECT products", SqlSummary.Summarize("SELECT name FROM products WHERE sku = $1 AND id = $2"));

    [Theory]
    [InlineData("SELECT sum(total) FROM orders WHERE day BETWEEN @from AND @to", "SELECT orders")]
    [InlineData("SELECT sum(total) FROM orders WHERE day BETWEEN :from AND :to", "SELECT orders")]
    [InlineData("SELECT id FROM orders WHERE day>=@from ORDER BY id", "SELECT orders")]
    [InlineData("INSERT INTO moves (origin, target) VALUES (@from, @into)", "INSERT moves")]
    [InlineData("SELECT id FROM (SELECT @from AS day) d JOIN orders o ON true", "SELECT orders")]
    [InlineData("SELECT id FROM orders WHERE (@update IS NULL OR note = @update)", "SELECT orders")]
    [InlineData("SELECT id FROM orders WHERE note = @1st AND day = @period.from", "SELECT orders")]
    [InlineData("SELECT day::date FROM orders WHERE tags @> :tags AND note @@to_tsquery(:join)", "SELECT orders")]
    [InlineData("SELECT days[1:2] FROM orders", "SELECT orders")]
    public void A_parameter_with_the_name_of_a_keyword_is_not_read_as_one(string sql, string expected) =>
        Assert.Equal(expected, SqlSummary.Summarize(sql));

    [Theory]
    [InlineData("SELECT \"valid from \" , 'alice@example.com' AS \"email\" FROM users", "SELECT users")]
    [InlineData("UPDATE users SET \"last update \" = 'hunter2' WHERE \"id\" = 1", "UPDATE users")]
    [InlineData("SELECT \"valid from \" /* hunter2 */ , \"id\" FROM users", "SELECT users")]
    [InlineData("SELECT \"valid from \" , $$hunter2$$ AS \"pw\" FROM users", "SELECT")]
    [InlineData("SELECT $a1$ sent from hunter2 $a1$ FROM users", "SELECT")]
    [InlineData("SELECT $é$ sent from hunter2 $é$ FROM users", "SELECT")]
    [InlineData("SELECT 1 FROM users /* a /* b */ sent from hunter2 */", "SELECT users")]
    [InlineData("SELECT \"it's\" FROM users WHERE a = ' from hunter2 ' AND \"b's\" = 1", "SELECT users")]
    [InlineData("SELECT 1 /* it's */ FROM t WHERE x = 'from hunter2'", "SELECT t")]
    [InlineData(@"SELECT * FROM users WHERE name = 'x\' OR note = ' from hunter2 '", "SELECT")]
    [InlineData("SELECT \"a\"\"b from \" , 'hunter2' FROM users", "SELECT users")]
    [InlineData("INSERT INTO products (sku) VALUES ($1) ON CONFLICT (sku) DO UPDATE SET name = $2", "INSERT products")]
    [InlineData("SELECT id FROM jobs WHERE done = false FOR UPDATE SKIP LOCKED", "SELECT jobs")]
    [InlineData("SELECT id FROM jobs FOR NO KEY UPDATE NOWAIT", "SELECT jobs")]
    [InlineData("MERGE INTO stock s USING changes c ON s.id = c.id WHEN MATCHED THEN UPDATE SET n = c.n", "MERGE stock")]
    [InlineData("WITH u AS (UPDATE a SET x = 1 RETURNING *) INSERT INTO b SELECT * FROM u", "WITH a b u")]
    [InlineData("SELECT EXTRACT(YEAR FROM created_at) FROM orders", "SELECT orders")]
    [InlineData("SELECT TRIM(BOTH 'x' FROM (SELECT name FROM people)) FROM orders", "SELECT people orders")]
    [InlineData("SELECT a FROM orders WHERE b IS NOT DISTINCT FROM c", "SELECT orders")]
    [InlineData("DELETE FROM ONLY events WHERE id = 1", "DELETE events")]
    [InlineData("SELECT * FROM a JOIN LATERAL (SELECT * FROM b) x ON true", "SELECT a b")]
    [InlineData("SELECT x FROM foo$bar WHERE id = $1", "SELECT foo$bar")]
    [InlineData("SELECT * FROM \"my table\" JOIN \"Weird\"\"Name\" ON true", "SELECT my table Weird\"Name")]
    [InlineData("-- orders page\n\nSELECT o.\"Id\" FROM \"Orders\" AS o", "SELECT Orders")]
    [InlineData("/* a /* b */ c */ UPDATE users SET a = 1", "UPDATE users")]
    [InlineData("SELECT $🚀$ sent from hunter2 $🚀$ FROM users", "SELECT")]
    [InlineData("UPDATE x\u0301from SET a = 1", "UPDATE x\u0301from")]
    [InlineData("SELECT $\u00a0$ from hunter2 $\u00a0$ FROM users", "SELECT")]
    [InlineData("SELECT * FROM t LIMIT 1_000", "SELECT t")]
    [InlineData("SELECT 0xFF FROM t", "SELECT t")]
    [InlineData("SELECT 0o17 FROM t", "SELECT t")]
    [InlineData("SELECT 0b101 FROM t", "SELECT t")]
    public void Postgres_lexical_and_table_rules(string sql, string expected) =>
        Assert.Equal(expected, SqlSummary.Summarize(sql));

    [Fact]
    public void Secrets_in_literals_comments_dollar_quotes_and_columns_never_leak_across_20000_statements()
    {
        var rng = new Random(2026);
        string[] soupParts =
        [
            "SECRET", " from SECRET ", " update SECRET ", " join SECRET ", " into SECRET ",
            "''", "\"\"", "\"", "--", "/*", "*/", "$$", "$a1$", "$é$", "$1", "\\",
            "é", "\n", ";", " ", "(", ")", "E'", "it's", "from ", "update ",
        ];
        string[] tables = ["users", "orders", "\"Orders\"", "public.\"Audit Logs\"", "app.items", "foo$bar", "\"we\"\"ird\"", "größe", "a.b.c"];

        string Soup(params string[] ban)
        {
            var sb = new StringBuilder();
            var count = rng.Next(1, 6);
            for (var i = 0; i < count; i++)
            {
                var part = soupParts[rng.Next(soupParts.Length)];
                var ok = true;
                for (var b = 0; b < ban.Length; b++)
                    if (part.Contains(ban[b], StringComparison.Ordinal)) { ok = false; break; }
                if (ok) sb.Append(part);
            }
            sb.Append("SECRET");
            return sb.ToString();
        }

        string Literal()
        {
            var roll = rng.Next(100);
            if (roll < 60) return "'" + Soup().Replace("'", "''").Replace("\\", "") + "'";
            if (roll < 70) return "'" + Soup().Replace("'", "''") + "\\'";
            if (roll < 80) return "E'" + Soup().Replace("\\", "").Replace("'", "\\'") + "'";
            if (roll < 88)
            {
                string[] prefixes = ["B'", "X'", "N'", "U&'"];
                return prefixes[rng.Next(prefixes.Length)] + Soup().Replace("'", "''").Replace("\\", "") + "'";
            }
            string[] tags = ["", "a", "a1", "_x9", "é", "tag"];
            var tag = tags[rng.Next(tags.Length)];
            return $"${tag}${Soup("$")}${tag}$";
        }

        string Comment()
        {
            if (rng.Next(10) < 4)
            {
                string[] ends = ["\n", "\r", "\r\n"];
                return "--" + Soup("\n", "\r") + ends[rng.Next(ends.Length)];
            }
            var body = Soup("/*", "*/");
            if (rng.Next(10) < 5) return $"/*{body}*/";
            return $"/*{body}/*{Soup("/*", "*/")}*/{Soup("/*", "*/")}*/";
        }

        string Column() =>
            rng.Next(10) < 6
                ? "\"" + Soup().Replace("\"", "\"\"") + "\""
                : "SECRET_" + (rng.Next(3) switch { 0 => "a", 1 => "b$c", _ => "é" });

        string Blank() => rng.Next(6) switch
        {
            0 or 1 => " ",
            2 => "\n",
            3 => "\t",
            4 => " " + Comment() + " ",
            _ => Comment(),
        };

        string Value() => rng.Next(6) switch
        {
            0 or 1 => Literal(),
            2 => Column(),
            3 => "$" + rng.Next(1, 10),
            4 => "42",
            _ => "1e5",
        };

        string Table() => tables[rng.Next(tables.Length)];

        string Select(int depth)
        {
            var sb = new StringBuilder();
            sb.Append("SELECT").Append(Blank()).Append(Column());
            if (rng.Next(2) == 0) sb.Append(", ").Append(Value());
            if (rng.Next(5) == 0) sb.Append(", EXTRACT(YEAR FROM ").Append(Column()).Append(')');
            if (rng.Next(6) == 0) sb.Append(", TRIM(BOTH 'SECRET' FROM ").Append(Column()).Append(')');
            if (rng.Next(6) == 0) sb.Append(", SUBSTRING(").Append(Column()).Append(" FROM 1 FOR 2)");
            if (rng.Next(6) == 0) sb.Append(", OVERLAY(").Append(Column()).Append(" PLACING 'SECRET' FROM 1)");
            if (rng.Next(6) == 0) sb.Append(", ").Append(Column()).Append(" IS NOT DISTINCT FROM ").Append(Column());
            sb.Append(Blank()).Append("FROM").Append(Blank());
            if (depth == 0 && rng.Next(4) == 0)
                sb.Append('(').Append(Select(1)).Append(") q");
            else
            {
                if (rng.Next(5) == 0) sb.Append("ONLY ");
                sb.Append(Table());
            }
            if (rng.Next(2) == 0)
            {
                sb.Append(Blank()).Append(rng.Next(2) == 0 ? "JOIN" : "LEFT JOIN").Append(Blank());
                if (rng.Next(4) == 0) sb.Append("LATERAL (").Append(Select(1)).Append(") l ON true");
                else sb.Append(Table()).Append(" ON true");
            }
            if (rng.Next(3) != 0)
                sb.Append(Blank()).Append("WHERE").Append(Blank()).Append(Column()).Append(" = ").Append(Value());
            if (rng.Next(4) == 0) sb.Append(" FOR UPDATE SKIP LOCKED");
            return sb.ToString();
        }

        for (var i = 0; i < 20_000; i++)
        {
            var sql = rng.Next(5) switch
            {
                0 or 1 => Select(0),
                2 => $"INSERT INTO{Blank()}{Table()} ({Column()}){Blank()}VALUES ({Value()}, {Value()})"
                     + (rng.Next(2) == 0 ? "" : $" ON CONFLICT ({Column()}) DO UPDATE SET {Column()} = {Value()}"),
                3 => $"UPDATE{Blank()}{Table()}{Blank()}SET{Blank()}{Column()} = {Value()}{Blank()}WHERE {Column()} = {Value()}",
                _ => $"DELETE FROM{Blank()}{(rng.Next(3) == 0 ? "ONLY " : "")}{Table()}{Blank()}WHERE {Column()} = {Value()}",
            };

            if (rng.Next(3) == 0) sql = Comment() + sql;
            if (rng.Next(5) == 0) sql = sql[..rng.Next(1, sql.Length)];

            var summary = SqlSummary.Summarize(sql);
            Assert.DoesNotContain("SECRET", summary, StringComparison.Ordinal);
        }
    }
}
