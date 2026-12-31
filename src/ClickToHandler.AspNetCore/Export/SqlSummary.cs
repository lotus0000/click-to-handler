using System.Text;

namespace ClickToHandler.AspNetCore.Export;

/// <summary>
/// Reduces PostgreSQL SQL to its operation and table names; literals, comments, parameters and columns never survive.
/// Tokenizes per PostgreSQL chapter 4.1 and fails closed (operation only) on unreadable constructs.
/// </summary>
internal static partial class SqlSummary
{
    private enum TokenKind { End, Word, Quoted, Other, Unreadable }

    public static string Summarize(string sql)
    {
        var span = sql.AsSpan();
        var pos = 0;

        var kind = NextToken(span, ref pos, out var text);
        var head = kind == TokenKind.Word ? OperationOf(text) : null;
        if (head is null) return "SQL";

        string? t0 = null, t1 = null, t2 = null, t3 = null;
        var tableCount = 0;
        ulong fromFuncMask = 0;
        var parenDepth = 0;
        var prevAllowsUpdate = true;
        var prevWasDistinct = false;
        var prevWasFromFunc = false;

        while (kind != TokenKind.End)
        {
            if (kind == TokenKind.Unreadable) return head;

            if (kind == TokenKind.Word)
            {
                var isTable = text.Length switch
                {
                    4 when text.Equals("FROM", StringComparison.OrdinalIgnoreCase) => !prevWasDistinct && !(parenDepth > 0 && parenDepth <= 64 && (fromFuncMask & (1UL << (parenDepth - 1))) != 0),
                    4 => text.Equals("JOIN", StringComparison.OrdinalIgnoreCase) || text.Equals("INTO", StringComparison.OrdinalIgnoreCase),
                    6 => prevAllowsUpdate && text.Equals("UPDATE", StringComparison.OrdinalIgnoreCase),
                    _ => false,
                };
                if (isTable)
                {
                    do { kind = NextToken(span, ref pos, out text); }
                    while (kind == TokenKind.Word && (text.Equals("ONLY", StringComparison.OrdinalIgnoreCase) || text.Equals("LATERAL", StringComparison.OrdinalIgnoreCase)));
                    if (kind == TokenKind.Unreadable) return head;

                    if (kind is TokenKind.Word or TokenKind.Quoted)
                    {
                        var name = FormatIdent(kind, text);
                        while ((kind = NextToken(span, ref pos, out text)) == TokenKind.Other && text.Length == 1 && text[0] == '.')
                        {
                            kind = NextToken(span, ref pos, out text);
                            if (kind is TokenKind.Word or TokenKind.Quoted) name = string.Concat(name, ".", FormatIdent(kind, text));
                            else break;
                        }
                        if (kind == TokenKind.Unreadable) return head;
                        if (tableCount < 4 && name != t0 && name != t1 && name != t2 && name != t3)
                        {
                            if (tableCount == 0) t0 = name;
                            else if (tableCount == 1) t1 = name;
                            else if (tableCount == 2) t2 = name;
                            else t3 = name;
                            tableCount++;
                        }
                    }
                    prevAllowsUpdate = prevWasDistinct = prevWasFromFunc = false;
                    continue;
                }

                prevAllowsUpdate = false;
                prevWasDistinct = text.Length == 8 && text.Equals("DISTINCT", StringComparison.OrdinalIgnoreCase);
                prevWasFromFunc = text.Length is 4 or 7 or 9 && IsFromFunc(text);
            }
            else if (kind == TokenKind.Other && text.Length == 1)
            {
                var ch = text[0];
                if (ch == '(')
                {
                    if (++parenDepth <= 64)
                    {
                        var bit = 1UL << (parenDepth - 1);
                        fromFuncMask = prevWasFromFunc ? fromFuncMask | bit : fromFuncMask & ~bit;
                    }
                    prevAllowsUpdate = true;
                }
                else if (ch == ')')
                {
                    if (parenDepth > 0)
                    {
                        if (parenDepth <= 64) fromFuncMask &= ~(1UL << (parenDepth - 1));
                        parenDepth--;
                    }
                    prevAllowsUpdate = true;
                }
                else prevAllowsUpdate = ch == ';';
                prevWasDistinct = prevWasFromFunc = false;
            }
            else
            {
                prevAllowsUpdate = prevWasDistinct = prevWasFromFunc = false;
            }

            kind = NextToken(span, ref pos, out text);
        }

        return tableCount switch
        {
            0 => head,
            1 => string.Concat(head, " ", t0),
            2 => string.Concat(head, " ", t0, " ", t1),
            3 => $"{head} {t0} {t1} {t2}",
            _ => $"{head} {t0} {t1} {t2} {t3}",
        };
    }

    private static TokenKind NextToken(ReadOnlySpan<char> sql, ref int pos, out ReadOnlySpan<char> text)
    {
        var len = sql.Length;
        while (pos < len)
        {
            var c = sql[pos];
            if (c == ' ' || (uint)(c - '\t') <= 4) { pos++; continue; }

            if (IsIdentStart(c))
            {
                var start = pos++;
                while (pos < len && IsIdentContinue(sql[pos])) pos++;
                text = sql[start..pos];
                if (text.Length == 1 && pos < len)
                {
                    var u = (char)(text[0] & ~0x20);
                    if (sql[pos] == '\'')
                    {
                        if (u == 'E') { text = default; return TokenKind.Unreadable; }
                        if (u is 'B' or 'X' or 'N') return ReadSingleQuoted(sql, ref pos, out text);
                    }
                    else if (u == 'U' && sql[pos] == '&' && pos + 1 < len && sql[pos + 1] == '\'')
                    {
                        pos++;
                        return ReadSingleQuoted(sql, ref pos, out text);
                    }
                }
                return TokenKind.Word;
            }

            if (c == '\'') return ReadSingleQuoted(sql, ref pos, out text);
            if (c == '"') return ReadDoubleQuoted(sql, ref pos, out text);
            if (IsAsciiDigit(c)) return ReadNumber(sql, ref pos, out text);

            if (c == '-' && pos + 1 < len && sql[pos + 1] == '-')
            {
                pos += 2;
                while (pos < len && sql[pos] != '\n' && sql[pos] != '\r') pos++;
                continue;
            }

            if (c == '/' && pos + 1 < len && sql[pos + 1] == '*')
            {
                if (!SkipBlockComment(sql, ref pos)) { text = default; return TokenKind.Unreadable; }
                continue;
            }

            if (c == '$') return ReadDollar(sql, ref pos, out text);

            // Npgsql reports "@from" and ":from" as the app wrote them. "::" is a cast, "@@" an operator.
            if (c is '@' or ':' && pos + 1 < len && IsParameterName(sql[pos + 1]) && (pos == 0 || sql[pos - 1] != c))
            {
                var start = pos++;
                while (pos < len && IsParameterName(sql[pos])) pos++;
                text = sql[start..pos];
                return TokenKind.Other;
            }

            text = sql.Slice(pos++, 1);
            return TokenKind.Other;
        }

        text = default;
        return TokenKind.End;
    }

    private static bool SkipBlockComment(ReadOnlySpan<char> sql, ref int pos)
    {
        pos += 2;
        var len = sql.Length;
        var depth = 1;
        while (pos < len && depth > 0)
        {
            var c = sql[pos];
            if (c == '/' && pos + 1 < len && sql[pos + 1] == '*') { depth++; pos += 2; }
            else if (c == '*' && pos + 1 < len && sql[pos + 1] == '/') { depth--; pos += 2; }
            else pos++;
        }
        return depth == 0;
    }

    private static TokenKind ReadSingleQuoted(ReadOnlySpan<char> sql, ref int pos, out ReadOnlySpan<char> text)
    {
        pos++;
        for (var len = sql.Length; pos < len; pos++)
        {
            var c = sql[pos];
            if (c == '\\' && pos + 1 < len && sql[pos + 1] == '\'') { text = default; return TokenKind.Unreadable; }
            if (c == '\'')
            {
                if (pos + 1 < len && sql[pos + 1] == '\'') { pos++; continue; }
                pos++;
                text = default;
                return TokenKind.Other;
            }
        }
        text = default;
        return TokenKind.Unreadable;
    }

    private static TokenKind ReadDoubleQuoted(ReadOnlySpan<char> sql, ref int pos, out ReadOnlySpan<char> text)
    {
        var start = ++pos;
        for (var len = sql.Length; pos < len; pos++)
        {
            if (sql[pos] == '"')
            {
                if (pos + 1 < len && sql[pos + 1] == '"') { pos++; continue; }
                text = sql[start..pos];
                pos++;
                return text.Length > 0 ? TokenKind.Quoted : TokenKind.Unreadable;
            }
        }
        text = default;
        return TokenKind.Unreadable;
    }

    private static TokenKind ReadDollar(ReadOnlySpan<char> sql, ref int pos, out ReadOnlySpan<char> text)
    {
        var len = sql.Length;
        var j = pos + 1;
        if (j < len && sql[j] == '$') { text = default; return TokenKind.Unreadable; }
        if (j < len && IsIdentStart(sql[j]))
        {
            j++;
            while (j < len && (IsIdentStart(sql[j]) || IsAsciiDigit(sql[j]))) j++;
            if (j < len && sql[j] == '$') { text = default; return TokenKind.Unreadable; }
        }
        var start = pos++;
        while (pos < len && IsAsciiDigit(sql[pos])) pos++;
        text = sql[start..pos];
        return TokenKind.Other;
    }

    private static TokenKind ReadNumber(ReadOnlySpan<char> sql, ref int pos, out ReadOnlySpan<char> text)
    {
        var start = pos;
        var len = sql.Length;
        if (sql[pos] == '0' && pos + 1 < len && sql[pos + 1] is 'x' or 'X' or 'o' or 'O' or 'b' or 'B')
        {
            var radix = sql[pos + 1] is 'x' or 'X' ? 16 : sql[pos + 1] is 'o' or 'O' ? 8 : 2;
            pos += 2;
            if (!ReadRadixDigits(sql, ref pos, radix)) { text = default; return TokenKind.Unreadable; }
        }
        else
        {
            if (!ReadRadixDigits(sql, ref pos, 10)) { text = default; return TokenKind.Unreadable; }
            if (pos < len && sql[pos] == '.' && (pos + 1 >= len || sql[pos + 1] != '.'))
            {
                pos++;
                if (pos < len && IsAsciiDigit(sql[pos]) && !ReadRadixDigits(sql, ref pos, 10))
                {
                    text = default;
                    return TokenKind.Unreadable;
                }
            }
            if (pos < len && (sql[pos] == 'e' || sql[pos] == 'E'))
            {
                pos++;
                if (pos < len && (sql[pos] == '+' || sql[pos] == '-')) pos++;
                if (!ReadRadixDigits(sql, ref pos, 10)) { text = default; return TokenKind.Unreadable; }
            }
        }
        if (pos < len && (IsIdentStart(sql[pos]) || IsAsciiDigit(sql[pos]) || sql[pos] == '$'))
        {
            text = default;
            return TokenKind.Unreadable;
        }
        text = sql[start..pos];
        return TokenKind.Other;
    }

    private static bool ReadRadixDigits(ReadOnlySpan<char> sql, ref int pos, int radix)
    {
        var len = sql.Length;
        if (pos >= len || !IsRadixDigit(sql[pos], radix)) return false;
        pos++;
        while (pos < len)
        {
            if (IsRadixDigit(sql[pos], radix)) { pos++; continue; }
            if (sql[pos] == '_' && pos + 1 < len && IsRadixDigit(sql[pos + 1], radix)) { pos += 2; continue; }
            break;
        }
        return true;
    }

    private static bool IsRadixDigit(char c, int radix) => radix switch
    {
        2 => c is '0' or '1',
        8 => (uint)(c - '0') <= 7,
        10 => (uint)(c - '0') <= 9,
        _ => (uint)(c - '0') <= 9 || (uint)(c - 'a') <= 5 || (uint)(c - 'A') <= 5,
    };

    private static string? OperationOf(ReadOnlySpan<char> word) => word.Length switch
    {
        4 when word.Equals("WITH", StringComparison.OrdinalIgnoreCase) => "WITH",
        4 when word.Equals("CALL", StringComparison.OrdinalIgnoreCase) => "CALL",
        5 when word.Equals("MERGE", StringComparison.OrdinalIgnoreCase) => "MERGE",
        6 when word.Equals("SELECT", StringComparison.OrdinalIgnoreCase) => "SELECT",
        6 when word.Equals("INSERT", StringComparison.OrdinalIgnoreCase) => "INSERT",
        6 when word.Equals("UPDATE", StringComparison.OrdinalIgnoreCase) => "UPDATE",
        6 when word.Equals("DELETE", StringComparison.OrdinalIgnoreCase) => "DELETE",
        _ => null,
    };

    private static bool IsFromFunc(ReadOnlySpan<char> word) => word.Length switch
    {
        4 => word.Equals("TRIM", StringComparison.OrdinalIgnoreCase),
        7 => word.Equals("EXTRACT", StringComparison.OrdinalIgnoreCase) || word.Equals("OVERLAY", StringComparison.OrdinalIgnoreCase),
        9 => word.Equals("SUBSTRING", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private static string FormatIdent(TokenKind kind, ReadOnlySpan<char> text)
    {
        if (kind != TokenKind.Quoted || !text.Contains('"')) return text.ToString();
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            sb.Append(text[i]);
            if (text[i] == '"' && i + 1 < text.Length && text[i + 1] == '"') i++;
        }
        return sb.ToString();
    }

    private static bool IsAsciiDigit(char c) => (uint)(c - '0') <= 9;
    private static bool IsIdentStart(char c) => (uint)(c - 'A') <= 25 || (uint)(c - 'a') <= 25 || c == '_' || c > 127;
    private static bool IsIdentContinue(char c) => IsIdentStart(c) || IsAsciiDigit(c) || c == '$';
    private static bool IsParameterName(char c) => IsIdentStart(c) || IsAsciiDigit(c) || c == '.';
}
