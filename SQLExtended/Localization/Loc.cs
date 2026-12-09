using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using Newtonsoft.Json;

namespace SQLExtended.Localization;

/// <summary>
/// The string catalogue: one JSON file per language, embedded in this assembly, read once per session.
/// <para>
/// The language is the shell's own, so a machine running the Chinese SSMS language pack gets Chinese with no
/// setting to find. <c>zh-Hans</c>, <c>zh-CN</c> and any other Chinese culture read the same file, because the
/// two are the same translation and a language pack may report either.
/// </para>
/// <para>
/// A key missing from the loaded language falls back to English one key at a time: features land in English
/// first, and a half-translated window should show its English sentences rather than nothing. A key missing
/// from English as well returns the key itself — a visible, greppable marker in development, never a blank
/// control. <c>LocalizationTests</c> fails the build when code uses a key English does not have, so that last
/// case cannot reach a user.
/// </para>
/// </summary>
public sealed class Loc
{
    public const string English = "en";
    public const string SimplifiedChinese = "zh-CN";

    private const string ResourcePrefix = "SQLExtended.Localization.";

    private static readonly Lazy<Loc> LazyInstance = new(() => new Loc());

    private Dictionary<string, string> _current = new(StringComparer.Ordinal);
    private Dictionary<string, string> _fallback = new(StringComparer.Ordinal);
    private Dictionary<string, string> _fromEnglish;

    private Loc()
    {
        LoadLanguage(ResolveInitialLanguage());
    }

    public static Loc Instance => LazyInstance.Value;

    /// <summary>The language actually loaded: <see cref="English"/> or <see cref="SimplifiedChinese"/>.</summary>
    public string Language { get; private set; } = English;

    /// <summary>
    /// The text for <paramref name="key"/>: the loaded language first, English second, the key itself last.
    /// </summary>
    public string this[string key]
    {
        get
        {
            if (string.IsNullOrEmpty(key)) return string.Empty;
            if (_current.TryGetValue(key, out string value)) return value;
            if (_fallback.TryGetValue(key, out value)) return value;
            return key;
        }
    }

    /// <summary>
    /// The text for <paramref name="key"/> with <c>{0}</c>… filled in. The positional form is why the catalogue
    /// stores templates rather than built sentences: Chinese and English order the arguments differently, and a
    /// translator has to be able to move them.
    /// </summary>
    public string Format(string key, params object[] args)
    {
        string format = this[key];
        return args.Length == 0 ? format : string.Format(CultureInfo.CurrentCulture, format, args);
    }

    /// <summary>
    /// The catalogue entry for an English sentence, for the one surface that carries its captions as text
    /// rather than as keys: the top-level menu is built in code from a table of (caption, command id) pairs,
    /// and the caption has to stay readable in that table. Anything the catalogue does not know comes back
    /// unchanged, so this can never blank a menu.
    /// </summary>
    public string FromEnglish(string english)
    {
        if (string.IsNullOrEmpty(english)) return string.Empty;

        if (_fromEnglish == null)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (KeyValuePair<string, string> pair in _fallback)
            {
                string translated = _current.TryGetValue(pair.Key, out string value) ? value : pair.Value;
                if (!map.ContainsKey(pair.Value)) map[pair.Value] = translated;
            }
            _fromEnglish = map;
        }

        return _fromEnglish.TryGetValue(english, out string result) ? result : english;
    }

    /// <summary>
    /// Never throws. The instance is a <see cref="Lazy{T}"/>, which caches a constructor's exception for good, so a
    /// catalogue that failed to load once (a stray comma in a translation) would take the main menu and every
    /// localised window down for the session. An unreadable translation falls back to English, and an unreadable
    /// English leaves every lookup returning its key.
    /// </summary>
    private void LoadLanguage(string language)
    {
        _fallback = TryReadStrings(English);
        _current = language == English ? _fallback : TryReadStrings(language);
        Language = language;
    }

    private static Dictionary<string, string> TryReadStrings(string language)
    {
        try
        {
            return ReadStrings(language);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[SQLExtended] Loc: could not load the {language} catalogue: {ex}");
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    internal static Dictionary<string, string> ReadStrings(string language)
    {
        Assembly assembly = typeof(Loc).Assembly;
        string resourceName = ResourcePrefix + language + ".json";

        using Stream stream = assembly.GetManifestResourceStream(resourceName);
        if (stream == null)
        {
            string available = string.Join(", ", assembly.GetManifestResourceNames());
            throw new InvalidOperationException($"Localization resource '{resourceName}' not found. Available: {available}");
        }

        using var reader = new StreamReader(stream);
        string json = reader.ReadToEnd();
        return JsonConvert.DeserializeObject<Dictionary<string, string>>(json)
               ?? new Dictionary<string, string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// SSMS runs on the language pack the user installed, which is <see cref="CultureInfo.CurrentUICulture"/>, and
    /// that alone decides. <see cref="CultureInfo.CurrentCulture"/> is the Windows regional format and
    /// <see cref="CultureInfo.InstalledUICulture"/> the language Windows was installed in: an English SSMS on a
    /// machine with Chinese regional settings is still an English SSMS, and its shell menus stay English, so ours
    /// must too. The other two are only asked when the shell reports no UI culture at all.
    /// </summary>
    private static string ResolveInitialLanguage()
    {
        CultureInfo ui = CultureInfo.CurrentUICulture;
        if (ui != null && !string.IsNullOrEmpty(ui.Name)) return Normalize(ui.Name);

        foreach (CultureInfo culture in new[] { CultureInfo.CurrentCulture, CultureInfo.InstalledUICulture })
        {
            if (culture != null && !string.IsNullOrEmpty(culture.Name)) return Normalize(culture.Name);
        }

        return English;
    }

    /// <summary>
    /// A culture name to a file we ship. Every Simplified Chinese culture is the same catalogue — <c>zh-Hans</c> from
    /// a language pack, <c>zh-CN</c> or <c>zh-SG</c> from a machine that says so. Traditional Chinese (<c>zh-Hant</c>,
    /// <c>zh-TW</c>, <c>zh-HK</c>, <c>zh-MO</c>) is English until it has its own file: Simplified text would be no
    /// better for those readers, and the shell would show them the English command table beside it.
    /// </summary>
    internal static string Normalize(string language)
    {
        if (string.IsNullOrWhiteSpace(language)) return English;

        // The name itself, not CultureInfo.Parent: the parent chain differs between .NET versions (zh-CN → zh-CHS → zh
        // on .NET Framework) and ends at "zh" for Traditional cultures too. zh-Hans-CN and the like match by prefix.
        string name = language.Trim();
        foreach (string simplified in new[] { "zh-Hans", "zh-CN", "zh-SG", "zh-CHS" })
        {
            if (name.Equals(simplified, StringComparison.OrdinalIgnoreCase) || name.StartsWith(simplified + "-", StringComparison.OrdinalIgnoreCase))
                return SimplifiedChinese;
        }

        return English;
    }
}
