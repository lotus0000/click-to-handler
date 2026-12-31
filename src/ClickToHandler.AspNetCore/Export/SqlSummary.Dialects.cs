using System.Text;

namespace ClickToHandler.AspNetCore.Export;

/// <summary>
/// The same for the other databases. They have a reader of their own, so that nothing here can change what PostgreSQL
/// statements give. Where a text means different things to different servers or settings of one dialect (a backslash before
/// a quote, a comment in a comment), it counts as unreadable: a wrong guess could take the inside of a literal for a name.
/// </summary>
internal static partial class SqlSummary
{
    private const int MaxTables = 4;

    public static string Summarize(string sql, SqlDialect dialect) =>
        dialect == SqlDialect.Postgres ? Summarize(sql) : new DialectReader(sql, dialect).Summarize();

    /// <summary>For a command whose text is the name of a stored procedure.</summary>
    public static string SummarizeProcedure(string text, SqlDialect dialect) => new DialectReader(text, dialect).SummarizeProcedure();

    private ref struct DialectReader(ReadOnlySpan<char> sql, SqlDialect dialect)
    {
        private readonly ReadOnlySpan<char> _sql = sql;
        private int _pos;
        // The current token. A parameter is Other, with its whole name, so that @from is not the word FROM.
        private TokenKind _kind;
        private ReadOnlySpan<char> _text;
        private char _closing;

        public string SummarizeProcedure()
        {
            var operation = dialect == SqlDialect.SqlServer ? "EXEC" : "CALL";
            Next();
            var name = ReadName();
            if (IsSymbol(';')) // "dbo.P;1" is the first of several procedures with one name
            {
                Next();
                if (_kind == TokenKind.Other && _text.Length > 0 && IsAsciiDigit(_text[0])) Next();
            }
            return name is null || _kind != TokenKind.End ? operation : $"{operation} {name}";
        }

        public string Summarize()
        {
            Next();
            while (IsSymbol(';')) Next();
            // EF Core sends settings before a write.
            while (IsWord("SET") || dialect == SqlDialect.SqlServer && IsWord("DECLARE")) SkipToNextStatement();

            var head = _kind == TokenKind.Word ? Operation() : null;
            if (head is null) return "SQL";
            if (head is "EXEC" or "CALL") return ReadCall(head);

            var tables = new List<string>(MaxTables);
            // What UPDATE and DELETE name can be an alias that only a later FROM explains.
            string? target = null;
            ulong fromFuncMask = 0;
            var depth = 0;
            bool atStart = true, wasDistinct = false, wasFromFunc = false;

            while (_kind != TokenKind.End)
            {
                if (_kind == TokenKind.Unreadable) return head;
                if (_kind == TokenKind.Word)
                {
                    var changes = atStart && (IsWord("UPDATE") || IsWord("DELETE"));
                    if (changes || atStart && (IsWord("INSERT") || IsWord("MERGE") || IsWord("REPLACE")))
                    {
                        Next();
                        SkipModifiers();
                        var name = ReadName();
                        if (_kind == TokenKind.Unreadable) return head;
                        target = changes ? name : null;
                        Add(tables, name);
                    }
                    else if (IsWord("JOIN") || IsWord("INTO")
                        || IsWord("FROM") && !wasDistinct && !(depth is > 0 and <= 64 && (fromFuncMask & (1UL << (depth - 1))) != 0))
                    {
                        Next();
                        while (IsWord("ONLY") || IsWord("LATERAL")) Next();
                        var isRowFunction = IsRowFunction();
                        var name = IsWord("OUTFILE") || IsWord("DUMPFILE") ? null : ReadName();
                        if (IsWord("AS")) Next();
                        if (_kind == TokenKind.Unreadable) return head;
                        if (isRowFunction && IsSymbol('(')) name = null;
                        if (name is not null && target is not null && _kind is TokenKind.Word or TokenKind.Quoted
                            && target.Equals(Unquoted(), StringComparison.OrdinalIgnoreCase))
                        {
                            Resolve(tables, target, name);
                            target = null;
                        }
                        Add(tables, name);
                    }
                    else
                    {
                        wasDistinct = IsWord("DISTINCT");
                        wasFromFunc = IsWord("TRIM") || IsWord("EXTRACT") || IsWord("OVERLAY") || IsWord("SUBSTRING") || IsWord("SUBSTR") || IsWord("MID");
                        atStart = false;
                        Next();
                        continue;
                    }
                    atStart = wasDistinct = wasFromFunc = false;
                    continue; // the token after the name is still to be read
                }

                atStart = false;
                if (IsSymbol('('))
                {
                    if (++depth <= 64)
                    {
                        var bit = 1UL << (depth - 1);
                        fromFuncMask = wasFromFunc ? fromFuncMask | bit : fromFuncMask & ~bit;
                    }
                    atStart = true;
                }
                else if (IsSymbol(')'))
                {
                    if (depth > 0) depth--;
                    atStart = true;
                }
                else if (IsSymbol(';'))
                {
                    target = null;
                    atStart = true;
                }
                wasDistinct = wasFromFunc = false;
                Next();
            }
            return tables.Count == 0 ? head : $"{head} {string.Join(' ', tables)}";
        }

        private static void Add(List<string> tables, string? name)
        {
            if (name is not null && tables.Count < MaxTables && !tables.Contains(name)) tables.Add(name);
        }

        private static void Resolve(List<string> tables, string alias, string name)
        {
            var index = tables.IndexOf(alias);
            if (index < 0) return;
            if (tables.Contains(name)) tables.RemoveAt(index);
            else tables[index] = name;
        }

        // EXEC and CALL: only the name. An argument of EXEC can be a literal without quotes.
        private string ReadCall(string operation)
        {
            Next();
            if (_kind == TokenKind.Other && _text.Length > 1 && _text[0] == '@') // EXEC @result = dbo.P
            {
                Next();
                if (!IsSymbol('=')) return operation;
                Next();
            }
            return !IsWord("AS") && ReadName() is { } name && _kind != TokenKind.Unreadable ? $"{operation} {name}" : operation;
        }

        // To the next ";", or to a statement that follows without one, as T-SQL allows.
        private void SkipToNextStatement()
        {
            var depth = 0;
            for (Next(); _kind is not (TokenKind.End or TokenKind.Unreadable); Next())
            {
                if (IsSymbol('(')) depth++;
                else if (IsSymbol(')')) depth--;
                else if (depth > 0) continue;
                else if (IsSymbol(';'))
                {
                    while (IsSymbol(';')) Next();
                    return;
                }
                else if (IsWord("SELECT") || IsWord("INSERT") || IsWord("UPDATE") || IsWord("DELETE") || IsWord("MERGE") || IsWord("EXEC") || IsWord("EXECUTE")) return;
            }
        }

        // Between the operation and its table.
        private void SkipModifiers()
        {
            while (_kind == TokenKind.Word)
            {
                if (IsWord("TOP"))
                {
                    Next();
                    if (IsSymbol('('))
                    {
                        var depth = 0;
                        do
                        {
                            if (IsSymbol('(')) depth++;
                            else if (IsSymbol(')')) depth--;
                            Next();
                        }
                        while (depth > 0 && _kind is not (TokenKind.End or TokenKind.Unreadable));
                    }
                    else if (_kind == TokenKind.Other) Next();
                    if (IsWord("PERCENT")) Next();
                }
                else if (IsWord("OR")) // SQLite: INSERT OR REPLACE
                {
                    Next();
                    if (_kind == TokenKind.Word) Next();
                }
                else if (IsWord("INTO") || IsWord("FROM") || IsWord("ONLY") || IsWord("IGNORE") || IsWord("QUICK")
                    || IsWord("LOW_PRIORITY") || IsWord("HIGH_PRIORITY") || IsWord("DELAYED")) Next();
                else return;
            }
        }

        /// <summary>The name at the current token with its parts, or null. The token after it is then the current one.</summary>
        private string? ReadName()
        {
            if (_kind is not (TokenKind.Word or TokenKind.Quoted) || IsWord("SELECT") || IsWord("VALUES") || IsWord("SET")) return null;
            var name = Unquoted();
            Next();
            while (IsSymbol('.'))
            {
                var dots = ".";
                Next();
                if (IsSymbol('.')) // shop..Orders
                {
                    dots = "..";
                    Next();
                }
                if (_kind is not (TokenKind.Word or TokenKind.Quoted)) break;
                name = string.Concat(name, dots, Unquoted());
                Next();
            }
            return name;
        }

        // Functions of the database that return rows, and that EF Core uses for lists of values.
        private readonly bool IsRowFunction() =>
            IsWord("OPENJSON") || IsWord("STRING_SPLIT") || IsWord("GENERATE_SERIES") || IsWord("OPENXML") || IsWord("OPENROWSET") || IsWord("OPENQUERY")
            || IsWord("OPENDATASOURCE") || IsWord("JSON_EACH") || IsWord("JSON_TREE") || IsWord("JSON_TABLE");

        private readonly string? Operation() => dialect switch
        {
            SqlDialect.SqlServer when IsWord("EXEC") || IsWord("EXECUTE") => "EXEC",
            SqlDialect.MySql or SqlDialect.Sqlite when IsWord("REPLACE") => "REPLACE",
            _ => OperationOf(_text),
        };

        private readonly bool IsWord(string word) => _kind == TokenKind.Word && _text.Equals(word, StringComparison.OrdinalIgnoreCase);

        private readonly bool IsSymbol(char symbol) => _kind == TokenKind.Other && _text.Length == 1 && _text[0] == symbol;

        private readonly string Unquoted()
        {
            if (_kind != TokenKind.Quoted || !_text.Contains(_closing)) return _text.ToString();
            var name = new StringBuilder(_text.Length);
            for (var i = 0; i < _text.Length; i++)
            {
                name.Append(_text[i]);
                if (_text[i] == _closing) i++; // written twice
            }
            return name.ToString();
        }

        private void Next()
        {
            if (_kind != TokenKind.Unreadable) _kind = Read(); // nothing after an unreadable place can be trusted
            if (_kind is TokenKind.Unreadable or TokenKind.End) _text = default;
        }

        private readonly char Peek(int offset = 1) => _pos + offset < _sql.Length ? _sql[_pos + offset] : '\0';

        private TokenKind Read()
        {
            while (_pos < _sql.Length)
            {
                var c = _sql[_pos];
                if (c == ' ' || (uint)(c - '\t') <= 4) { _pos++; continue; }

                if (IsIdentStart(c) || c == '#' && dialect == SqlDialect.SqlServer) return ReadWord();
                if (IsAsciiDigit(c)) return ReadNumberToken();

                switch (c)
                {
                    case '\'':
                        return ReadLiteral(c);
                    case '"' when dialect == SqlDialect.MySql:
                        return ReadLiteral(c);
                    case '"':
                        return ReadQuotedName('"', canDouble: true);
                    case '`' when dialect is SqlDialect.MySql or SqlDialect.Sqlite:
                        return ReadQuotedName('`', canDouble: true);
                    case '[' when dialect == SqlDialect.SqlServer:
                        return ReadQuotedName(']', canDouble: true);
                    case '[' when dialect == SqlDialect.Sqlite:
                        return ReadQuotedName(']', canDouble: false);
                    case '[' or ']' or '`':
                        return TokenKind.Unreadable;
                    case '#' when dialect == SqlDialect.MySql:
                        if (!SkipLineComment()) return TokenKind.Unreadable;
                        continue;
                    case '#':
                        return TokenKind.Unreadable;
                    case '-' when Peek() == '-':
                        if (dialect == SqlDialect.MySql && _pos + 2 < _sql.Length && Peek(2) > ' ')
                        {
                            // Two minus signs there. Before a letter more likely a comment that the server will refuse.
                            if (IsIdentStart(Peek(2))) return TokenKind.Unreadable;
                            break;
                        }
                        if (!SkipLineComment()) return TokenKind.Unreadable;
                        continue;
                    case '/' when Peek() == '*':
                        if (!SkipComment()) return TokenKind.Unreadable;
                        continue;
                    case '/' when Peek() == '/' && dialect == SqlDialect.Standard:
                        return TokenKind.Unreadable;
                    case ':' when Peek() == ':':
                        _text = _sql.Slice(_pos, 2);
                        _pos += 2;
                        return TokenKind.Other;
                    case '$' when dialect == SqlDialect.Standard:
                        return ReadDollarToken();
                    case '$' when dialect == SqlDialect.MySql && Peek() == '$':
                        return TokenKind.Unreadable;
                    case '@' or ':' or '$' or '?':
                        return ReadParameter();
                }
                _text = _sql.Slice(_pos++, 1);
                return TokenKind.Other;
            }
            return TokenKind.End;
        }

        private TokenKind ReadNumberToken()
        {
            var pos = _pos;
            var kind = ReadNumber(_sql, ref pos, out _);
            _text = _sql[_pos..pos];
            _pos = pos;
            return kind;
        }

        private TokenKind ReadDollarToken()
        {
            var pos = _pos;
            var kind = ReadDollar(_sql, ref pos, out _);
            _text = _sql[_pos..pos];
            _pos = pos;
            return kind;
        }

        private readonly bool IsNamePart(char c) => IsIdentContinue(c) || dialect == SqlDialect.SqlServer && c is '@' or '#';

        private TokenKind ReadWord()
        {
            var start = _pos++;
            while (_pos < _sql.Length && IsNamePart(_sql[_pos])) _pos++;
            _text = _sql[start.._pos];
            // E'it\'s' and Oracle's q'[it's]' have rules of their own for the end of the literal.
            return dialect == SqlDialect.Standard && _pos < _sql.Length && _sql[_pos] == '\''
                && (IsText("E") || IsText("Q") || IsText("NQ")) ? TokenKind.Unreadable : TokenKind.Word;
        }

        private readonly bool IsText(string text) => _text.Equals(text, StringComparison.OrdinalIgnoreCase);

        private TokenKind ReadParameter()
        {
            var start = _pos++;
            while (_pos < _sql.Length && (IsNamePart(_sql[_pos]) || _sql[_pos] == '@')) _pos++;
            _text = _sql[start.._pos];
            // SQLite reads $a(anything) as one name.
            return dialect == SqlDialect.Sqlite && _text.Length > 1 && _pos < _sql.Length && _sql[_pos] == '(' ? TokenKind.Unreadable : TokenKind.Other;
        }

        private TokenKind ReadLiteral(char quote)
        {
            var hasEscapes = dialect is SqlDialect.MySql or SqlDialect.Standard;
            for (_pos++; _pos < _sql.Length; _pos++)
            {
                var c = _sql[_pos];
                if (c == '\\' && hasEscapes)
                {
                    // It escapes the quote or is an ordinary character: with MySQL a setting of the server decides.
                    if (Peek() == quote) return TokenKind.Unreadable;
                    if (Peek() == '\\') _pos++;
                }
                else if (c == quote)
                {
                    _pos++;
                    if (_pos < _sql.Length && _sql[_pos] == quote) continue;
                    _text = default;
                    return TokenKind.Other;
                }
            }
            return TokenKind.Unreadable;
        }

        private TokenKind ReadQuotedName(char closing, bool canDouble)
        {
            _closing = closing;
            var start = ++_pos;
            for (; _pos < _sql.Length; _pos++)
            {
                var c = _sql[_pos];
                if (c == '\\' && closing == '"' && dialect == SqlDialect.Standard && Peek() == '"') return TokenKind.Unreadable; // a literal in some databases
                if (c != closing) continue;
                if (canDouble && Peek() == closing) { _pos++; continue; }
                _text = _sql[start.._pos++];
                return _text.Length > 0 ? TokenKind.Quoted : TokenKind.Unreadable;
            }
            return TokenKind.Unreadable;
        }

        // Databases do not agree on whether a carriage return alone ends the line.
        private bool SkipLineComment()
        {
            for (; _pos < _sql.Length && _sql[_pos] != '\n'; _pos++)
                if (_sql[_pos] == '\r' && _pos + 1 < _sql.Length && Peek() != '\n') return false;
            return true;
        }

        private bool SkipComment()
        {
            if (dialect == SqlDialect.SqlServer) return SkipBlockComment(_sql, ref _pos); // nested, like PostgreSQL
            var body = _sql[(_pos + 2)..];
            var length = body.IndexOf("*/");
            if (length < 0) return false;
            body = body[..length];
            _pos += length + 4;
            if (dialect == SqlDialect.Sqlite) return true;
            if (body.Contains("/*", StringComparison.Ordinal)) return false;
            // MySQL and MariaDB run what is in /*! */, and read literals in hints, so the first */ need not be the end.
            return dialect != SqlDialect.MySql
                || !(body.StartsWith("!") || body.StartsWith("M!") || body.StartsWith("+") && body.IndexOfAny('\'', '"') >= 0);
        }
    }
}
