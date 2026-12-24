using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace SQLExtended.Export;

/// <summary>
/// Folder and file naming for the schema folder export. Pure string handling — no SMO, no I/O — so it
/// can be unit tested, which matters more here than it looks: two objects that collapse onto one file
/// name silently drop one of them, and in a folder compare that reads as "this object doesn't exist on
/// the other server". That is the one failure mode of this feature nobody would ever notice.
/// </summary>
internal static class ExportFileNaming
{
    // The type folders, relative to a database's folder. Two of them are nested (Types\…, Security\…): the layout is the
    // one proposed on issue #21, which groups them the way Object Explorer does.
    public const string Tables = "Tables";
    public const string Views = "Views";
    public const string Synonyms = "Synonyms";
    public const string StoredProcedures = "Stored Procedures";
    public const string Functions = "Functions";
    public const string Assemblies = "Assemblies";
    public const string DataTypes = @"Types\User-defined Data Types";
    public const string Sequences = "Sequences";
    public const string Users = @"Security\Users";
    public const string Roles = @"Security\Roles";
    public const string Schemas = @"Security\Schemas";
    public const string DatabaseTriggers = "Database Triggers";

    /// <summary>
    /// The folders the export writes, one per object type, as paths relative to a database's folder. Doubles as the
    /// whitelist of folders a re-export is allowed to clean, so it must stay in step with the exporter's groups — a folder
    /// missing from here is a folder whose stale scripts survive a re-export and lie in the next diff.
    /// </summary>
    public static readonly string[] TypeFolders =
    {
        Tables, Views, Synonyms, StoredProcedures, Functions, Assemblies, DataTypes, Sequences, Users, Roles, Schemas, DatabaseTriggers,
    };

    /// <summary>
    /// Folders earlier versions wrote, each with the folder that now holds its objects. Never written, but still cleaned
    /// and still recognised as an export: a re-export into an old export's folder, or SchemaExporter's first run after the
    /// change, would otherwise leave every table type, alias type and schema behind in its old folder as a stale copy.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> RenamedFolders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Table Types"] = DataTypes,
        ["User-Defined Types"] = DataTypes,
        ["Schemas"] = Schemas,
    };

    /// <summary>Longest base name (before ".sql") we will write, to keep full paths inside MAX_PATH.</summary>
    private const int MaxBaseLength = 120;

    public static bool IsTypeFolder(string folderPath) => IsTypeFolder(folderPath, ExportLayout.SQLExtended);

    /// <summary>The type folders a layout writes.</summary>
    public static IReadOnlyList<string> TypeFoldersFor(ExportLayout layout)
        => layout == ExportLayout.MssqlDump ? MssqlDumpLayout.TypeFolders : TypeFolders;

    /// <summary>
    /// The folders a re-export in <paramref name="layout"/> may clean: the ones it writes, and for the SQLExtended layout the
    /// ones it used to write (<see cref="RenamedFolders"/>). Relative to a database's folder.
    /// </summary>
    public static IReadOnlyList<string> OwnedFoldersFor(ExportLayout layout)
        => layout == ExportLayout.MssqlDump ? MssqlDumpLayout.TypeFolders : TypeFolders.Concat(RenamedFolders.Keys).ToArray();

    /// <summary>Whether <paramref name="folderPath"/> (relative to a database's folder, either slash) is a folder the layout owns.</summary>
    public static bool IsTypeFolder(string folderPath, ExportLayout layout)
    {
        if (string.IsNullOrEmpty(folderPath)) return false;
        string path = folderPath.Replace('/', '\\').Trim('\\');
        return OwnedFoldersFor(layout).Any(f => string.Equals(f, path, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Makes a single path segment safe for Windows: invalid characters become '_', and trailing dots and
    /// spaces are dropped (Windows silently strips them, so "Foo." and "Foo" would be the same file).
    /// </summary>
    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name)) return "_";

        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        string cleaned = new string(chars).TrimEnd('.', ' ');

        return cleaned.Length == 0 ? "_" : cleaned;
    }

    /// <summary>
    /// Returns the file name to write an object to, as "schema.object.sql", guaranteed unique within
    /// <paramref name="used"/>. Pass an <see cref="StringComparer.OrdinalIgnoreCase"/> set: SQL Server
    /// can hold both [dbo].[Foo] and [dbo].[foo] under a case-sensitive collation, but Windows cannot,
    /// so the second one has to be given a distinct name rather than overwrite the first.
    /// </summary>
    public static string UniqueFileName(HashSet<string> used, string schema, string objectName)
    {
        string baseName = string.IsNullOrEmpty(schema) ? objectName : $"{schema}.{objectName}";
        baseName = SanitizeFileName(baseName);
        if (baseName.Length > MaxBaseLength)
            baseName = baseName.Substring(0, MaxBaseLength).TrimEnd('.', ' ');
        if (baseName.Length == 0) baseName = "_";

        string candidate = baseName;
        for (int n = 2; !used.Add(candidate); n++)
            candidate = $"{baseName}~{n}";

        return candidate + ".sql";
    }
}
