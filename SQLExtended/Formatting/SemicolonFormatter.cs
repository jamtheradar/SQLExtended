using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLExtended.Execution;

namespace SQLExtended.Formatting;

/// <summary>
/// Format on semicolon (issue #27): when a <c>;</c> is typed at the end of a statement, formats that statement and nothing
/// else, in place, at the indent it already sits at. <c>SemicolonFormatController</c> watches the typing and applies the
/// result; this class decides whether there is anything to do, and what.
///
/// <para><b>When in doubt, it does nothing.</b> This runs without being asked, so every uncertain case leaves the text
/// alone: a <c>;</c> inside a string or a comment, a batch that does not parse (a half-written statement, an unclosed
/// <c>BEGIN</c> or <c>CASE</c>), and a statement the formatter refuses. Guessing at half-written code is worse than
/// leaving it as typed.</para>
///
/// <para><b>Only the statement the semicolon ends, never the block around it.</b> Inside a <c>BEGIN … END</c> or a
/// procedure body the innermost statement is the one formatted, so nothing above the caret moves. A <c>;</c> that ends
/// a statement with others inside it (<c>END;</c>, <c>CREATE VIEW … ;</c>) formats nothing — that would reformat the
/// whole block, which is what the reporter asked it not to do.</para>
///
/// <para><b>Only the caret's batch has to parse.</b> The batch is found from the token stream (a <c>GO</c> token ends
/// one), as Execute Current Statement does. If the batch as a whole does not parse — a half-written statement further
/// down — the text up to and including the semicolon is tried instead, which is what lets a <c>;</c> typed above
/// unfinished work still format.</para>
///
/// <para><b>The semicolon just typed is kept</b>, whatever the profile's <c>TrailingSemicolon</c> says: the profile's
/// <c>Never</c> would otherwise delete the character the user typed to ask for this.</para>
/// </summary>
public static class SemicolonFormatter
{
    /// <summary>
    /// The statement ending at the semicolon at <paramref name="semicolon"/>, formatted; null when nothing should change.
    /// </summary>
    public static SelectionFormatResult Format(string document, int semicolon, FormatterOptions options)
    {
        if (string.IsNullOrEmpty(document) || semicolon < 0 || semicolon >= document.Length || document[semicolon] != ';')
            return null;

        var (batchStart, batchEnd) = CurrentStatementFinder.BatchAt(document, semicolon);
        if (semicolon < batchStart || semicolon >= batchEnd)
            return null;

        string batch = document.Substring(batchStart, batchEnd - batchStart);
        int local = semicolon - batchStart;

        // A ';' in a string, a comment or a [name] is not a terminator. Checked on the tokens, so it holds across lines.
        if (!IsSemicolonToken(batch, local))
            return null;

        var span = StatementEndingAt(batch, local + 1) ?? StatementEndingAt(batch.Substring(0, local + 1), local + 1);
        if (span == null)
            return null;

        int start = batchStart + span.Value.Start;
        int end = batchStart + span.Value.End;
        string original = document.Substring(start, end - start);

        var effective = options.Clone();
        if (effective.TrailingSemicolon == SemicolonOption.Never)
            effective.TrailingSemicolon = SemicolonOption.Unchanged;

        var result = new SqlFormatterService(effective).Format(original);
        if (!result.Success || string.IsNullOrWhiteSpace(result.FormattedSql))
            return null;

        string formatted = result.FormattedSql.Trim();
        if (!formatted.EndsWith(";"))
            formatted += ";";

        string replacement = SelectionFormatter.Reindent(formatted, SelectionFormatter.LineIndent(document, start), SelectionFormatter.NewLine(document));
        if (replacement == original)
            return null;

        return SelectionFormatResult.Ok(start, end, replacement);
    }

    private static bool IsSemicolonToken(string sql, int offset)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        IList<TSqlParserToken> tokens;
        using (var reader = new StringReader(sql))
            tokens = parser.GetTokenStream(reader, out _);

        var token = tokens?.FirstOrDefault(t => t.Offset <= offset && offset < t.Offset + (t.Text?.Length ?? 0));
        return token != null && token.TokenType == TSqlTokenType.Semicolon;
    }

    private sealed class StatementCollector : TSqlFragmentVisitor
    {
        public List<(int Start, int End)> Spans { get; } = new();

        public override void Visit(TSqlStatement node)
        {
            if (node.StartOffset >= 0 && node.FragmentLength > 0)
                Spans.Add((node.StartOffset, node.StartOffset + node.FragmentLength));
        }
    }

    /// <summary>
    /// The innermost statement of <paramref name="sql"/> ending at <paramref name="end"/> (its semicolon included), if it
    /// holds no other statement; null if <paramref name="sql"/> does not parse or no such statement ends there.
    /// </summary>
    private static (int Start, int End)? StatementEndingAt(string sql, int end)
    {
        var parser = new TSql170Parser(initialQuotedIdentifiers: true);
        TSqlFragment fragment;
        IList<ParseError> errors;
        using (var reader = new StringReader(sql))
            fragment = parser.Parse(reader, out errors);
        if (fragment == null || (errors != null && errors.Count > 0))
            return null;

        var collector = new StatementCollector();
        fragment.Accept(collector);
        var spans = collector.Spans.Distinct().ToList();

        var ending = spans.Where(s => s.End == end).OrderBy(s => s.End - s.Start).ToList();
        if (ending.Count == 0)
            return null;

        var innermost = ending[0];
        bool container = spans.Any(s => s != innermost && innermost.Start <= s.Start && s.End <= innermost.End);
        return container ? null : innermost;
    }
}
