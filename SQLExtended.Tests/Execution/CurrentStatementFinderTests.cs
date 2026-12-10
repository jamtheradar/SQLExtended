using SQLExtended.Execution;
using Xunit;

namespace SQLExtended.Tests.Execution;

/// <summary>
/// Which statement Execute Current Statement runs (issue #20). Every case here is something that runs on a server and
/// cannot be taken back, so the cases that must run <i>nothing</i> matter as much as the ones that find a statement.
/// </summary>
public class CurrentStatementFinderTests
{
    /// <summary>The span found for the caret at the first "|" in <paramref name="marked"/>, with the marker removed.</summary>
    private static string Run(string marked)
    {
        int caret = marked.IndexOf('|');
        string document = marked.Remove(caret, 1);
        var result = CurrentStatementFinder.Find(document, caret);
        return result.Success ? document.Substring(result.Start, result.End - result.Start) : null;
    }

    [Fact]
    public void TheIssuesExample_RunsTheSecondSelect()
    {
        Assert.Equal("SELECT [colX]\r\nFROM TableB;", Run("SELECT [colA], [colB]\r\nFROM TableA;\r\n\r\nSELECT [colX]\r\nFR|OM TableB;"));
    }

    [Fact]
    public void AStatementWithoutASemicolonIsStillOneStatement()
    {
        Assert.Equal("SELECT 2\r\nFROM t2", Run("SELECT 1\r\nFROM t1\r\nSELECT 2\r\nFROM| t2\r\nSELECT 3"));
    }

    [Theory]
    [InlineData("SELECT 1;|")]
    [InlineData("SELECT 1;   |")]
    [InlineData("SELECT 1; -- the count|")]
    [InlineData("SELECT 1|")]
    public void TheCaretJustPastAStatementOnItsLastLineMeansIt(string marked)
    {
        Assert.StartsWith("SELECT 1", Run(marked));
    }

    [Theory]
    [InlineData("SELECT 1;\r\n|\r\nSELECT 2;")]
    [InlineData("SELECT 1;\r\n-- next |one\r\nSELECT 2;")]
    [InlineData("|\r\nSELECT 1;")]
    public void BetweenStatementsNothingRuns(string marked)
    {
        Assert.Null(Run(marked));
    }

    [Fact]
    public void InsideABlockTheWholeBlockRuns()
    {
        // A statement lifted out of its IF loses the condition it was guarded by.
        const string block = "IF @x = 1\r\nBEGIN\r\n    DELETE FROM dbo.T WHERE Id = 1;\r\nEND";
        Assert.Equal(block, Run("DECLARE @x int = 1;\r\n" + block.Replace("DELETE", "DEL|ETE")));
    }

    [Fact]
    public void InsideAProcedureBodyTheWholeCreateRuns()
    {
        const string proc = "CREATE PROCEDURE dbo.P AS\r\nBEGIN\r\n    SELECT 1;\r\nEND";
        Assert.Equal(proc, Run(proc.Replace("SELECT 1", "SEL|ECT 1")));
    }

    [Fact]
    public void ABrokenStatementInAnotherBatchDoesNotStopIt()
    {
        Assert.Equal("SELECT 2;", Run("SELECT FROM WHERE\r\nGO\r\nSELECT| 2;\r\nGO\r\n"));
    }

    [Fact]
    public void ABrokenStatementInTheSameBatchRunsNothing()
    {
        // Guessing a span from line breaks could hand over half an UPDATE without its WHERE.
        Assert.Null(Run("SELECT| 1;\r\nUPDATE dbo.T SET\r\nGO"));
    }

    [Fact]
    public void AGoInsideAStringOrCommentIsNotABatchBreak()
    {
        Assert.Equal("SELECT 'a\r\nGO\r\nb';", Run("SELECT FROM WHERE\r\nGO\r\nSELECT 'a\r\nGO\r\nb|';\r\n/*\r\nGO\r\n*/"));
    }

    [Fact]
    public void AnEmptyScriptRunsNothing()
    {
        Assert.False(CurrentStatementFinder.Find("   \r\n", 0).Success);
    }
}
