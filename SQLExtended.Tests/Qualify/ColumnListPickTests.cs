using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLExtended.Qualify;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Xunit;
using Xunit.Abstractions;

namespace SQLExtended.Tests.Qualify;

/// <summary>
/// The column picker outside a SELECT list (GitHub issue #24, step 2): <see cref="ColumnListSlot"/> decides where
/// Shift+Tab may open it, and <see cref="ColumnQualifier.PickIntoList"/> fills a GROUP BY / ORDER BY / PARTITION BY
/// list. The caret is marked with <c>|</c>. Every output is re-parsed, and the edits are checked to give the same text
/// as <see cref="StarExpansionResult.Sql"/>, since the editor only ever sees the edits.
/// </summary>
public class ColumnListPickTests(ITestOutputHelper output)
{
    private static readonly Dictionary<string, string[]> Schema = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Person"] = ["PersonId", "FName", "LName", "AddressId"],
        ["Address"] = ["AddressId", "City"],
    };

    private static IReadOnlyCollection<string> Lookup(QualifierTableName t) =>
        t.Server == null && Schema.TryGetValue(t.Name, out var cols) ? cols : null;

    private static (string Sql, int Caret) Caret(string sqlWithCaret)
    {
        int caret = sqlWithCaret.IndexOf('|');
        return (sqlWithCaret.Remove(caret, 1), caret);
    }

    // --- Where the picker opens ---

    [Theory]
    [InlineData("SELECT LName FROM Person GROUP BY |")]
    [InlineData("SELECT LName FROM Person GROUP BY|")]
    [InlineData("SELECT LName FROM Person GROUP BY LName, |")]
    [InlineData("SELECT LName FROM Person GROUP BY CASE WHEN FName IS NULL THEN 1 END, |")]
    [InlineData("SELECT LName FROM Person GROUP BY ROLLUP(LName, |)")]
    [InlineData("SELECT * FROM Person ORDER BY |")]
    [InlineData("SELECT * FROM Person ORDER BY LName DESC, |\r\nOPTION (RECOMPILE)")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY |) FROM Person")]
    [InlineData("SELECT ROW_NUMBER() OVER (PARTITION BY LName ORDER BY |) FROM Person")]
    [InlineData("SELECT * FROM Person ORDER BY |\r\n")]
    public void QueryLists_AreSlots(string sqlWithCaret)
    {
        var (sql, caret) = Caret(sqlWithCaret);
        Assert.Equal(ColumnListKind.QueryList, ColumnListSlot.Find(sql, caret)?.Kind);
    }

    [Theory]
    [InlineData("INSERT INTO dbo.Person (|", null, "dbo", "Person")]
    [InlineData("INSERT Person (|) VALUES (1)", null, null, "Person")]
    [InlineData("INSERT INTO Sales..Person (FName, |", "Sales", null, "Person")]
    [InlineData("INSERT INTO [dbo].[Person] ( [FName] , |", null, "dbo", "Person")]
    [InlineData("INSERT INTO #Staging (|", null, null, "#Staging")]
    [InlineData("INSERT INTO @Ids (|", null, null, "@Ids")]
    public void InsertColumnLists_AreSlots_AndNameTheTarget(string sqlWithCaret, string database, string schema, string table)
    {
        var (sql, caret) = Caret(sqlWithCaret);
        var slot = ColumnListSlot.Find(sql, caret);
        Assert.Equal(ColumnListKind.InsertColumns, slot?.Kind);
        Assert.Equal(database, slot.Target.Database);
        Assert.Equal(schema, slot.Target.Schema);
        Assert.Equal(table, slot.Target.Name);
    }

    [Fact]
    public void InsertColumnList_KnowsWhatItAlreadyNames_OnBothSidesOfTheCaret()
    {
        var (sql, caret) = Caret("INSERT INTO dbo.Person ([FName], |, LName) SELECT 1, 2");
        Assert.Equal(new[] { "FName", "LName" }, ColumnListSlot.Find(sql, caret).Listed);
    }

    [Theory]
    [InlineData("SELECT |")]                                           // a SELECT list: Shift+Tab after * covers that
    [InlineData("SELECT LName, | FROM Person")]
    [InlineData("SELECT * FROM Person WHERE |")]
    [InlineData("SELECT COUNT(| FROM Person")]
    [InlineData("INSERT INTO Person (FName) VALUES (|")]
    [InlineData("INSERT INTO Person (FName) VALUES ('a', |")]
    [InlineData("SELECT * FROM Person ORDER BY |LName")]               // glued to the next word
    [InlineData("SELECT * FROM Person ORDER BY LName|")]               // after a name, not a comma
    [InlineData("SELECT * FROM Person ORDER BY 'a,|'")]                // inside a string
    [InlineData("SELECT * FROM Person -- ORDER BY |")]                 // inside a comment
    [InlineData("SELECT * FROM Person GROUP BY LName HAVING COUNT(*) > 1 AND (|")]
    [InlineData("EXEC dbo.Proc @a = 1, |")]
    [InlineData("CREATE TABLE t (|")]
    [InlineData("SELECT * FROM Person p JOIN Address a ON (|")]
    public void OtherPlaces_AreNotSlots(string sqlWithCaret)
    {
        var (sql, caret) = Caret(sqlWithCaret);
        Assert.Null(ColumnListSlot.Find(sql, caret));
    }

    // --- Filling a GROUP BY / ORDER BY / PARTITION BY list ---

    private StarExpansionResult Pick(string sqlWithCaret, Func<IReadOnlyList<StarColumn>, IReadOnlyList<StarColumn>> choose, StarListLayout layout = null)
    {
        var (sql, caret) = Caret(sqlWithCaret);
        var result = ColumnQualifier.PickIntoList(sql, caret, Lookup, layout ?? new StarListLayout(), choose);
        output.WriteLine(result.Success ? result.Sql : "FAILED: " + result.ErrorMessage);
        if (!result.Success)
            return result;

        new TSql170Parser(true).Parse(new StringReader(result.Sql), out var errors);
        Assert.Empty(errors);

        var applied = new StringBuilder(sql);
        foreach (var (start, length, text) in result.Edits.OrderByDescending(e => e.Start))
            applied.Remove(start, length).Insert(start, text);
        Assert.Equal(result.Sql, applied.ToString());
        Assert.DoesNotContain(ColumnQualifier.Placeholder, result.Sql);
        return result;
    }

    private static Func<IReadOnlyList<StarColumn>, IReadOnlyList<StarColumn>> Take(params string[] texts) =>
        offered => texts.Select(t => offered.Single(c => c.Text == t)).ToList();

    [Fact]
    public void GroupBy_AliasesTheTable_AndInsertsThePicked()
    {
        var result = Pick("SELECT LName, COUNT(*) FROM Person GROUP BY |", Take("p.LName", "p.FName"));
        Assert.True(result.Success, result.ErrorMessage);
        Assert.Equal("SELECT LName, COUNT(*) FROM Person p GROUP BY p.LName, p.FName", result.Sql);
        Assert.Equal(result.Sql.Length, result.ExpansionEnd);
        Assert.Equal(1, result.TablesAliased);
    }

    [Fact]
    public void GroupBy_RightAfterBy_GetsASpace()
    {
        var result = Pick("SELECT LName FROM Person p GROUP BY|", Take("p.LName"));
        Assert.Equal("SELECT LName FROM Person p GROUP BY p.LName", result.Sql);
    }

    [Fact]
    public void OrderBy_AfterAComma_LeavesOutWhatIsAlreadyListed_AndKeepsWhatFollows()
    {
        IReadOnlyList<StarColumn> offered = null;
        var result = Pick("SELECT * FROM Person p JOIN Address a ON a.AddressId = p.AddressId ORDER BY p.LName DESC, City, |\r\nOPTION (RECOMPILE)",
            cols => { offered = cols; return cols.Where(c => c.Column == "FName").ToList(); });

        Assert.Equal(new[] { "p.PersonId", "p.FName", "p.AddressId", "a.AddressId" }, offered.Select(c => c.Text));
        Assert.Equal("SELECT * FROM Person p JOIN Address a ON a.AddressId = p.AddressId ORDER BY p.LName DESC, City, p.FName\r\nOPTION (RECOMPILE)", result.Sql);
    }

    [Fact]
    public void ABareNameTwoTablesShare_IsStillOffered()
    {
        IReadOnlyList<StarColumn> offered = null;
        Pick("SELECT * FROM Person p JOIN Address a ON a.AddressId = p.AddressId GROUP BY AddressId, |", cols => { offered = cols; return null; });
        Assert.Contains(offered, c => c.Text == "p.AddressId");
        Assert.Contains(offered, c => c.Text == "a.AddressId");
    }

    [Fact]
    public void PartitionBy_InAWindow_TakesTheQueryTables()
    {
        var result = Pick("SELECT ROW_NUMBER() OVER (PARTITION BY | ORDER BY PersonId) FROM Person", Take("p.LName"));
        Assert.Equal("SELECT ROW_NUMBER() OVER (PARTITION BY p.LName ORDER BY PersonId) FROM Person p", result.Sql);
    }

    [Fact]
    public void SubqueryGroupBy_TakesOnlyItsOwnTables()
    {
        IReadOnlyList<StarColumn> offered = null;
        Pick("SELECT * FROM Address WHERE AddressId IN (SELECT AddressId FROM Person GROUP BY |)", cols => { offered = cols; return null; });
        Assert.All(offered, c => Assert.Equal("Person", c.Table));
    }

    [Fact]
    public void Stacked_LinesUpUnderTheFirst()
    {
        var layout = new StarListLayout { Stacked = true, Indent = "                         ", NewLine = "\n" };
        var result = Pick("SELECT * FROM Person p ORDER BY |", Take("p.LName", "p.FName"), layout);
        Assert.Equal("SELECT * FROM Person p ORDER BY p.LName,\n                         p.FName", result.Sql);
    }

    [Fact]
    public void ClosedWithNothing_ChangesNothing()
    {
        var result = Pick("SELECT * FROM Person ORDER BY |", _ => null);
        Assert.True(result.Cancelled);
        Assert.Null(result.Edits);
    }

    [Fact]
    public void UnionOrderBy_IsRefused()
    {
        var result = Pick("SELECT FName FROM Person UNION SELECT City FROM Address ORDER BY |", cols => cols);
        Assert.False(result.Success);
        Assert.Contains("UNION", result.ErrorMessage);
    }

    [Fact]
    public void EverythingAlreadyListed_IsRefused()
    {
        var result = Pick("SELECT * FROM Address a ORDER BY a.AddressId, a.City, |", cols => cols);
        Assert.False(result.Success);
        Assert.Contains("already", result.ErrorMessage);
    }

    [Fact]
    public void UnknownTable_IsRefused_WithoutAsking()
    {
        bool asked = false;
        var result = Pick("SELECT * FROM Mystery ORDER BY |", cols => { asked = true; return cols; });
        Assert.False(result.Success);
        Assert.False(asked);
    }

    [Fact]
    public void AStatementThatDoesNotParseOtherwise_SaysSo()
    {
        var result = Pick("SELECT * FROM Person WHERE ORDER BY |", cols => cols);
        Assert.True(result.DidNotParse);
    }
}
