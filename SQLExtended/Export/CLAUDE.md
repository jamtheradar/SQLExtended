# Schema Export

`Export/SchemaExportService.cs` scripts schema out of SQL Server via SMO's `Scripter` in three shapes: a
whole database to one .sql file and a single object to one .sql file (both reached from the Object Explorer
menu), and — `ExportToFolder` — a folder tree of **one file per object, in a subfolder per type**, reached
from the Schema Cache window (database context menu, server context menu, or the Export toolbar button).

The folder export exists to be pointed at a **folder-compare tool** (WinMerge), and that goal, not
runnability, decides every choice in it:

- **Nothing volatile is written.** No export timestamp, no row counts, no manifest file, and
  `IncludeHeaders` is off — SMO's object header carries a script date, which alone would make every file in
  the tree differ on every export. A file differs only when the object's definition differs.
- **The path shape differs by scope on purpose.** A single-database export puts the type folders directly
  under the chosen folder; only a whole-server export inserts a database level. Two exports of the same
  database from two servers therefore line up file-for-file — a server or database name in the path would
  misalign every file and defeat the point.
- **Statement order is left exactly as SMO produced it.** SMO's child collections (indexes, constraints,
  triggers) are keyed and enumerated by name, so the output is already stable across servers. Re-sorting to
  "canonicalise" it would risk splitting a module's leading `SET ANSI_NULLS`/`QUOTED_IDENTIFIER` batches
  from its body for no gain.
- **`NoCollation` is left off** (unlike the single-file `ExportDatabase`, which sets it). SMO then emits
  `COLLATE` only where a column departs from the database default — a real difference worth seeing, rather
  than the noise that scripting every collation would produce.
- Line endings are normalised to CRLF (a definition stored with bare LFs would otherwise read as a
  whole-file difference), and files are UTF-8 **with** a BOM so SSMS doesn't open non-ASCII identifiers as
  ANSI. Both sides of a compare get both, so neither costs diff noise.
- **A re-export offers to delete the previous scripts first.** Writing over the top leaves the scripts of
  dropped objects in place, and the next compare reports them as present on both servers — the diff would be
  wrong in the one direction the tool is trusted for. Deletion only ever touches `.sql` files inside the layout's
  own folders (`ExportFileNaming.OwnedFoldersFor`: the ones it writes, and the ones earlier versions wrote), and filters on the extension rather than trusting the `*.sql`
  wildcard (Windows matches three-character extension patterns against longer ones, so the pattern alone
  would also catch a `.sqlproj`).
- `db.PrefetchObjects` + `SetDefaultInitFields(type, true)` per scripted type: without them SMO lazy-loads
  per property and a few hundred objects becomes thousands of round trips.
- **`Scripter.PrefetchObjects = false`**, because the database-level prefetch above has already done the work.
  The scripter is handed one object per call, and with its own prefetch on (the default) it re-ran the prefetch
  queries for that single object every time. On a remote server that cost 1–2 s per table, while procedures,
  which have no child collections, went at over 100 a second. A 7,185-table database took 3 h 43 m. Each type's
  progress line reports its time and query count (`ServerConnection.StatementExecuted`). A type whose query count
  grows with its object count is going back to the server per object.
- **`CollectGroups` enumerates modules *before* prefetching them, and tables *after*.** Enumerating loads the objects
  with the default init fields (all of them), and the prefetch then fills in the scripting fields on those same
  objects. Modules need that order: the procedure (and, on LocalDB, view) prefetch leaves out `IsEncrypted`, which
  `ScriptCreate` reads first, so SMO re-initialised each one (2 queries a procedure on a real server, 2 a view on
  LocalDB, 0 after the swap). Tables need the opposite: their default fields include row counts and space used, and
  enumerating 7,185 tables first took 6.7 minutes, against 23 s when the prefetch creates them.
- **View columns are bulk-loaded with every property (`LoadViewColumns`).** On a real server the view prefetch
  loaded columns with too few properties, and scripting read one it had left out, which re-initialises that column
  alone, looked up by name: 5,779 queries for 1,434 views, 8.4 minutes. `SetDefaultInitFields(typeof(Column), true)`
  plus `db.InitChildCollection("View/Column", forScripting: false)` is one query. `forScripting: true` loads the same
  short list as the prefetch, so it doesn't help. The column defaults are put back afterwards, so table columns load as
  before. Reproduced on LocalDB by reading column properties after the prefetch: 3 queries per view, 0 after.
- **When a type is slow, read the log, not the code.** A failed prefetch is logged, not swallowed. When a type's query
  count is over its object count (and over 50), the progress log lists its three most repeated statements. That is
  how the view columns were found, after one wrong guess.
- Each type group and each object is collected/scripted in its own try/catch, and each database in a server
  export too — one type the edition or permission set disallows costs one folder and a warning, not the
  export. Cancellation is reported on the result rather than thrown, so the caller can still say how much of
  the tree was written; the files on disk are real and the user has to be told about them.

## What each file holds (issue #21's second half)

The SQLExtended layout follows the layout walterstypula proposed on issue #21: one file holds everything that belongs to
its object. The folders are `Tables`, `Views`, `Synonyms`, `Stored Procedures`, `Functions`, `Assemblies`,
`Types\User-defined Data Types` (table types and alias types together; they share one namespace), `Sequences`,
`Security\Users`, `Security\Roles`, `Security\Schemas` and `Database Triggers`. The names are constants on
`ExportFileNaming`; use them, never a literal.

- **Two folders are nested, so a type folder is a relative path, not a name.** `IsTypeFolder` compares whole paths
  (`Security` alone is not one), the clean-up looks each one up by path under the root and under each database folder,
  and an emptied folder takes its emptied parent with it (`TryDeleteEmptyUpTo`), stopping at the export's root.
- **The old names are still owned** (`ExportFileNaming.RenamedFolders`: `Table Types`, `User-Defined Types`, `Schemas`).
  They are never written, but a re-export into an old export's folder cleans them, and SchemaExporter's mirror deletes
  them once their objects reach the new folder. Without that, every type and schema would sit in the tree twice.
- **Three options (`SchemaExportOptions`), all on by default**, in Settings > Schema Cache and in SchemaExporter's
  config. The MSSQLDump layout forces all three off, since its every rule copies MSSQLDump.
  - **Permissions** are read with **one query per database** (`ReadSecurity`: `sys.database_permissions` and
    `sys.database_role_members`), not SMO's `Permissions` option, which reads each object's permissions on its own:
    the per-object cost the prefetch notes above were all about. A failed read fails the database rather than
    writing every file without its permissions, which to SchemaExporter would look like every grant being revoked.
    Each file's statements are sorted in `SecurityIndex.ScriptFor`, never left in the server's row order. Database-wide
    permissions (class 0) go in the grantee's file, permissions *on* a user or role (class 4) in that principal's.
    Ones whose file isn't exported (dbo's CONNECT, anything granted to `public` at database level) are dropped.
  - **CREATE OR ALTER** is a token-stream rewrite (`ExportStatements.ToCreateOrAlter`), statement by statement, so a
    DML trigger in its table's file is rewritten and the table is not. Not SMO's `ScriptForCreateOrAlter`, which
    needs the server to be 2016 SP1 or later, and not a regex: a stored definition often starts with a comment.
    A decrypted module gets it too, after `NormalizeToCreate`.
  - **Users, roles and assemblies** add three groups. System users (dbo, guest, `##MS_…##`), fixed roles, `public`
    and system assemblies are left out. Each principal's file ends with `ALTER ROLE … ADD MEMBER` for the roles it is
    in, written by us rather than SMO (`IncludeDatabaseRoleMemberships`) for the same reason as permissions.
- Not exported: application roles, CLR user-defined types, certificates and keys. A contained user's password can't
  be scripted.

## The MSSQLDump layout (issue #21)

Settings > Schema Cache > **Folder layout** switches the Schema Cache window's export to the layout MSSQLDump
(github.com/magicprinc/mssqldump, a PowerShell exporter) writes, so the two tools' exports compare file-for-file. It
follows **MSSQLDump v2.0.3 with its default `-Security Roles`**. Every rule in `Export/MssqlDumpLayout.cs` is copied from
`Export-MssqlDump.ps1` or `Write-MssqlInstall.ps1`, not chosen, and several deliberately break the rules above. Don't
"fix" them to match the SQLExtended layout: the point is to match the other tool. Each method's summary names the
PowerShell function it copies, so a new MSSQLDump version can be diffed function by function; `MssqlDumpLayoutTests` and
`MssqlDumpSplitTests` pin the rules, shaped on MSSQLDump's own reference export (`tests/ExpectedExport` in its repo).

- Folders `table`, `view`, `sp`, `udf`, `type` (table types *and* alias types), `seq`, `synonym`, `schema`, `trigger`,
  `role`, and `security` for `security/Database.sql`. No users (only `-Security Full` writes them) and no assemblies.
  Files `schema.name.SmoType.sql` (`dbo.GetOrders.StoredProcedure.sql`), with `~2` on the stem for a case-only clash,
  decided by MSSQLDump's order: one SMO collection after another (alias types before table types), each sorted
  **ordinally** — v2.0.3 changed this from the current culture. Invalid characters become `_`; nothing is trimmed.
- UTF-8 **without** a BOM. **MSSQLDump writes its own `GO` lines with LF, and leaves SMO's text with whatever it has**
  (CRLF on Windows). So a file is mixed, and must stay mixed: normalising either way differs from every MSSQLDump file.
- **Companion files** (`MssqlDumpLayout.Split`, a port of `Write-MssqlInstall`'s per-object loop): an object's batches
  are sorted into phases and each later phase gets a file beside it, `dbo.Order.Table.keys.sql` and so on — `keys`
  (foreign keys, `CHECK CONSTRAINT`), `triggers` (a table's or view's triggers and `sp_settriggerorder`), `properties`
  (extended properties, bindings, any other EXEC), `security` (GRANT/DENY/REVOKE, `ALTER ROLE`), `fulltext`. A SET batch
  goes with the batch *after* it, so a trigger's `SET QUOTED_IDENTIFIER` moves with the trigger. A batch mixing phases
  stays in the object's file. A trigger whose ENABLE sits in a batch that stays behind stays with it. A DDL trigger keeps
  everything in its own file. When nothing moves and nothing is rewritten, the object's file is the scripted text exactly;
  otherwise it is the batches rejoined, which can differ in a line ending.
- **Rewrites inside a file**: a reference naming the database itself loses that part (`[Db].lab.T` → `lab.T`, compared
  with the server's own comparer, `Server.GetStringComparer()`), and a graph table's unique index on `$node_id` /
  `$edge_id` is folded into its CREATE TABLE. Unqualified CREATE names of procedures, views, functions and DML triggers
  get the schema, **bracketed only when it has to be** (`MssqlDumpLayout.Identifier`: `lab.`, but `[public]`).
- **Parsing is `TSql160Parser` plus MSSQLDump's one retry** (`MssqlDumpLayout.Parse`): `WITH RECOMPILE` on
  `INSERT … EXEC` (error 46010) is parsed again with those words blanked out. Text that still fails goes whole into the
  object's file, unqualified and unsplit, as MSSQLDump does.
- **Permissions come from SMO** (`Permissions`, `IncludeDatabaseRoleMemberships`, `Bindings` in `BuildMssqlDumpOptions`),
  not from `ReadSecurity`, because the text has to be SMO's. That is the per-object cost the notes above warn about, paid
  only in this layout. Each permission is then scoped (`ScopePermission`): one to a user is dropped, one to a role or
  `public` is kept, and a grantor other than dbo becomes dbo. A statement naming a role and a user together fails the
  object, where MSSQLDump fails the export.
- **A role holding one permission from two grantors fails the database** (`RolePermissionConflictSql`): MSSQLDump
  refuses to export it, so producing a tree here would compare against nothing.
- **`security/Database.sql`**: roles' and public's database-level permissions (sorted ordinally, `… AS dbo;`), then the
  built-in schemas' permissions, then those on the built-in users. Every database has two grants to public there, so
  nearly every export has this file.
- **DDL triggers**: an enabled one loses SMO's `ENABLE TRIGGER` and gains `DISABLE TRIGGER x ON DATABASE;` (MSSQLDump's
  Install.sql enables them all at the end), plus an `sp_settriggerorder` call for each first/last event.
- Its own scripting options: tables and views add DRI, triggers, full-text, XML and spatial indexes and data
  compression, and every other type gets none of them. So two scripters run, picked per object.
- Not written: `Install.sql`, `Install.warnings.txt`, and MSSQLDump's xmlschema, rule, default, partition, fulltext
  and securitypolicy folders, which this export doesn't script in either layout. A re-export cleans only the folders
  its layout writes (`ExportFileNaming.TypeFoldersFor`), so it never deletes MSSQLDump's own files from those.
- **None of this has been run against MSSQLDump's fixture database yet.** The tests pin each rule; whether SMO hands this
  export the same batches it hands MSSQLDump (same SMO version, same options) is only known after a real compare.
- Only the window uses it. Schema Compare's live sources and SchemaExporter read the tree back by the SQLExtended
  folder names, so they always pass the default. `MssqlDumpLayout.cs` is linked wherever `ExportFileNaming.cs` is,
  which is why SchemaExporter now references ScriptDom.

`Export/ExportFileNaming.cs` is deliberately free of SMO and I/O so the test project can link it
(`SQLExtended.Tests/Export/ExportFileNamingTests.cs`). Its job is that no two objects collapse onto one
file name: a case-sensitive collation allows both `[dbo].[Foo]` and `[dbo].[foo]`, names sanitize into each
other (`A/B` and `A\B`), and Windows silently strips trailing dots. Any of those silently drops an object,
and in a folder compare that reads as the object missing from one server — the one failure mode of this
feature nobody would notice.

In the Schema Cache window, **selection lives on the node objects** (`IsSelected`, bound TwoWay from the
item style, the same as `IsExpanded`) rather than on the tree containers. The tree's `ItemsSource` is
replaced wholesale every five seconds, so a container-held selection would not survive the next tick and the
Export button would lose its target. Selection is captured on every rebuild, including the
`capture: false` ones Expand/Collapse all use — that flag is only about expansion state, and letting it skip
selection would re-apply a stale one, aiming Export at whatever was selected two clicks ago. Status messages
that must outlive a rebuild (export outcomes, "no connection available") are written through `SetStatus(...,
sticky: true)`, since `Rebuild` otherwise overwrites the line with its counts within five seconds.
