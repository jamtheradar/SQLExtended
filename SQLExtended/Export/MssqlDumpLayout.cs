using System;
using System.Collections.Generic;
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
/// The MSSQLDump layout, as MSSQLDump v2.0.3 writes it with its default <c>-Security Roles</c>: folder names, file names,
/// file text and the companion files. Free of SMO and I/O so the tests can pin it. Every rule here copies
/// <c>Export-MssqlDump.ps1</c> or <c>Write-MssqlInstall.ps1</c>, not a preference of ours; where it differs from the
/// SQLExtended layout, it is because MSSQLDump does it that way, and a difference would show in every file of a compare
/// between the two tools. Each method names the PowerShell function it copies, so the next version can be diffed against it.
/// </summary>
internal static class MssqlDumpLayout
{
    /// <summary>The folder MSSQLDump writes database-level permissions to, in <see cref="DatabasePermissionsFile"/>.</summary>
    public const string SecurityFolder = "security";

    /// <summary>The database-level permissions file, <c>security/Database.sql</c>.</summary>
    public const string DatabasePermissionsFile = "Database.sql";

    /// <summary>
    /// The folders this layout writes. MSSQLDump also has xmlschema, rule, default, partition, fulltext and
    /// securitypolicy; the folder export does not script those types in either layout, so they are not claimed here,
    /// and a re-export never deletes MSSQLDump's own files from them.
    /// </summary>
    public static readonly string[] TypeFolders = { "table", "view", "sp", "udf", "type", "seq", "synonym", "schema", "trigger", "role", SecurityFolder };

    /// <summary>
    /// The schemas every database has. MSSQLDump writes no file for them, but their permissions go in
    /// <c>security/Database.sql</c>. Compared case-sensitively, as v2.0.3 does.
    /// </summary>
    public static readonly string[] BuiltInSchemas =
    {
        "dbo", "guest", "sys", "INFORMATION_SCHEMA", "db_owner", "db_accessadmin", "db_securityadmin", "db_ddladmin",
        "db_backupoperator", "db_datareader", "db_datawriter", "db_denydatareader", "db_denydatawriter",
    };

    /// <summary>
    /// The MSSQLDump folder for one of <see cref="ExportFileNaming.TypeFolders"/>, or null for a type MSSQLDump doesn't export
    /// (assemblies, and users, which only its <c>-Security Full</c> writes), which this layout then leaves out.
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
        ExportFileNaming.Roles => "role",
        ExportFileNaming.Assemblies or ExportFileNaming.Users => null,
        _ => throw new ArgumentOutOfRangeException(nameof(sqlExtendedFolder), sqlExtendedFolder, "No MSSQLDump folder for this type."),
    };

    /// <summary>The folders whose CREATE names MSSQLDump schema-qualifies: <see cref="QualifyModuleNames"/>.</summary>
    public static bool QualifiesModules(string sqlExtendedFolder)
        => sqlExtendedFolder is ExportFileNaming.Tables or ExportFileNaming.Views or ExportFileNaming.StoredProcedures or ExportFileNaming.Functions;

    // ---- File names ------------------------------------------------------------------------------------------------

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
    /// The name of one of a file's companion files: <c>dbo.Order.Table.sql</c> → <c>dbo.Order.Table.keys.sql</c>, as
    /// <c>[IO.Path]::ChangeExtension($path, "$phase.sql")</c> does.
    /// </summary>
    public static string CompanionFileName(string fileName, string phase) => Path.ChangeExtension(fileName, phase + ".sql");

    /// <summary>
    /// MSSQLDump's object order within one SMO collection, which decides which of two names that differ only in case gets
    /// the "~2": since v2.0.3 an ordinal comparison of schema, then name (before, it was the current culture's).
    /// </summary>
    public static int CompareNames(string schemaA, string nameA, string schemaB, string nameB)
    {
        int bySchema = string.CompareOrdinal(schemaA ?? "", schemaB ?? "");
        return bySchema != 0 ? bySchema : string.CompareOrdinal(nameA ?? "", nameB ?? "");
    }

    // ---- Statement text --------------------------------------------------------------------------------------------

    /// <summary>
    /// A file's text from SMO's batches: blank batches dropped, each one's trailing whitespace trimmed (its leading
    /// whitespace and its own line endings kept), then a GO line unless the batch already ends with one, all joined with
    /// LF and ending in one. MSSQLDump writes its own separators as LF on every platform; the definitions keep theirs.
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
        return lines.Count == 0 ? "" : string.Join("\n", lines) + "\n";
    }

    /// <summary>
    /// A name as MSSQLDump writes it into SQL (<c>ConvertTo-MssqlIdentifier</c>): bare when it is a regular identifier the
    /// parser accepts, otherwise bracketed. So <c>lab</c> stays <c>lab</c> and <c>public</c>, a reserved word, is <c>[public]</c>.
    /// </summary>
    public static string Identifier(string name)
    {
        name ??= "";
        if (Regex.IsMatch(name, @"\A[\p{L}_][\p{L}\p{Nd}_@$#]*\z") && NewParser().ValidateIdentifier(name)) return name;
        return "[" + name.Replace("]", "]]") + "]";
    }

    /// <summary>
    /// Prefixes the schema to the name in a CREATE (or CREATE OR ALTER) PROCEDURE, VIEW, FUNCTION or DML TRIGGER that
    /// names its object with one part, as MSSQLDump's <c>Add-ModuleSchema</c> does: a module's stored text keeps whatever
    /// name it was created with, and an unqualified one would be created in the installing user's default schema. Text
    /// the parser rejects is returned unchanged (MSSQLDump warns and does the same).
    /// </summary>
    public static string QualifyModuleNames(string sql, string schema)
    {
        if (string.IsNullOrWhiteSpace(schema) || string.IsNullOrEmpty(sql)) return sql;

        TSqlFragment tree = Parse(sql, out var errors);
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
        string prefix = Identifier(schema) + ".";
        var sb = new StringBuilder(sql);
        foreach (int offset in offsets.OrderByDescending(o => o))
            sb.Insert(offset, prefix);
        return sb.ToString();
    }

    /// <summary>
    /// One of SMO's batches with its permissions limited to roles and <c>public</c>, as <c>ConvertTo-MssqlScopedPermission</c>
    /// does under <c>-Security Roles</c>: a GRANT, DENY or REVOKE to a user is dropped (null), and a grantor other than dbo
    /// becomes dbo, since the package issues every permission as dbo. Anything that isn't a permission is returned as it is.
    /// Throws where MSSQLDump does: a statement whose grantees can't be read, or one naming a role and a user together.
    /// </summary>
    public static string ScopePermission(string sql, ISet<string> roles)
    {
        if (sql == null || !Regex.IsMatch(sql, @"\A\s*(?:GRANT|DENY|REVOKE)\b", RegexOptions.IgnoreCase)) return sql;

        TSqlFragment tree = Parse(sql, out var errors);
        var statements = (tree as TSqlScript)?.Batches.SelectMany(b => b.Statements).ToList() ?? new List<TSqlStatement>();
        if (errors.Count > 0 || statements.Count != 1 || statements[0] is not SecurityStatement security || security.Principals.Count == 0)
            throw new InvalidOperationException("SMO returned a permission statement whose grantee scope could not be verified.");

        int kept = 0;
        foreach (SecurityPrincipal principal in security.Principals)
        {
            string name = principal.Identifier != null ? principal.Identifier.Value : principal.PrincipalType.ToString();
            if (roles == null || roles.Contains(name) || string.Equals(name, "public", StringComparison.OrdinalIgnoreCase)) kept++;
        }
        if (kept == 0) return null;
        if (kept != security.Principals.Count) throw new InvalidOperationException("SMO combined roles and users in one permission statement.");

        Identifier grantor = security.AsClause;
        if (grantor != null && !string.Equals(grantor.Value, "dbo", StringComparison.Ordinal))
        {
            if (roles == null)
                throw new InvalidOperationException("Delegated object permissions require explicit grant ordering.");
            return sql.Remove(grantor.StartOffset, grantor.FragmentLength).Insert(grantor.StartOffset, "dbo");
        }
        return sql;
    }

    /// <summary>
    /// A database DDL trigger's batches as MSSQLDump writes them: an enabled trigger loses SMO's <c>ENABLE TRIGGER</c> and
    /// gains <c>DISABLE TRIGGER x ON DATABASE;</c> (its <c>Install.sql</c> enables them all at the end, so one cannot fire
    /// while the rest are created), and a trigger set to fire first or last for an event gets its
    /// <c>sp_settriggerorder</c> call. <paramref name="orders"/> are the trigger's rows from
    /// <see cref="DatabaseTriggerOrderSql"/>, in that query's order.
    /// </summary>
    public static List<string> DdlTriggerBatches(IEnumerable<string> batches, string triggerName, bool enabled, IEnumerable<(string Event, string Order)> orders)
    {
        string identifier = Identifier(triggerName);
        var result = batches.ToList();
        if (enabled)
        {
            result.RemoveAll(b => Regex.IsMatch(b, @"\A\s*ENABLE\s+TRIGGER\b", RegexOptions.IgnoreCase));
            result.Add($"DISABLE TRIGGER {identifier} ON DATABASE;");
        }
        string quoted = identifier.Replace("'", "''");
        foreach (var (evt, order) in orders ?? Enumerable.Empty<(string, string)>())
            result.Add($"EXEC sys.sp_settriggerorder @triggername=N'{quoted}', @order=N'{order}', @stmttype=N'{evt}', @namespace=N'DATABASE';");
        return result;
    }

    /// <summary>MSSQLDump's <c>Get-MssqlDatabaseTriggerOrder</c>: name, event, and First (is_first = 1) or Last.</summary>
    public const string DatabaseTriggerOrderSql = @"SELECT t.name, e.type_desc, e.is_first
FROM sys.triggers AS t
JOIN sys.trigger_events AS e ON e.object_id = t.object_id
WHERE t.parent_class = 0 AND (e.is_first = 1 OR e.is_last = 1)
ORDER BY t.name COLLATE Latin1_General_100_BIN2, e.type_desc COLLATE Latin1_General_100_BIN2;";

    /// <summary>
    /// MSSQLDump's <c>Assert-MssqlRolePermissionProjection</c>: a row means a role holds the same permission from two
    /// grantors, which cannot be issued together as dbo, and MSSQLDump refuses the export.
    /// </summary>
    public const string RolePermissionConflictSql = @"SELECT TOP (1) 1
FROM sys.database_permissions AS p
JOIN sys.database_principals AS r ON r.principal_id = p.grantee_principal_id AND r.type = 'R'
JOIN sys.database_permissions AS q ON q.class = p.class AND q.major_id = p.major_id
    AND q.grantee_principal_id = p.grantee_principal_id AND q.type = p.type
    AND q.grantor_principal_id <> p.grantor_principal_id
    AND (q.minor_id = p.minor_id OR q.minor_id = 0 OR p.minor_id = 0);";

    /// <summary>MSSQLDump's <c>Get-MssqlBuiltInUserWithPermission</c>: built-in users (dbo, guest, …) that something is granted on.</summary>
    public const string BuiltInUsersWithPermissionSql = @"SELECT DISTINCT u.name
FROM sys.database_permissions AS p
JOIN sys.database_principals AS u ON u.principal_id = p.major_id
WHERE p.class = 4 AND u.principal_id BETWEEN 1 AND 4
ORDER BY u.name;";

    /// <summary>
    /// One database-level permission as <c>Get-MssqlDatabasePermissionScript</c> writes it under <c>-Security Roles</c>:
    /// <c>GRANT CONNECT TO [public] AS dbo;</c>. <paramref name="state"/> is SMO's PermissionState name.
    /// </summary>
    public static string DatabasePermission(string state, string actions, string grantee)
    {
        string identity = Identifier(grantee);
        string line = state switch
        {
            "Grant" => $"GRANT {actions} TO {identity}",
            "GrantWithGrant" => $"GRANT {actions} TO {identity} WITH GRANT OPTION",
            "Deny" => $"DENY {actions} TO {identity}",
            "Revoke" => $"REVOKE {actions} FROM {identity}",
            _ => null,
        };
        return line == null ? null : line + " AS dbo;";
    }

    /// <summary>The text of <c>security/Database.sql</c>: each statement followed by a GO, as the installer's permission step writes it.</summary>
    public static string DatabasePermissionsScript(IEnumerable<string> statements)
        => string.Concat(statements.Select(s => s + "\nGO\n")).TrimStart('\r', '\n');

    // ---- Companion files (Write-MssqlInstall) ------------------------------------------------------------------------

    /// <summary>The file a batch goes to: the object's own file, or one of the companion files beside it.</summary>
    public const string MainPhase = "main";

    /// <summary>
    /// An object's text split the way <c>Write-MssqlInstall</c> writes it: the object's own file (<see cref="MainPhase"/>)
    /// first, then a companion file for each later phase that has batches — <c>keys</c> (foreign keys and their CHECK),
    /// <c>triggers</c> (a table's or view's triggers), <c>properties</c> (extended properties and other EXECs),
    /// <c>security</c> (permissions and role memberships) and <c>fulltext</c> (full-text indexes). A SET batch goes with the
    /// batch after it, so a trigger's <c>SET QUOTED_IDENTIFIER</c> moves with the trigger; a batch whose statements belong to
    /// different phases stays in the object's file. References naming <paramref name="sourceDatabase"/> lose that part
    /// (<c>[Db].lab.T</c> → <c>lab.T</c>), and a graph table's unique index on its node or edge id is folded into the CREATE
    /// TABLE. When nothing moves and nothing is rewritten, the object's file is <paramref name="ddl"/> unchanged. Text the
    /// parser rejects is written whole to the object's file, as MSSQLDump does.
    /// </summary>
    /// <param name="ddl">The file's text: <see cref="Script"/>'s output, after <see cref="QualifyModuleNames"/>.</param>
    /// <param name="folder">The MSSQLDump folder (<c>table</c>, <c>view</c>, …).</param>
    /// <param name="ddlTrigger">A database DDL trigger, whose batches all stay in its own file.</param>
    /// <param name="databaseNames">The server's comparer for database names; null for case-insensitive.</param>
    public static List<(string Phase, string Text)> Split(string ddl, string folder, bool ddlTrigger, string sourceDatabase, IComparer<string> databaseNames = null)
    {
        databaseNames ??= StringComparer.OrdinalIgnoreCase;
        string sql = ddl ?? "";
        bool unchanged = true;

        if (folder == "table" && Regex.IsMatch(sql, @"\bAS\s+(?:NODE|EDGE)\b", RegexOptions.IgnoreCase))
        {
            string rewritten = ConvertGraphIndex(sql);
            unchanged = string.Equals(rewritten, sql, StringComparison.Ordinal);
            sql = rewritten;
        }

        TSqlFragment ast = Parse(sql, out var errors);
        if (errors.Count > 0 || ast is not TSqlScript script)
            return new List<(string, string)> { (MainPhase, unchanged ? ddl : (ddl ?? "").TrimStart('\r', '\n')) };

        bool hasTableTriggers = folder is "table" or "view";
        var inlineTriggerNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batches = new List<Batch>();
        foreach (var span in BatchSpans(sql, script))
        {
            var groups = span.Ast.Statements.Select(s => PhaseOf(s, ddlTrigger, hasTableTriggers))
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            string group = groups.Count == 1 ? groups[0] : MainPhase;
            var triggerNames = hasTableTriggers ? TriggerBatchNames(span.Ast.Statements).ToArray() : Array.Empty<string>();
            if (group == MainPhase) inlineTriggerNames.UnionWith(triggerNames);
            batches.Add(new Batch(group, span.Ast, span.Text, span.Start, span.HasGo, triggerNames));
        }

        // A trigger whose ENABLE or ordering is in a batch kept in the object's file stays there with it, and so does every
        // trigger linked to it by a batch naming several (an ALL names every trigger).
        if (inlineTriggerNames.Count > 0)
        {
            var candidates = batches.Where(b => b.Group == "triggers").ToList();
            int previous = -1;
            while (!inlineTriggerNames.Contains("") && previous != inlineTriggerNames.Count)
            {
                previous = inlineTriggerNames.Count;
                foreach (var b in candidates)
                    if (b.TriggerNames.Contains("") || inlineTriggerNames.Overlaps(b.TriggerNames))
                        inlineTriggerNames.UnionWith(b.TriggerNames);
            }
            foreach (var b in candidates)
                if (inlineTriggerNames.Contains("") || inlineTriggerNames.Overlaps(b.TriggerNames))
                    b.Group = MainPhase;
        }

        // SET options belong to the batch after them, especially a separate CREATE TRIGGER.
        var steps = new List<(string Phase, List<Batch> Batches)> { (MainPhase, new List<Batch>()) };
        var sets = new List<Batch>();
        foreach (var b in batches)
        {
            if (b.Group == "set") { sets.Add(b); continue; }
            var step = steps.FirstOrDefault(s => s.Phase == b.Group);
            if (step.Batches == null) steps.Add(step = (b.Group, new List<Batch>()));
            step.Batches.AddRange(sets);
            sets.Clear();
            step.Batches.Add(b);
        }
        steps[0].Batches.AddRange(sets);

        bool late = steps.Count > 1;
        var files = new List<(string, string)>();
        foreach (var (phase, stepBatches) in steps)
        {
            var text = new StringBuilder();
            foreach (var b in stepBatches)
            {
                string batchText = ShortenSelfReferences(b.Text, b.Ast, b.Start, sourceDatabase, databaseNames);
                if (phase == MainPhase && !string.Equals(batchText, b.Text, StringComparison.Ordinal)) unchanged = false;
                if (!b.HasGo) batchText = batchText.TrimEnd() + "\nGO\n";
                else if (!batchText.EndsWith("\n") && !batchText.EndsWith("\r")) batchText += "\n";
                text.Append(batchText);
            }
            string body = text.ToString().TrimStart('\r', '\n');
            if (phase == MainPhase && !late && unchanged && !string.IsNullOrEmpty(ddl)) body = ddl;
            files.Add((phase, body));
        }
        return files;
    }

    private sealed class Batch(string group, TSqlBatch ast, string text, int start, bool hasGo, string[] triggerNames)
    {
        public string Group { get; set; } = group;
        public TSqlBatch Ast { get; } = ast;
        public string Text { get; } = text;
        public int Start { get; } = start;
        public bool HasGo { get; } = hasGo;
        public string[] TriggerNames { get; } = triggerNames;
    }

    /// <summary>The phase one statement belongs to: the classification in <c>Write-MssqlInstall</c>.</summary>
    private static string PhaseOf(TSqlStatement statement, bool ddlTrigger, bool hasTableTriggers)
    {
        string kind = statement.GetType().Name;
        if (ddlTrigger) return MainPhase;
        if (kind == "PredicateSetStatement") return "set";
        if (kind is "GrantStatement" or "DenyStatement" or "RevokeStatement" or "AlterRoleStatement") return "security";
        if (kind is "CreateFullTextIndexStatement" or "AlterFullTextIndexStatement") return "fulltext";
        if (statement is AlterTableAddTableElementStatement add && add.Definition?.TableConstraints.Any(c => c is ForeignKeyConstraintDefinition) == true) return "keys";
        if (kind == "AlterTableConstraintModificationStatement") return "keys";
        if (hasTableTriggers && kind is "CreateTriggerStatement" or "AlterTableTriggerModificationStatement" or "EnableDisableTriggerStatement") return "triggers";
        if (statement is ExecuteStatement execute) return IsTriggerOrderCall(execute) ? "triggers" : "properties";
        return MainPhase;
    }

    /// <summary><c>Get-MssqlTriggerBatchName</c>: the triggers a batch creates or enables; "" for an ALL.</summary>
    private static IEnumerable<string> TriggerBatchNames(IEnumerable<TSqlStatement> statements)
    {
        foreach (var statement in statements)
        {
            switch (statement)
            {
                case TriggerStatementBody body:
                    yield return body.Name?.BaseIdentifier?.Value;
                    break;
                case EnableDisableTriggerStatement enable:
                    if (enable.All) { yield return ""; break; }
                    foreach (var name in enable.TriggerNames) yield return name.BaseIdentifier?.Value;
                    break;
                case AlterTableTriggerModificationStatement modify:
                    if (modify.All) { yield return ""; break; }
                    foreach (var name in modify.TriggerNames) yield return name.Value;
                    break;
            }
        }
    }

    /// <summary><c>Test-MssqlTriggerOrderCall</c>: a plain <c>sp_settriggerorder</c> call on a DML trigger.</summary>
    private static bool IsTriggerOrderCall(ExecuteStatement statement)
    {
        var spec = statement.ExecuteSpecification;
        if (spec == null || spec.Variable != null || spec.ExecuteContext != null || statement.Options.Count > 0) return false;
        if (spec.ExecutableEntity is not ExecutableProcedureReference entity) return false;
        var procedure = entity.ProcedureReference?.ProcedureReference;
        if (procedure == null) return false;
        var name = procedure.Name;
        if (spec.LinkedServer != null || name == null || name.Identifiers.Count > 2
            || (name.Identifiers.Count == 2 && !string.Equals(name.SchemaIdentifier?.Value, "sys", StringComparison.OrdinalIgnoreCase))
            || procedure.FragmentLength != name.FragmentLength
            || !string.Equals(name.BaseIdentifier?.Value, "sp_settriggerorder", StringComparison.OrdinalIgnoreCase)) return false;

        var arguments = new Dictionary<string, ScalarExpression>(StringComparer.OrdinalIgnoreCase);
        string[] known = { "@triggername", "@order", "@stmttype", "@namespace" };
        foreach (var parameter in entity.Parameters)
        {
            if (parameter.Variable == null || parameter.IsOutput) return false;
            string key = parameter.Variable.Name;
            if (!known.Contains(key, StringComparer.OrdinalIgnoreCase) || arguments.ContainsKey(key)) return false;
            arguments[key] = parameter.ParameterValue;
        }

        arguments.TryGetValue("@triggername", out var trigger);
        arguments.TryGetValue("@order", out var order);
        arguments.TryGetValue("@stmttype", out var type);
        if (trigger is not StringLiteral triggerName
            || (arguments.TryGetValue("@namespace", out var ns) && ns is not NullLiteral)
            || order is not StringLiteral orderValue || !new[] { "First", "Last", "None" }.Contains(orderValue.Value, StringComparer.OrdinalIgnoreCase)
            || type is not StringLiteral typeValue || !new[] { "INSERT", "UPDATE", "DELETE" }.Contains(typeValue.Value, StringComparer.OrdinalIgnoreCase)) return false;

        string value = triggerName.Value.Trim();
        if (value.Length == 0) return false;
        SchemaObjectName parsed;
        using (var reader = new StringReader(value))
            parsed = NewParser().ParseSchemaObjectName(reader, out var nameErrors) is var n && nameErrors.Count == 0 ? n : null;
        return parsed != null && parsed.FragmentLength == value.Length && parsed.Identifiers.Count <= 2 && parsed.Identifiers.All(i => !string.IsNullOrEmpty(i.Value));
    }

    private readonly struct Span(TSqlBatch ast, int start, string text, bool hasGo)
    {
        public TSqlBatch Ast { get; } = ast;
        public int Start { get; } = start;
        public string Text { get; } = text;
        public bool HasGo { get; } = hasGo;
    }

    /// <summary>
    /// <c>Get-MssqlBatchSpan</c>: each batch with statements and the text it owns, from where the previous one ended to the end
    /// of the line holding its GO (the last batch runs to the end of the text).
    /// </summary>
    private static IEnumerable<Span> BatchSpans(string sql, TSqlScript script)
    {
        var batches = script.Batches.Where(b => b.Statements.Count > 0).ToList();
        var separators = script.ScriptTokenStream.Where(t => t.TokenType == TSqlTokenType.Go).ToList();
        int separator = 0, start = 0;
        for (int i = 0; i < batches.Count; i++)
        {
            int batchEnd = batches[i].StartOffset + batches[i].FragmentLength;
            while (separator < separators.Count && separators[separator].Offset < batchEnd) separator++;
            bool hasGo = separator < separators.Count;
            int end = sql.Length;
            if (hasGo && i < batches.Count - 1)
            {
                int lineEnd = sql.IndexOfAny(new[] { '\r', '\n' }, separators[separator].Offset);
                end = lineEnd + 1;
                if (sql[lineEnd] == '\r' && end < sql.Length && sql[end] == '\n') end++;
            }
            yield return new Span(batches[i], start, sql.Substring(start, end - start), hasGo);
            start = end;
        }
    }

    /// <summary>The references <c>MssqlInstallAstVisitor</c> collects for <see cref="ShortenSelfReferences"/>.</summary>
    private sealed class ReferenceVisitor : TSqlFragmentVisitor
    {
        public List<SchemaObjectName> Names { get; } = new();
        public List<MultiPartIdentifier> FunctionTargets { get; } = new();
        public List<MultiPartIdentifier> QualifiedColumns { get; } = new();
        public List<ExecuteInsertSource> InsertExecutions { get; } = new();

        public override void ExplicitVisit(SchemaObjectName node) { Names.Add(node); base.ExplicitVisit(node); }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers.Count == 4) QualifiedColumns.Add(node.MultiPartIdentifier);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecuteInsertSource node) { InsertExecutions.Add(node); base.ExplicitVisit(node); }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget target) FunctionTargets.Add(target.MultiPartIdentifier);
            base.ExplicitVisit(node);
        }
    }

    /// <summary>
    /// <c>Convert-MssqlSelfReferenceText</c>: drops the database part from a static reference to the source database —
    /// three-part object names, two-part function call targets and four-part column references — keeping any comment or
    /// whitespace between the parts, and leaving string literals alone. <paramref name="origin"/> is where
    /// <paramref name="text"/> starts in the parsed script.
    /// </summary>
    private static string ShortenSelfReferences(string text, TSqlBatch batch, int origin, string sourceDatabase, IComparer<string> databaseNames)
    {
        if (string.IsNullOrEmpty(sourceDatabase)) return text;
        var visitor = new ReferenceVisitor();
        batch.Accept(visitor);

        var prefixes = new List<(Identifier First, Identifier Next)>();
        foreach (var reference in visitor.Names)
        {
            var ids = reference.Identifiers;
            if (ids.Count == 3 && databaseNames.Compare(ids[0].Value, sourceDatabase) == 0)
                prefixes.Add((ids[0], !string.IsNullOrEmpty(ids[1].Value) ? ids[1] : ids[2]));
        }
        foreach (var target in visitor.FunctionTargets)
        {
            var ids = target.Identifiers;
            if (ids.Count == 2 && databaseNames.Compare(ids[0].Value, sourceDatabase) == 0) prefixes.Add((ids[0], ids[1]));
        }
        foreach (var column in visitor.QualifiedColumns)
        {
            var ids = column.Identifiers;
            if (databaseNames.Compare(ids[0].Value, sourceDatabase) == 0 && !string.IsNullOrEmpty(ids[1].Value) && !string.IsNullOrEmpty(ids[2].Value) && !string.IsNullOrEmpty(ids[3].Value))
                prefixes.Add((ids[0], ids[1]));
        }

        var tokens = batch.ScriptTokenStream;
        var edits = new Dictionary<int, (int Length, string Text)>();
        foreach (var (first, next) in prefixes)
        {
            int start = first.StartOffset - origin;
            int end = next.StartOffset - origin;
            var trivia = new StringBuilder();
            for (int i = first.LastTokenIndex + 1; i < next.FirstTokenIndex; i++)
                if (tokens[i].TokenType != TSqlTokenType.Dot) trivia.Append(tokens[i].Text);
            string between = trivia.ToString();
            if (between.Length == 0 && start > 0 && IsWordChar(text[start - 1]) && end < text.Length && IsWordChar(text[end])) between = " ";
            edits[start] = (end - start, between);
        }

        foreach (int start in edits.Keys.OrderByDescending(k => k))
            text = text.Remove(start, edits[start].Length).Insert(start, edits[start].Text);
        return text;
    }

    private static bool IsWordChar(char c) => Regex.IsMatch(c.ToString(), @"[\w@#$]");

    /// <summary>
    /// <c>Convert-MssqlGraphIndex</c>: a node or edge table whose CREATE TABLE has no unique index on its <c>$node_id</c> /
    /// <c>$edge_id</c>, followed by a separate unique CREATE INDEX on it, gets that index folded into the CREATE TABLE —
    /// otherwise SQL Server generates one of its own when the table is created and the separate one duplicates it.
    /// </summary>
    private static string ConvertGraphIndex(string sql)
    {
        if (!Regex.IsMatch(sql, @"\bAS\s+(?:NODE|EDGE)\b|\$(?:node|edge)_id\b", RegexOptions.IgnoreCase)) return sql;
        if (Parse(sql, out var errors) is not TSqlScript script || errors.Count > 0) return sql;

        var tables = new Dictionary<string, (int Offset, ColumnType Identity, string[] Columns)>(StringComparer.Ordinal);
        var edits = new List<(int Offset, int Length, string Text)>();
        foreach (var statement in script.Batches.SelectMany(b => b.Statements))
        {
            if (statement is CreateTableStatement create && (create.AsNode || create.AsEdge) && create.SchemaObjectName.Identifiers.Count == 2 && create.Definition != null)
            {
                string key = string.Join("\0", create.SchemaObjectName.Identifiers.Select(i => i.Value));
                var identity = create.AsNode ? ColumnType.PseudoColumnGraphNodeId : ColumnType.PseudoColumnGraphEdgeId;
                var inline = create.Definition.Indexes.Where(i => i.Unique).Select(i => i.Columns)
                    .Concat(create.Definition.TableConstraints.OfType<UniqueConstraintDefinition>().Select(u => u.Columns));
                if (!inline.Any(columns => columns.Count == 1 && columns[0].Column?.ColumnType == identity))
                    tables[key] = (create.Definition.StartOffset + create.Definition.FragmentLength, identity,
                        create.Definition.ColumnDefinitions.Select(c => c.ColumnIdentifier.Value).ToArray());
            }
            else if (statement is CreateIndexStatement index && index.Unique && index.Columns.Count == 1 && index.FilterPredicate == null
                && index.FileStreamOn == null && index.OnName.Identifiers.Count == 2)
            {
                string key = string.Join("\0", index.OnName.Identifiers.Select(i => i.Value));
                if (!tables.TryGetValue(key, out var table) || index.Columns[0].Column?.ColumnType != table.Identity) continue;
                // An INCLUDE column added by a later ALTER TABLE is unavailable in CREATE TABLE.
                if (index.IncludeColumns.Any(c => c.ColumnType == ColumnType.Regular && Array.IndexOf(table.Columns, c.MultiPartIdentifier.Identifiers.Last().Value) < 0)) continue;
                string clause = InlineGraphIndex(index, sql);
                if (clause == null) continue;
                edits.Add((table.Offset, 0, ", " + clause));
                edits.Add((index.StartOffset, index.FragmentLength, ""));
                tables.Remove(key);
            }
        }

        foreach (var edit in edits.OrderByDescending(e => e.Offset))
            sql = sql.Remove(edit.Offset, edit.Length).Insert(edit.Offset, edit.Text);
        return sql;
    }

    /// <summary><c>Get-MssqlInlineGraphIndexSql</c>: the index as an inline INDEX clause, or null if an option can't be inlined.</summary>
    private static string InlineGraphIndex(CreateIndexStatement index, string sql)
    {
        string Text(TSqlFragment f) => sql.Substring(f.StartOffset, f.FragmentLength);

        var options = new List<string>();
        foreach (var option in index.IndexOptions)
        {
            if (option.OptionKind is IndexOptionKind.SortInTempDB or IndexOptionKind.DropExisting or IndexOptionKind.Online)
            {
                if ((option as IndexStateOption)?.OptionState != OptionState.Off) return null;
                continue;
            }
            if (option.OptionKind is not (IndexOptionKind.PadIndex or IndexOptionKind.FillFactor or IndexOptionKind.IgnoreDupKey
                or IndexOptionKind.StatisticsNoRecompute or IndexOptionKind.StatisticsIncremental or IndexOptionKind.AllowRowLocks
                or IndexOptionKind.AllowPageLocks or IndexOptionKind.OptimizeForSequentialKey or IndexOptionKind.DataCompression)) return null;
            options.Add(Text(option));
        }

        string suffix = options.Count > 0 ? " WITH (" + string.Join(", ", options) + ")" : "";
        if (index.OnFileGroupOrPartitionScheme != null) suffix += " ON " + Text(index.OnFileGroupOrPartitionScheme);
        string include = index.IncludeColumns.Count > 0 ? " INCLUDE (" + string.Join(", ", index.IncludeColumns.Select(Text)) + ")" : "";
        string kind = index.Clustered == true ? "CLUSTERED" : "NONCLUSTERED";
        return $"INDEX {Text(index.Name)} UNIQUE {kind} ({Text(index.Columns[0])}){include}{suffix}";
    }

    // ---- Parsing -----------------------------------------------------------------------------------------------------

    // TSql160Parser, as MSSQLDump uses: a newer grammar could accept text MSSQLDump rejects, and the other way round.
    private static TSql160Parser NewParser() => new(initialQuotedIdentifiers: true);

    /// <summary>
    /// <c>Read-MssqlInstallSql</c>: a parse, retried once for the one error MSSQLDump knows to be ScriptDom's rather than the
    /// SQL's — <c>WITH RECOMPILE</c> on <c>INSERT … EXEC</c> (46010), which is parsed again with those two words blanked out
    /// and accepted if every blanked option did belong to an INSERT … EXEC. Offsets stay those of <paramref name="sql"/>.
    /// </summary>
    internal static TSqlFragment Parse(string sql, out IList<ParseError> errors)
    {
        var parser = NewParser();
        TSqlFragment ast;
        using (var reader = new StringReader(sql))
            ast = parser.Parse(reader, out errors);
        if (errors.Count == 0 || ast == null) return ast;

        var tokens = ast.ScriptTokenStream;
        if (tokens == null) return ast;
        var analysis = new StringBuilder(sql);
        var expectedEnds = new HashSet<int>();
        foreach (var error in errors)
        {
            if (error.Number != 46010) return ast;
            var option = tokens.FirstOrDefault(t => t.Offset == error.Offset);
            if (option == null || option.TokenType != TSqlTokenType.Identifier || !string.Equals(option.Text, "RECOMPILE", StringComparison.OrdinalIgnoreCase)) return ast;
            int index = tokens.IndexOf(option) - 1;
            while (index >= 0 && IsTrivia(tokens[index])) index--;
            if (index < 0 || tokens[index].TokenType != TSqlTokenType.With) return ast;
            var with = tokens[index];
            do { index--; } while (index >= 0 && IsTrivia(tokens[index]));
            if (index < 0) return ast;
            expectedEnds.Add(tokens[index].Offset + tokens[index].Text.Length);
            foreach (var token in new[] { with, option })
                analysis.Remove(token.Offset, token.Text.Length).Insert(token.Offset, new string(' ', token.Text.Length));
        }

        TSqlFragment candidate;
        IList<ParseError> remaining;
        using (var reader = new StringReader(analysis.ToString()))
            candidate = parser.Parse(reader, out remaining);
        if (remaining.Count > 0 || candidate == null) return ast;

        var visitor = new ReferenceVisitor();
        candidate.Accept(visitor);
        foreach (var execution in visitor.InsertExecutions)
            expectedEnds.Remove(execution.StartOffset + execution.FragmentLength);
        if (expectedEnds.Count > 0) return ast;

        errors = remaining;
        return candidate;
    }

    private static bool IsTrivia(TSqlParserToken token)
        => token.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment;
}
