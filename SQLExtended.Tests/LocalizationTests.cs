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
        // A branch of `x = cond ? "…" : "…"` or `a ?? "…"`: the assignment shape above sees only the condition. Whitespace
        // before the operator keeps named arguments (`name: "…"`) out.
        new(@"(?<=\s)(?:\?\??|:)\s+\$?""(?<text>[^""\\]*)""", RegexOptions.Compiled),
    };

    /// <summary>
    /// Words a translation keeps in English: product names, and the SQL Server terms SSMS's own Chinese UI leaves as
    /// they are. A catalogue value made of nothing else is not an untranslated copy, and a XAML caption made of
    /// nothing else is not English left behind.
    /// </summary>
    private static readonly HashSet<string> KeptInEnglish = new(StringComparer.Ordinal)
    {
        "SQLExtended", "ScriptCast", "SSMS", "SQL", "T-SQL", "Always", "On", "IN", "INSERT", "ON", "Excel", "Entra",
        "IntelliSense", "CREATE", "ALTER", "OR",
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
                // Stricter than code: in a XAML display attribute even one word ("All", "Delete") is a caption.
                if (HasEnglishWords(value)) offenders.Add($"{Relative(path)}: \"{value}\"");
            }
        }

        Assert.True(offenders.Count == 0, "XAML still carries hardcoded English:\n  " + string.Join("\n  ", offenders.Distinct()));
    }

    /// <summary>
    /// A Chinese entry copied from English unchanged passes every other check and shows English to a Chinese user, so
    /// any copy that has a word other than the ones kept in English fails.
    /// </summary>
    [Fact]
    public void No_chinese_entry_is_an_untranslated_copy_of_english()
    {
        Dictionary<string, string> en = ReadCatalogue("en");
        string[] copies = ReadCatalogue("zh-CN")
            .Where(pair => en.TryGetValue(pair.Key, out string english) && english == pair.Value && HasEnglishWords(pair.Value))
            .Select(pair => $"{pair.Key}: \"{pair.Value}\"").OrderBy(line => line, StringComparer.Ordinal).ToArray();

        Assert.True(copies.Length == 0, "zh-CN.json has entries still in English:\n  " + string.Join("\n  ", copies));
    }

    /// <summary>
    /// Two keys for one English sentence get translated separately and drift apart, and one window then shows both: the
    /// History preview header read "Select a snapshot to view" on load and "选择要查看的快照" after a selection was
    /// cleared. The same sentence under two keys is fine while both translate it the same way.
    /// </summary>
    [Fact]
    public void One_english_sentence_has_one_translation()
    {
        Dictionary<string, string> zh = ReadCatalogue("zh-CN");
        string Chinese(string key) => zh.TryGetValue(key, out string value) ? value : "<missing>";

        string[] drifted = ReadCatalogue("en").Where(pair => HasEnglishWords(pair.Value)).GroupBy(pair => pair.Value, StringComparer.Ordinal)
            .Where(group => group.Select(pair => Chinese(pair.Key)).Distinct(StringComparer.Ordinal).Count() > 1)
            .Select(group => $"\"{group.Key}\": " + string.Join(", ", group.Select(pair => $"{pair.Key} = {Chinese(pair.Key)}"))).ToArray();

        Assert.True(drifted.Length == 0, "one English sentence, translated differently under different keys:\n  " + string.Join("\n  ", drifted));
    }

    [Theory]
    [InlineData("zh-CN", "zh-CN")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("zh-Hans-CN", "zh-CN")]
    [InlineData("zh-SG", "zh-CN")]
    [InlineData("zh-CHS", "zh-CN")]
    [InlineData("zh-TW", "en")]
    [InlineData("zh-HK", "en")]
    [InlineData("zh-Hant", "en")]
    [InlineData("zh", "en")]
    [InlineData("en-US", "en")]
    [InlineData("de-DE", "en")]
    [InlineData("", "en")]
    [InlineData(null, "en")]
    public void A_culture_name_reads_the_catalogue_written_for_it(string culture, string expected)
    {
        Assert.Equal(expected, SQLExtended.Localization.Loc.Normalize(culture));
    }

    /// <summary>A word of English (two or more Latin letters) that is not one of <see cref="KeptInEnglish"/>.</summary>
    private static bool HasEnglishWords(string text) =>
        !IsPlaceholderToken(text) && Regex.Matches(text ?? string.Empty, @"[A-Za-z][A-Za-z\-]+").Cast<Match>().Any(word => !KeptInEnglish.Contains(word.Value));

    /// <summary>A snippet placeholder such as $date$ is a token, not an English word.</summary>
    private static bool IsPlaceholderToken(string text) =>
        Regex.IsMatch(text ?? string.Empty, @"^\$[A-Za-z_]+\$$");

    /// <summary>Two or more words of letters, which is what a sentence has and an identifier, keyword or path does not.</summary>
    private static bool ReadsAsProse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length < 4) return false;
        if (text.StartsWith("--", StringComparison.Ordinal) || text.StartsWith("/*", StringComparison.Ordinal)) return false;
        if (Regex.IsMatch(text, @"^[A-Za-z_][\w.]*$")) return false;                        // one token
        if (Regex.IsMatch(text, @"^(?:[A-Za-z]:\\|\\\\|https?://|\{|\$)")) return false;    // path, url, format
        if (Regex.IsMatch(text, @"^[yMdHhmsfFtTzK\s:./,\-]+$")) return false;              // a date/time format string
        return Regex.Matches(text, @"[A-Za-z]{2,}").Count >= 2 && text.Contains(' ');
    }

    private static List<string> Placeholders(string text) =>
        Placeholder.Matches(text).Cast<Match>().Select(m => m.Value).OrderBy(v => v, StringComparer.Ordinal).ToList();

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