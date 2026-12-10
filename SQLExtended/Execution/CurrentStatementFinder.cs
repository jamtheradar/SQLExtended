using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SQLExtended.Execution;

/// <summary>What <see cref="CurrentStatementFinder.Find"/> decided: the span of the document to run, or why there is none.</summary>
public sealed class CurrentStatementResult
{
    public bool Success { get; private set; }

    /// <summary>Why nothing was found, worded to follow "Execute Current Statement: ".</summary>
    public string ErrorMessage { get; private set; }

    /// <summary>Start of the statement, as an offset into the document text.</summary>
    public int Start { get; private set; }

    /// <summary>End of the statement (exclusive).</summary>
    public int End { get; private set; }

    internal static CurrentStatementResult Fail(string message) => new() { ErrorMessage = message };

    internal static CurrentStatementResult Ok(int start, int end) => new() { Success = true, Start = start, End = end };
}

/// <summary>
/// Execute Current Statement (issue #20): finds the statement the caret is in, so it can be selected and handed to SSMS's
/// own Execute.
///
/// <para><b>It is the top-level statement, never one nested in it.</b> With the caret inside an IF, a WHILE, a
/// BEGIN...END or a procedure body, the whole of that statement runs: a statement lifted out of a block loses the
/// condition, the loop or the transaction it was written inside, and running it alone does something the script never
/// would. (Format Selection goes the other way, deepest first, because formatting a piece changes nothing it means.)</para>
///
/// <para><b>Between statements it runs nothing.</b> The caret on a blank line or a comment line names no statement, and
/// guessing the one above or below is a guess at something that cannot be undone. The caret just past a statement on its
/// own last line (after the semicolon, or after a trailing comment) still means that statement.</para>
///
/// <para><b>Only the caret's batch has to parse.</b> The whole document is tried first; when something elsewhere is
/// half-written, the batches are found from the token stream (a <c>GO</c> token ends one) and the caret's batch is parsed
/// alone. If that batch does not parse either, nothing runs: a span guessed from line breaks could be half an UPDATE,
/// without its WHERE.</para>
/// </summary>
public static class CurrentStatementFinder
{
    public static CurrentStatementResult Find(string document, int caret)
    {
        if (string.IsNullOrWhiteSpace(document))
            return CurrentStatementResult.Fail("the script is empty.");

        caret = Math.Max(0, Math.Min(document.Length, caret));

        var statements = TopLevelStatements(document, 0, out string parseError)
            ?? StatementsOfBatchAt(document, caret, out parseError);
        if (statements == null)
            return CurrentStatementResult.Fail($"the batch the caret is in does not parse ({parseError}). Select the statement and press F5 instead.");

        // In a statement, or just past its end with nothing but a semicolon, spaces or a comment before the line ends.
        foreach (var (start, end) in statements)
        {
            if (start <= caret && caret < end)
                return CurrentStatementResult.Ok(start, end);
        }

        var before = statements.Where(s => s.End <= caret).OrderByDescending(s => s.End).FirstOrDefault();
        if (before.End > 0 && OnlyTrailingOnSameLine(document, before.End, caret))
            return CurrentStatementResult.Ok(before.Start, before.End);

        return CurrentStatementResult.Fail("the caret is not in a statement.");
    }

    // ---- Parsing ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The top-level statements of <paramref name="sql"/>, every batch, as spans offset by <paramref name="offset"/>;
    /// null if it does not parse.
    /// </summary>
    private static List<(int Start, int End)> TopLevelStatements(string sql, int offset, out string error)
    {
        error = null;
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        TSqlFragment fragment;
        IList<ParseError> errors;
        using (var reader = new StringReader(sql))
            fragment = parser.Parse(reader, out errors);

        if (errors != null && errors.Count > 0)
        {
            error = $"line {errors[0].Line}: {errors[0].Message}";
            return null;
        }

        if (fragment is not TSqlScript script)
            return new List<(int, int)>();

        return script.Batches
            .SelectMany(b => b.Statements)
            .Where(s => s.StartOffset >= 0 && s.FragmentLength > 0)
            .Select(s => (offset + s.StartOffset, offset + s.StartOffset + s.FragmentLength))
            .ToList();
    }

    /// <summary>The caret's batch alone, parsed for its top-level statements; null if it does not parse.</summary>
    private static List<(int Start, int End)> StatementsOfBatchAt(string document, int caret, out string error)
    {
        var (start, end) = BatchAt(document, caret);
        return TopLevelStatements(document.Substring(start, end - start), start, out error);
    }

    /// <summary>
    /// The span of the batch holding <paramref name="caret"/>. A batch ends at a <c>GO</c> token and the next starts on
    /// the line after it. Found from the token stream, not by matching lines, so a GO inside a string or a comment is
    /// not taken for one.
    /// </summary>
    internal static (int Start, int End) BatchAt(string document, int caret)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        IList<TSqlParserToken> tokens;
        using (var reader = new StringReader(document))
            tokens = parser.GetTokenStream(reader, out _);

        int start = 0;
        foreach (var token in tokens ?? Array.Empty<TSqlParserToken>())
        {
            if (token.TokenType != TSqlTokenType.Go)
                continue;

            int lineEnd = document.IndexOf('\n', token.Offset);
            int next = lineEnd < 0 ? document.Length : lineEnd + 1;
            if (caret < next)
                return (start, token.Offset);
            start = next;
        }

        return (start, document.Length);
    }

    /// <summary>
    /// True when everything from <paramref name="from"/> to <paramref name="caret"/> is on one line and is only a
    /// semicolon, whitespace or a comment, i.e. the caret is at the tail of the statement that ends at <paramref name="from"/>.
    /// </summary>
    private static bool OnlyTrailingOnSameLine(string document, int from, int caret)
    {
        for (int i = from; i < caret; i++)
        {
            char c = document[i];
            if (c == '\n')
                return false;
            if (c == '-' && i + 1 < document.Length && document[i + 1] == '-')
                return document.IndexOf('\n', i, caret - i) < 0;
            if (c != ';' && c != ' ' && c != '\t' && c != '\r')
                return false;
        }
        return true;
    }
}
