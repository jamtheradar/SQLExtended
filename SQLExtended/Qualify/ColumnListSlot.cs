using Microsoft.SqlServer.TransactSql.ScriptDom;
using System;
using System.Collections.Generic;
using System.IO;

namespace SQLExtended.Qualify;

internal enum ColumnListKind
{
    /// <summary><c>INSERT [INTO] t (</c> — the target's own columns, bare.</summary>
    InsertColumns,

    /// <summary><c>GROUP BY</c>, <c>ORDER BY</c> or <c>PARTITION BY</c> — the query's tables' columns, prefixed.</summary>
    QueryList
}

/// <summary>
/// Where Shift+Tab may open the column picker other than after a <c>*</c> (GitHub issue #24, step 2): straight after
/// the <c>(</c> or a <c>,</c> of an INSERT column list, or after the <c>BY</c> or a <c>,</c> of a GROUP BY, ORDER BY or
/// PARTITION BY list. Read from ScriptDom's tokens, not a parse — a list part-way through being written does not parse,
/// and the tokens already know strings, comments and brackets.
///
/// <para>Anywhere else it returns null and Shift+Tab unindents as usual. That is the costly direction to get wrong:
/// swallowing the key outside a list would break an editor habit, where declining it inside one only means the picker
/// did not open.</para>
/// </summary>
internal sealed class ColumnListSlot
{
    public ColumnListKind Kind { get; private set; }

    /// <summary>For <see cref="ColumnListKind.InsertColumns"/>: the table being inserted into.</summary>
    public QualifierTableName Target { get; private set; }

    /// <summary>For <see cref="ColumnListKind.InsertColumns"/>: the columns the list already names, unbracketed.</summary>
    public IReadOnlyList<string> Listed { get; private set; } = Array.Empty<string>();

    // Words that end a list when met walking back at its own depth: crossing one means the caret is in another clause.
    // END is deliberately absent, since a CASE … END is an ordinary GROUP BY item.
    private static readonly HashSet<TSqlTokenType> ClauseWords = new()
    {
        TSqlTokenType.Select, TSqlTokenType.From, TSqlTokenType.Where, TSqlTokenType.Having, TSqlTokenType.Union,
        TSqlTokenType.Except, TSqlTokenType.Intersect, TSqlTokenType.Values, TSqlTokenType.Set, TSqlTokenType.Insert,
        TSqlTokenType.Update, TSqlTokenType.Delete, TSqlTokenType.Join, TSqlTokenType.On, TSqlTokenType.Semicolon,
        TSqlTokenType.Into, TSqlTokenType.Option, TSqlTokenType.Exec, TSqlTokenType.Execute, TSqlTokenType.Declare,
        TSqlTokenType.Begin, TSqlTokenType.Go
    };

    /// <summary>The list the caret is in, or null.</summary>
    public static ColumnListSlot Find(string sql, int caret)
    {
        if (string.IsNullOrEmpty(sql) || caret <= 0 || caret > sql.Length)
            return null;

        IList<TSqlParserToken> tokens;
        try
        {
            tokens = new TSql170Parser(initialQuotedIdentifiers: true).GetTokenStream(new StringReader(sql), out _);
        }
        catch
        {
            return null;
        }
        if (tokens == null)
            return null;

        // The caret must sit between tokens — not inside a string, a comment or a name — and must not be glued to the
        // start of the next word, where the inserted list would run into it.
        int before = -1;
        for (int i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.TokenType == TSqlTokenType.EndOfFile)
                break;
            int end = t.Offset + (t.Text?.Length ?? 0);
            if (t.Offset < caret && caret < end && t.TokenType != TSqlTokenType.WhiteSpace)
                return null;
            if (t.Offset == caret && IsName(t.TokenType))
                return null;
            if (end <= caret && !IsTrivia(t.TokenType))
                before = i;
        }
        if (before < 0)
            return null;

        var prev = tokens[before].TokenType;
        if (prev is not (TSqlTokenType.LeftParenthesis or TSqlTokenType.Comma or TSqlTokenType.By))
            return null;

        int depth = 0;
        for (int i = before; i >= 0; i--)
        {
            var t = tokens[i];
            if (IsTrivia(t.TokenType))
                continue;

            switch (t.TokenType)
            {
                case TSqlTokenType.RightParenthesis:
                    depth++;
                    continue;
                case TSqlTokenType.LeftParenthesis when depth > 0:
                    depth--;
                    continue;
                case TSqlTokenType.LeftParenthesis:
                    return AfterOpenParen(tokens, i);
            }

            if (depth > 0)
                continue;

            if (t.TokenType == TSqlTokenType.By)
            {
                var word = Previous(tokens, i);
                return word >= 0 && (tokens[word].TokenType is TSqlTokenType.Group or TSqlTokenType.Order || IsWord(tokens[word], "PARTITION"))
                    ? new ColumnListSlot { Kind = ColumnListKind.QueryList }
                    : null;
            }
            if (ClauseWords.Contains(t.TokenType))
                return null;
        }
        return null;
    }

    /// <summary>The list's own <c>(</c>: an INSERT's column list, or GROUP BY ROLLUP( / CUBE(.</summary>
    private static ColumnListSlot AfterOpenParen(IList<TSqlParserToken> tokens, int paren)
    {
        int i = Previous(tokens, paren);
        if (i < 0)
            return null;

        if (IsWord(tokens[i], "ROLLUP") || IsWord(tokens[i], "CUBE"))
            return new ColumnListSlot { Kind = ColumnListKind.QueryList };

        // [server.][db.][schema.]table, empty parts allowed (db..t), read right to left.
        var parts = new List<string>();
        bool expectName = true;
        for (; i >= 0; i = Previous(tokens, i))
        {
            var t = tokens[i];
            if (t.TokenType == TSqlTokenType.Dot)
            {
                if (expectName)
                    parts.Insert(0, null);   // two dots in a row: a part left out
                expectName = true;
            }
            else if (expectName && IsName(t.TokenType))
            {
                parts.Insert(0, Unquote(t));
                expectName = false;
            }
            else
            {
                break;
            }
        }
        if (parts.Count == 0 || parts.Count > 4 || parts[parts.Count - 1] == null || i < 0)
            return null;

        // INSERT INTO t ( or INSERT t ( — and nothing else: a function call, IN (, VALUES ( all have a name or keyword here too.
        var keyword = tokens[i].TokenType;
        if (keyword == TSqlTokenType.Into)
        {
            int insert = Previous(tokens, i);
            if (insert < 0 || tokens[insert].TokenType != TSqlTokenType.Insert)
                return null;
        }
        else if (keyword != TSqlTokenType.Insert)
        {
            return null;
        }

        while (parts.Count < 4)
            parts.Insert(0, null);

        return new ColumnListSlot
        {
            Kind = ColumnListKind.InsertColumns,
            Target = new QualifierTableName(parts[0], parts[1], parts[2], parts[3]),
            Listed = ListedAfter(tokens, paren)
        };
    }

    /// <summary>The names inside the list's parentheses, up to its <c>)</c> or the end of the statement.</summary>
    private static IReadOnlyList<string> ListedAfter(IList<TSqlParserToken> tokens, int paren)
    {
        var names = new List<string>();
        int depth = 0;
        for (int i = paren + 1; i < tokens.Count; i++)
        {
            var t = tokens[i];
            if (t.TokenType == TSqlTokenType.LeftParenthesis)
                depth++;
            else if (t.TokenType == TSqlTokenType.RightParenthesis && depth-- == 0)
                break;
            else if (depth == 0 && (ClauseWords.Contains(t.TokenType) || t.TokenType == TSqlTokenType.EndOfFile))
                break;
            else if (depth == 0 && IsName(t.TokenType) && t.TokenType != TSqlTokenType.Variable)
                names.Add(Unquote(t));
        }
        return names;
    }

    private static int Previous(IList<TSqlParserToken> tokens, int i)
    {
        for (i--; i >= 0; i--)
            if (!IsTrivia(tokens[i].TokenType))
                return i;
        return -1;
    }

    private static bool IsTrivia(TSqlTokenType type) =>
        type is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment;

    private static bool IsName(TSqlTokenType type) =>
        type is TSqlTokenType.Identifier or TSqlTokenType.QuotedIdentifier or TSqlTokenType.Variable or TSqlTokenType.AsciiStringOrQuotedIdentifier;

    private static bool IsWord(TSqlParserToken token, string word) =>
        token.TokenType == TSqlTokenType.Identifier && string.Equals(token.Text, word, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>[Ongoing Qty]</c> → <c>Ongoing Qty</c>, <c>"x"</c> → <c>x</c>, with a doubled closer undone.</summary>
    private static string Unquote(TSqlParserToken token)
    {
        string text = token.Text ?? "";
        if (text.Length >= 2 && text[0] == '[' && text[text.Length - 1] == ']')
            return text.Substring(1, text.Length - 2).Replace("]]", "]");
        if (text.Length >= 2 && text[0] == '"' && text[text.Length - 1] == '"')
            return text.Substring(1, text.Length - 2).Replace("\"\"", "\"");
        return text;
    }
}
