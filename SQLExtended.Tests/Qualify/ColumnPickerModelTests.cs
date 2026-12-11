using SQLExtended.Qualify;
using System.Collections.Generic;
using System.Linq;
using Xunit;

namespace SQLExtended.Tests.Qualify;

/// <summary>
/// Tests for <see cref="ColumnPickerModel"/> — the column picker's ticks, filter and insert order (GitHub issue #24).
/// The order is the part nothing else checks: a wrong one still inserts columns that run, just not the ones in the
/// place the user put them.
/// </summary>
public class ColumnPickerModelTests
{
    private static ColumnPickerModel Model() => new(new List<StarColumn>
    {
        new("dbo.Person", "p", "PersonId", "p.PersonId", 0),
        new("dbo.Person", "p", "FName", "p.FName", 0),
        new("dbo.Person", "p", "LName", "p.LName", 0),
        new("dbo.Person", "p", "AddressId", "p.AddressId", 0),
        new("dbo.Address", "a", "AddressId", "a.AddressId", 1),
        new("dbo.Address", "a", "City", "a.City", 1),
    });

    private static ColumnPickerItem Item(ColumnPickerModel m, string text) => m.Items.Single(i => i.Column.Text == text);

    private static IEnumerable<string> Texts(IReadOnlyList<StarColumn> columns) => columns.Select(c => c.Text);

    [Fact]
    public void Result_IsInTickOrder()
    {
        var m = Model();
        Item(m, "a.City").IsChecked = true;
        Item(m, "p.LName").IsChecked = true;
        Item(m, "p.PersonId").IsChecked = true;

        Assert.Equal(new[] { "a.City", "p.LName", "p.PersonId" }, Texts(m.Result(tableOrder: false)));
    }

    [Fact]
    public void Result_InTableOrder_IsFromOrderThenDeclaredOrder()
    {
        var m = Model();
        Item(m, "a.City").IsChecked = true;
        Item(m, "p.LName").IsChecked = true;
        Item(m, "p.PersonId").IsChecked = true;

        Assert.Equal(new[] { "p.PersonId", "p.LName", "a.City" }, Texts(m.Result(tableOrder: true)));
    }

    [Fact]
    public void TickOrder_IsRenumberedWithoutGaps_AndAReTickGoesToTheEnd()
    {
        var m = Model();
        var city = Item(m, "a.City");
        var lname = Item(m, "p.LName");
        var fname = Item(m, "p.FName");
        city.IsChecked = true;
        lname.IsChecked = true;
        fname.IsChecked = true;

        city.IsChecked = false;
        Assert.Equal(0, city.TickOrder);
        Assert.Equal(1, lname.TickOrder);
        Assert.Equal(2, fname.TickOrder);

        city.IsChecked = true;
        Assert.Equal(3, city.TickOrder);
        Assert.Equal(new[] { "p.LName", "p.FName", "a.City" }, Texts(m.Result(false)));
    }

    [Fact]
    public void NothingTicked_EnterTakesTheHighlightedRow()
    {
        var m = Model();
        Assert.Equal(new[] { "p.FName" }, Texts(m.Result(false, Item(m, "p.FName"))));
        Assert.Empty(m.Result(false));
    }

    [Fact]
    public void SomethingTicked_TheHighlightIsNotAdded()
    {
        var m = Model();
        Item(m, "a.City").IsChecked = true;
        Assert.Equal(new[] { "a.City" }, Texts(m.Result(false, Item(m, "p.FName"))));
    }

    [Fact]
    public void Filter_MatchesAnywhereInTheName_IgnoringCase()
    {
        var m = Model();
        Assert.Equal(new[] { "p.FName", "p.LName" }, m.Filter("NAME").Select(i => i.Column.Text));
    }

    [Fact]
    public void Filter_AliasDotName_NarrowsToThatTable()
    {
        var m = Model();
        Assert.Equal(new[] { "a.AddressId" }, m.Filter("a.addr").Select(i => i.Column.Text));
        Assert.Equal(new[] { "p.AddressId", "a.AddressId" }, m.Filter("addr").Select(i => i.Column.Text));
    }

    [Fact]
    public void Filter_EmptyShowsEverything()
    {
        var m = Model();
        m.Filter("city");
        Assert.Equal(6, m.Filter("  ").Count);
    }

    [Fact]
    public void Filter_KeepsTicksOnHiddenColumns()
    {
        var m = Model();
        Item(m, "a.City").IsChecked = true;
        m.Filter("name");
        m.DeselectAllVisible();

        Assert.True(Item(m, "a.City").IsChecked);
        Assert.Equal(new[] { "a.City" }, Texts(m.Result(false)));
    }

    [Fact]
    public void SelectAllVisible_TicksOnlyWhatIsShown_AfterWhatWasAlreadyTicked()
    {
        var m = Model();
        Item(m, "a.City").IsChecked = true;
        m.Filter("id");
        m.SelectAllVisible();

        Assert.Equal(new[] { "a.City", "p.PersonId", "p.AddressId", "a.AddressId" }, Texts(m.Result(false)));
        Assert.False(Item(m, "p.FName").IsChecked);
        Assert.Equal(4, m.CheckedCount);
    }

    [Fact]
    public void Headings_CarryTheAlias_SoASelfJoinIsTwoGroups()
    {
        var m = new ColumnPickerModel(new List<StarColumn>
        {
            new("dbo.Employee", "e", "Id", "e.Id", 0),
            new("dbo.Employee", "m", "Id", "m.Id", 1),
        });
        Assert.Equal(new[] { "dbo.Employee (e)", "dbo.Employee (m)" }, m.Items.Select(i => i.Group));
    }
}
