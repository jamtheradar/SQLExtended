using System.IO;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLExtended.Formatting;
using Xunit;

namespace SQLExtended.Tests.Formatting;

/// <summary>
/// Pins format on semicolon (issue #27). It runs without being asked, so the tests that matter most are the ones where it
/// must do nothing — a ';' in a string or comment, a batch that does not parse, an END; that would reformat a whole
/// block — and the ones that check every character outside the statement is left where it was.
/// </summary>
public class SemicolonFormatterTests
{
    private static readonly FormatterOptions Options = new() { IndentStyle = IndentStyleOption.Spaces, IndentSize = 4, KeywordCase = CasingOption.Upper };

    private static string Lines(params string[] lines) => string.Join("\r\n", lines);

    /// <summary>Formats at the semicolon ending <paramref name="marker"/> (the marker's last character must be the ';').</summary>
    private static (SelectionFormatResult Result, string Text) Run(string doc, string marker, FormatterOptions options = null)
    {
        int at = doc.IndexOf(marker, System.StringComparison.Ordinal);
        Assert.True(at >= 0, $"'{marker}' is not in the document");
        int semicolon = at + marker.Length - 1;
        Assert.Equal(';', doc[semicolon]);

        var result = SemicolonFormatter.Format(doc, semicolon, options ?? Options);
        string text = result == null ? doc : doc.Substring(0, result.Start) + result.Replacement + doc.Substring(result.End);
        return (result, text);
    }

    private static void AssertParses(string sql)
    {
        new TSql170Parser(true).Parse(new StringReader(sql), out var errors);
        Assert.Empty(errors);
    }

    [Fact]
    public void AStatement_IsFormatted_AndTheRestOfTheScriptIsLeftAsItWas()
    {
        string doc = Lines(
            "select a from t1 where x=1",
            "",
            "select b,c from t2 where y=2;",
            "",
            "select d from t3");

        var (result, text) = Run(doc, "y=2;");

        Assert.NotNull(result);
        Assert.StartsWith(Lines("select a from t1 where x=1", "", "SELECT"), text);
        Assert.EndsWith(Lines(";", "", "select d from t3"), text);
        Assert.DoesNotContain("select b,c", text);
        AssertParses(text);
    }

    [Fact]
    public void InsideABlock_OnlyThatStatementIsFormatted_AtTheBlocksIndent()
    {
        string doc = Lines(
            "if @x = 1",
            "begin",
            "    select   a   from t1",
            "    update t2 set b=1 where c=2;",
            "end");

        var (result, text) = Run(doc, "c=2;");

        Assert.NotNull(result);
        Assert.StartsWith(Lines("if @x = 1", "begin", "    select   a   from t1", "    UPDATE"), text);
        Assert.EndsWith(Lines(";", "end"), text);
        foreach (string line in text.Substring(text.IndexOf("    UPDATE")).Split('\n'))
            if (line.Trim().Length > 0 && line.Trim() != "end")
                Assert.StartsWith("    ", line);
        AssertParses(text);
    }

    [Fact]
    public void ASemicolonAfterEnd_DoesNotReformatTheBlock()
    {
        string doc = Lines(
            "begin",
            "    select   a   from t1;",
            "end;");

        var (result, _) = Run(doc, "end;");

        Assert.Null(result);
    }

    [Fact]
    public void ASemicolonEndingACreateView_DoesNotReformatTheView()
    {
        var (result, _) = Run(Lines("create view dbo.v as", "select   a   from t1;"), "t1;");

        Assert.Null(result);
    }

    [Fact]
    public void AnIfWithoutABlock_FormatsOnlyTheStatementItGuards()
    {
        string doc = Lines("if @x = 1", "    select   a   from t1;");

        var (result, text) = Run(doc, "t1;");

        Assert.NotNull(result);
        Assert.StartsWith(Lines("if @x = 1", "    SELECT"), text);
        AssertParses(text);
    }

    [Fact]
    public void AnUnclosedBlock_FormatsNothing()
    {
        string doc = Lines(
            "if @x = 1",
            "begin",
            "    select   a   from t1;");

        var (result, _) = Run(doc, "t1;");

        Assert.Null(result);
    }

    [Fact]
    public void AStatementWithASyntaxError_IsNotFormatted()
    {
        var (result, _) = Run("select a from where x = 1;", "1;");

        Assert.Null(result);
    }

    [Fact]
    public void HalfWrittenWorkFurtherDown_DoesNotStopTheStatementAboveIt()
    {
        string doc = Lines(
            "select   a   from t1;",
            "select b from");

        var (result, text) = Run(doc, "t1;");

        Assert.NotNull(result);
        Assert.Equal(Lines("SELECT a", "FROM t1;", "select b from"), text);
    }

    [Fact]
    public void AnotherBatchThatDoesNotParse_DoesNotStopIt()
    {
        string doc = Lines(
            "select b from",
            "go",
            "select   a   from t1;");

        var (result, text) = Run(doc, "t1;");

        Assert.NotNull(result);
        Assert.StartsWith(Lines("select b from", "go", "SELECT"), text);
    }

    [Theory]
    [InlineData("select 'a;' from t1", "'a;")]
    [InlineData("select a from t1 -- note;", "note;")]
    [InlineData("select a from t1 /* x; */", "x;")]
    [InlineData("select [a;b] from t1", "[a;")]
    public void ASemicolonInAStringCommentOrName_FormatsNothing(string doc, string marker)
    {
        var (result, _) = Run(doc, marker);

        Assert.Null(result);
    }

    [Fact]
    public void AnAlreadyFormattedStatement_ChangesNothing()
    {
        var (result, _) = Run(Lines("SELECT a", "FROM t1;"), "t1;");

        Assert.Null(result);
    }

    [Fact]
    public void TheTypedSemicolon_IsKept_WhenTheProfileSaysNever()
    {
        var options = Options.Clone();
        options.TrailingSemicolon = SemicolonOption.Never;

        var (result, text) = Run("select   a   from t1;", "t1;", options);

        Assert.NotNull(result);
        Assert.EndsWith(";", text);
        Assert.DoesNotContain(";;", text);
    }

    [Fact]
    public void TheSemicolon_IsNotDoubled_WhenTheProfileSaysAlways()
    {
        var options = Options.Clone();
        options.TrailingSemicolon = SemicolonOption.Always;

        var (result, text) = Run("select   a   from t1;", "t1;", options);

        Assert.NotNull(result);
        Assert.DoesNotContain(";;", text);
    }

    [Fact]
    public void TextAfterTheSemicolonOnTheSameLine_IsLeftAlone()
    {
        var (result, text) = Run("select   a   from t1; -- keep me", "t1;");

        Assert.NotNull(result);
        Assert.EndsWith("FROM t1; -- keep me", text);
    }
}
