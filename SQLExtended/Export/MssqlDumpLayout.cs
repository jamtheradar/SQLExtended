using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SQLExtended.Export;

/// <summary>How the folder export lays its files out.</summary>
public enum ExportLayout
{
    /// <summary>A folder per type ("Stored Procedures"), "schema.name.sql", UTF-8 with a BOM, CRLF. The default.</summary>
    SQLExtended = 0,

    /// <summary>
    /// The layout MSSQLDump (github.com/magicprinc/mssqldump) writes, so an export from either tool lines up
    /// file-for-file against the other in a folder compare (issue #21).
    /// </summary>
    MssqlDump = 1,
}

/// <summary>
/// The MSSQLDump layout: folder names, file names and file text as <c>Export-MssqlDump.ps1</c> writes them. Free of SMO
/// and I/O so the tests can pin it. Every rule here copies that script, not a preference of ours; where it differs from
/// the SQLExtended layout, it is because MSSQLDump does it that way, and a difference would show in every file of a
/// compare between the two tools.
/// </summary>
internal static class MssqlDumpLayout
{
    /// <summary>
    /// The folders this layout writes. MSSQLDump also has xmlschema, rule, default, partition, fulltext and
    /// securitypolicy; the folder export does not script those types in either layout, so they are not claimed here,
    /// and a re-export never deletes MSSQLDump's own files from them.
    /// </summary>
    public static readonly string[] TypeFolders = { "table", "view", "sp", "udf", "type", "seq", "synonym", "schema", "trigger" };

    /// <summary>
    /// The MSSQLDump folder for one of <see cref="ExportFileNaming.TypeFolders"/>, or null for a type MSSQLDump doesn't export
    /// (assemblies, users, roles), which this layout then leaves out.
    /// </summary>
    public static string FolderFor(string sqlExtendedFolder) => sqlExtendedFolder switch
    {
        ExportFileNaming.Tables => "table",
        ExportFileNaming.Views => "view",
        ExportFileNaming.StoredProcedures => "sp",
        ExportFileNaming.Functions => "udf",
        ExportFileNaming.DataTypes => "type",
        ExportFileNaming.Sequences => "seq",
        ExportFileNaming.Synonyms => "synonym",
        ExportFileNaming.Schemas => "schema",
        ExportFileNaming.DatabaseTriggers => "trigger",
        ExportFileNaming.Assemblies or ExportFileNaming.Users or ExportFileNaming.Roles => null,
        _ => throw new ArgumentOutOfRangeException(nameof(sqlExtendedFolder), sqlExtendedFolder, "No MSSQLDump folder for this type."),
    };

    /// <summary>The folders whose CREATE names MSSQLDump schema-qualifies: <see cref="QualifyModuleNames"/>.</summary>
    public static bool QualifiesModules(string sqlExtendedFolder)
        => sqlExtendedFolder is ExportFileNaming.Tables or ExportFileNaming.Views or ExportFileNaming.StoredProcedures or ExportFileNaming.Functions;

    /// <summary>
    /// "schema.name.SmoType.sql" (or "name.SmoType.sql" for an object with no schema), unique within <paramref name="used"/>
    /// (pass an <see cref="StringComparer.OrdinalIgnoreCase"/> set for the folder) by a "~2", "~3"… on the stem. Characters
    /// Windows refuses become '_'; nothing is trimmed or shortened, because MSSQLDump does neither and a name changed only
    /// on our side would misalign the file. The type suffix keeps a trailing dot or space from reaching the end of the name.
    /// </summary>
    public static string FileName(HashSet<string> used, string schema, string objectName, string smoTypeName)
    {
        string label = string.IsNullOrEmpty(schema) ? objectName ?? "" : $"{schema}.{objectName}";
        string stem = Regex.Replace(label, @"[<>:""/\\|?*\x00-\x1F]", "_") + "." + smoTypeName;

        string candidate = stem;
        for (int n = 2; !used.Add(candidate); n++)
            candidate = $"{stem}~{n}";

        return candidate + ".sql";
    }

    /// <summary>
    /// MSSQLDump's object order within a folder, which decides which of two names that differ only in case gets the "~2":
    /// PowerShell's <c>Sort-Object -CaseSensitive Schema, Name</c>, a case-sensitive comparison in the current culture.
    /// </summary>
    public static int CompareNames(string schemaA, string nameA, string schemaB, string nameB)
    {
        CompareInfo compare = CultureInfo.CurrentCulture.CompareInfo;
        int bySchema = compare.Compare(schemaA ?? "", schemaB ?? "", CompareOptions.None);
        return bySchema != 0 ? bySchema : compare.Compare(nameA ?? "", nameB ?? "", CompareOptions.None);
    }

    /// <summary>
    /// A file's text from SMO's batches: blank batches dropped, each one's trailing whitespace trimmed (its leading
    /// whitespace and its own line endings kept), then a GO line unless the batch already ends with one, all joined with
    /// CRLF and ending in one. No blank line between batches, and no line-ending normalisation inside a definition.
    /// </summary>
    public static string Script(IEnumerable<string> batches)
    {
        var lines = new List<string>();
        foreach (string batch in batches)
        {
            if (string.IsNullOrWhiteSpace(batch)) continue;
            lines.Add(batch.TrimEnd());
            if (!Regex.IsMatch(batch, @"^\s*GO\s*\z", RegexOptions.IgnoreCase | RegexOptions.Multiline)) lines.Add("GO");
        }
        return lines.Count == 0 ? "" : string.Join("\r\n", lines) + "\r\n";
    }

    /// <summary>
    /// Prefixes "[schema]." to the name in a CREATE (or CREATE OR ALTER) PROCEDURE, VIEW, FUNCTION or DML TRIGGER that
    /// names its object with one part, as MSSQLDump's <c>Add-ModuleSchema</c> does: a module's stored text keeps whatever
    /// name it was created with, and an unqualified one would be created in the installing user's default schema. Text
    /// the parser rejects is returned unchanged (MSSQLDump warns and does the same).
    /// </summary>
    public static string QualifyModuleNames(string sql, string schema)
    {
        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrEmpty(sql)) return sql;

        // TSql160Parser, as MSSQLDump uses: a newer grammar could accept text MSSQLDump leaves unqualified.
        TSqlFragment tree;
        IList<ParseError> errors;
        using (var reader = new StringReader(sql))
            tree = new TSql160Parser(initialQuotedIdentifiers: true).Parse(reader, out errors);
        if (errors.Count > 0 || tree is not TSqlScript script) return sql;

        var offsets = new List<int>();
        foreach (TSqlStatement statement in script.Batches.SelectMany(batch => batch.Statements))
        {
            // CREATE and CREATE OR ALTER only, by their own types: ALTER shares the base classes and MSSQLDump leaves it be.
            SchemaObjectName name = statement switch
            {
                CreateProcedureStatement p => p.ProcedureReference?.Name,
                CreateOrAlterProcedureStatement p => p.ProcedureReference?.Name,
                CreateViewStatement v => v.SchemaObjectName,
                CreateOrAlterViewStatement v => v.SchemaObjectName,
                CreateFunctionStatement f => f.Name,
                CreateOrAlterFunctionStatement f => f.Name,
                CreateTriggerStatement t when t.TriggerObject?.Name != null => t.Name,
                CreateOrAlterTriggerStatement t when t.TriggerObject?.Name != null => t.Name,
                _ => null,
            };
            if (name?.Identifiers.Count == 1) offsets.Add(name.Identifiers[0].StartOffset);
        }

        // From the end, so the earlier offsets stay valid.
        string prefix = "[" + schema.Replace("]", "]]") + "].";
        var sb = new StringBuilder(sql);
        foreach (int offset in offsets.OrderByDescending(o => o))
            sb.Insert(offset, prefix);
        return sb.ToString();
    }
}
