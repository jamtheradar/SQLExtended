using System;
using System.IO;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLExtended.Tests.Settings;

/// <summary>
/// The Settings dialog opens on a tab named by <c>FrameworkElement.Tag</c>, never by its header: the header is
/// localised, so matching on it stops finding the Snippets tab in every language whose heading is not the English
/// word — which is how the localisation PR silently broke the Snippets menu entry.
/// </summary>
public sealed class SettingsDialogTabTests
{
    [Fact]
    public void Snippets_is_selected_by_tag_not_by_the_localised_header()
    {
        string root = FindRepoRoot();
        string xaml = File.ReadAllText(Path.Combine(root, "SQLExtended", "Settings", "SQLExtendedSettingsDialog.xaml"));
        string dialog = File.ReadAllText(Path.Combine(root, "SQLExtended", "Settings", "SQLExtendedSettingsDialog.xaml.cs"));
        string command = File.ReadAllText(Path.Combine(root, "SQLExtended", "Settings", "SettingsCommand.cs"));

        Assert.Contains("Header=\"{loc:Loc L_Snippets_ae05fb5b}\" Tag=\"Snippets\"", xaml);
        Assert.Contains("SelectTabByTag(initialTabTag)", dialog);
        Assert.DoesNotContain("tab.Header as string", dialog);
        Assert.Contains("new SQLExtendedSettingsDialog(settings, \"Snippets\")", command);

        // A tab that gains a header without a tag would be unreachable by tag; keep the pair a rule, not a habit.
        var tabs = Regex.Matches(xaml, "<TabItem\\b[^>]*>");
        Assert.NotEmpty(tabs);
        foreach (Match tab in tabs)
            Assert.Contains("Tag=", tab.Value);
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "SQLExtended.slnx")))
            dir = dir.Parent;

        if (dir == null)
            throw new InvalidOperationException($"SQLExtended.slnx not found above {AppContext.BaseDirectory}");

        return dir.FullName;
    }
}
