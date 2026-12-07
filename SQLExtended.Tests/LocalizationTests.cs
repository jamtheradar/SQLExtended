using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace SQLExtended.Tests;

/// <summary>
/// The catalogue's own invariants. Every one of these failures is silent at runtime — a missing key renders as
/// English (or, worse, as the key) in one window nobody had open — so they are checked here instead.
/// </summary>
public sealed class LocalizationTests
{
    private static readonly Regex XamlKey = new(@"\{loc:Loc\s+([A-Za-z0-9_]+)\s*\}", RegexOptions.Compiled);
    private static readonly Regex CodeKey = new(@"Loc\.Instance(?:\.Format)?[\(\[]""([A-Za-z0-9_]+)""", RegexOptions.Compiled);
    private static readonly Regex Placeholder = new(@"\{\d+(?:,[^{}]*)?(?::[^{}]*)?\}", RegexOptions.Compiled);

    /// <summary>Attributes whose whole value is text the user reads.</summary>
    private static readonly Regex XamlTextAttribute = new(
        @"\b(?:Text|Content|Header|ToolTip|Title|Watermark|Label)=""(?<value>[^""]*)""", RegexOptions.Compiled);

    /// <summary>
    /// The shapes a user-visible string arrives in. Anything else (log lines, SQL, dictionary keys) is not text
    /// on a screen and must stay as it is.
    /// </summary>
    private static readonly Regex[] CodeTextShapes =
    {
        new(@"(?:MessageBox\.Show|VsShellUtilities\.ShowMessageBox|ShowNotice|ShowError|ShowWarning)\s*\(\s*\$?""(?<text>[^""\\]*)""", RegexOptions.Compiled),
        new(@"\bSet(?:Status|StatusText|Busy|Idle)\w*\s*\(\s*\$?""(?<text>[^""\\]*)""", RegexOptions.Compiled),
        new(@"\.SetText\s*\(\s*\$?""(?<text>[^""\\]*)""", RegexOptions.Compiled),
        new(@"\b(?:Text|Caption|Header|Content|ToolTip|Title|Watermark|Label|Message)\s*=\s*\$?""(?<text>[^""\\]*)""", RegexOptions.Compiled),
    };

    [Fact]
    public void Every_key_in_the_chinese_file_exists_in_english()
    {
        Dictionary<string, string> en = ReadCatalogue("en");
        Dictionary<string, string> zh = ReadCatalogue("zh-CN");

        string[] orphans = zh.Keys.Where(key => !en.ContainsKey(key)).OrderBy(key => key, StringComparer.Ordinal).ToArray();
        Assert.True(orphans.Length == 0, "zh-CN.json has keys en.json does not:\n  " + string.Join("\n  ", orphans));
    }

    [Fact]
    public void No_translation_is_empty()
    {
        foreach (string language in new[] { "en", "zh-CN" })
        {
            foreach (KeyValuePair<string, string> pair in ReadCatalogue(language))
            {
                Assert.False(string.IsNullOrWhiteSpace(pair.Value), $"{language}.json has an empty value for '{pair.Key}'.");
            }
        }
    }

    [Fact]
    public void Every_translation_has_balanced_placeholders()
    {
        Dictionary<string, string> en = ReadCatalogue("en");
        Dictionary<string, string> zh = ReadCatalogue("zh-CN");

        foreach (KeyValuePair<string, string> pair in zh)
        {
            if (!en.TryGetValue(pair.Key, out string english)) continue;

            // A translation may drop an English-only plural suffix (`{0} script{1}`, where {1} is "" or "s"):
            // Chinese has no such marker, and keeping it would print a stray "s". Every placeholder the
            // translation *does* use must exist in English, so a typo or an invented argument is still caught.
            List<string> expected = Placeholders(english);
            List<string> actual = Placeholders(pair.Value);
            Assert.True(actual.All(expected.Contains), $"'{pair.Key}' uses a placeholder English does not: {string.Join(", ", actual.Except(expected))}");
            Assert.DoesNotContain("{", Placeholder.Replace(english, string.Empty));
            Assert.DoesNotContain("{", Placeholder.Replace(pair.Value, string.Empty));
        }
    }

    [Fact]
    public void Every_key_the_xaml_uses_exists_in_english()
    {
        Dictionary<string, string> en = ReadCatalogue("en");
        List<string> missing = new();

        foreach (string path in SourceFiles("*.xaml"))
        {
            foreach (Match match in XamlKey.Matches(File.ReadAllText(path)))
            {
                if (!en.ContainsKey(match.Groups[1].Value)) missing.Add($"{match.Groups[1].Value} ({Relative(path)})");
            }
        }

        Assert.True(missing.Count == 0, "XAML uses keys en.json does not have:\n  " + string.Join("\n  ", missing.Distinct()));
    }

    [Fact]
    public void Every_key_the_code_uses_exists_in_english()
    {
        Dictionary<string, string> en = ReadCatalogue("en");
        List<string> missing = new();

        foreach (string path in SourceFiles("*.cs"))
        {
            if (path.Contains(Path.DirectorySeparatorChar + "Localization" + Path.DirectorySeparatorChar)) continue;
            foreach (Match match in CodeKey.Matches(File.ReadAllText(path)))
            {
                if (!en.ContainsKey(match.Groups[1].Value)) missing.Add($"{match.Groups[1].Value} ({Relative(path)})");
            }
        }

        Assert.True(missing.Count == 0, "code uses keys en.json does not have:\n  " + string.Join("\n  ", missing.Distinct()));
    }

    /// <summary>
    /// The sweep that stops English creeping back in. It only looks at the shapes text reaches the screen
    /// through, and only complains about something that reads as prose: one word is a status token, an
    /// identifier or a keyword, and SQL, paths, format strings and log messages are all left alone.
    /// </summary>
    [Fact]
    public void No_user_visible_text_is_left_in_code()
    {
        List<string> offenders = new();

        foreach (string path in SourceFiles("*.cs"))
        {
            if (path.Contains(Path.DirectorySeparatorChar + "Localization" + Path.DirectorySeparatorChar)) continue;

            string text = File.ReadAllText(path);
            if (!text.Contains("Loc.Instance")) continue;   // not localised yet: the migration is one window at a time
            foreach (Regex shape in CodeTextShapes)
            {
                foreach (Match match in shape.Matches(text))
                {
                    string value = match.Groups["text"].Value;
                    if (ReadsAsProse(value)) offenders.Add($"{Relative(path)}: \"{value}\"");
                }
            }
        }

        Assert.True(offenders.Count == 0, "user-visible English is still hardcoded:\n  " + string.Join("\n  ", offenders.Distinct()));
    }

    [Fact]
    public void No_english_is_left_in_xaml_display_attributes()
    {
        List<string> offenders = new();

        foreach (string path in SourceFiles("*.xaml"))
        {
            string xaml = File.ReadAllText(path);
            if (!xaml.Contains("loc:Loc")) continue;         // not localised yet: the migration is one window at a time
            foreach (Match match in XamlTextAttribute.Matches(xaml))
            {
                string value = match.Groups["value"].Value;
                if (value.StartsWith("{", StringComparison.Ordinal)) continue; // a markup extension: already localised
                if (ReadsAsProse(value)) offenders.Add($"{Relative(path)}: \"{value}\"");
            }
        }

        Assert.True(offenders.Count == 0, "XAML still carries hardcoded English:\n  " + string.Join("\n  ", offenders.Distinct()));
    }

    /// <summary>Two or more words of letters, which is what a sentence has and an identifier, keyword or path does not.</summary>
    private static bool ReadsAsProse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 4) return false;
        if (text.StartsWith("--", StringComparison.Ordinal) || text.StartsWith("/*", StringComparison.Ordinal)) return false;
        if (Regex.IsMatch(text, @"^[A-Za-z_][\w.]*$")) return false;                        // one token
        if (Regex.IsMatch(text, @"^(?:[A-Za-z]:\\|\\\\|https?://|\{|\$)")) return false;    // path, url, format
        return Regex.Matches(text, @"[A-Za-z]{2,}").Count >= 2 && text.Contains(' ');
    }

    private static List<string> Placeholders(string text) =>
        Placeholder.Matches(text).Cast<Match>().Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToList();

    /// <summary>




    private static Dictionary<string, string> ReadCatalogue(string language)
    {
        string path = Path.Combine(RepoRoot(), "SQLExtended", "Localization", language + ".json");
        Assert.True(File.Exists(path), $"Missing catalogue: {path}");
        return Newtonsoft.Json.JsonConvert.DeserializeObject<Dictionary<string, string>>(File.ReadAllText(path));
    }

    private static IEnumerable<string> SourceFiles(string pattern)
    {
        string root = Path.Combine(RepoRoot(), "SQLExtended");
        return Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories)
            .Where(path => !path.Contains(Path.DirectorySeparatorChar + "bin" + Path.DirectorySeparatorChar)
                        && !path.Contains(Path.DirectorySeparatorChar + "obj" + Path.DirectorySeparatorChar));
    }

    private static string Relative(string path) => path.Substring(RepoRoot().Length + 1);

    private static string RepoRoot()
    {
        DirectoryInfo directory = new(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "SQLExtended.slnx")))
        {
            directory = directory.Parent;
        }

        Assert.NotNull(directory);
        return directory.FullName;
    }
}