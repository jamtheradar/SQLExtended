# Qualify Columns

`QualifyColumnsCommand` (Ctrl+B, Ctrl+Q — SQL Prompt's Qualify object names; SQLExtended menu and editor right-click) runs `ColumnQualifier` over the
selection, or the whole document when nothing is selected — the same rule as Format SQL — under one undo step.
It came from GitHub issue #3. **It shipped on Ctrl+K, Ctrl+Q and the shortcut never worked**: SSMS 22's own
`Extensions\Microsoft\SSMS.SqlFormatter` binds that chord to Format Document in the same Global scope, the shell
gives it to Microsoft's command, and neither the cache clear nor `/setup` changes that. (Since issue #8 it is on SQL Prompt's
Ctrl+B, Ctrl+Q; what follows is why its previous chord needed the editor scope, which still applies.) Its replacement, Ctrl+K, Ctrl+A, was
Edit.SwapAnchor in the Text Editor scope, which beats a Global binding — so it is bound in the **SQL Query Editor**
scope (`guidSqlQueryEditorScope`), which beats Text Editor. Check a new chord against
`ApplicationPrivateSettings.xml` (the shell's conflict records) and against the Text Editor scope's own bindings before shipping it. `ColumnQualifier` is free of the editor so the test project links it
(`SQLExtended.Tests/Qualify/ColumnQualifierTests.cs`); the command supplies the column lookup from the schema cache,
`LocalTableScanner` (temp tables, table variables) and `SystemCatalogCache` (`sys.`).

**Every wrong answer this pass can give is SQL that still runs.** A column prefixed with the wrong alias binds to that
table whenever it has a column of the same name; a select-list alias qualified in ORDER BY silently sorts by the
underlying column. So the rule throughout is: **prefix a column only when exactly one table can be proved to own it,
and leave it as written otherwise.** Leaving it is always the harmless direction — the status bar counts what was left.

- **Edits are spliced in at ScriptDom's token offsets, never regenerated.** Regenerating would reformat the user's
  script and lose comment placement (see `Formatting/CLAUDE.md` for how much work that took to get right). The output
  is re-parsed before it is written back, and a parse failure, or two overlapping edits, changes nothing.
- **Resolution follows SQL Server's own: innermost scope first, outward only when no table there has the column.** A
  scope containing any source whose columns are unknown (an uncached table, OPENJSON, PIVOT, a derived table with `*`)
  stops the search — the unknown source might own the column. More than one owner in a scope stops it too. Resolving to
  an outer scope also checks that no inner scope exposes the same name (`IsShadowed`).
- **A derived table cannot see the other tables of its FROM; an APPLY's right side can.** `ExplicitVisit(QueryDerivedTable)`
  drops the enclosing scope unless the table is the right side of CROSS/OUTER APPLY (`_lateral`). Getting this wrong
  qualifies a column with a sibling's alias, which would turn "invalid column" into a valid reference to the wrong table.
- **A CTE body sees nothing of the query using it**, and a one-part name matching a CTE of the statement takes the CTE's
  columns (its column list, else its first branch's select list), hiding any real table of that name.
- **ORDER BY is three different things.** A query's own ORDER BY may name a select-list alias, which wins over a column
  of the same name, so those are left. A UNION's ORDER BY names the union's output columns and is left entirely
  (`_setOrderBys`). `OVER (ORDER BY …)` and `WITHIN GROUP (ORDER BY …)` are ordinary column positions.
- **Some column references cannot take a prefix.** The datepart of `DATEADD(Day, …)` parses as a column reference — a
  table with a `Day` column would get `DATEADD(o.Day, …)`. `CONTAINSTABLE`/`FREETEXTTABLE`/semantic table functions take
  bare column names, and `CONTAINS`/`FREETEXT` predicates are skipped too, to be safe.
- **Only SELECT query specifications are touched.** UPDATE/DELETE/MERGE/INSERT targets and their own FROM clauses are
  outside any `QuerySpecification`, so nothing there is aliased or qualified (aliasing an UPDATE target changes the
  statement's shape to `UPDATE p … FROM Person p`). Subqueries inside those statements are handled like any other query.
  The INSERT column list is likewise never prefixed.
- **Where the alias goes is per-construct:** after the name and before `TABLESAMPLE` / `WITH (hints)`, but *after*
  `FOR SYSTEM_TIME …`, which is what the grammar requires. Table variables are aliased too, since `@tv.Col` does not
  parse. TVFs without an alias get one after the closing parenthesis.
- **New aliases come from `JoinClauseBuilder.MakeAlias`**, the one IntelliSense uses, and avoid every table name, alias
  and CTE name in the statement and in the query tree (`NameCollector`). Separate statements start again, so each
  `SELECT … FROM Person` gets `p` rather than `p`, `p2`, `p3` down the script.
- **A qualifier that names a table by its own name** (`Person.AddressId`, `dbo.Person.AddressId`, `Person.*`) is
  rewritten to the new alias — once a table has an alias its name no longer resolves, so leaving them would break the
  query.
- **The command refuses to run on a cache that has not loaded** and starts the load instead: running anyway would alias
  every table and leave every column bare, which reads as the feature not working. Another database referenced in the
  query starts its own load and its scope is left alone this time. Linked server tables are treated as unknown.
- **Columns and table names are matched case-insensitively**, as the rest of the cache's lookups are. Only a
  case-sensitive catalog collation could tell `City` from `city`, and there the prefix still lands on the table that
  has the column — only which spelling the user typed is not checked.

## Tab after `*` (issue #4)

`StarExpandCommandFilter` catches Tab straight after a SELECT-list `*` or `alias.*` and runs
`ColumnQualifier.ExpandStar`: the star becomes the column list, each column prefixed with its table's alias, and a
table it covers that has no alias gets one. It is the same walker in a narrower mode, so every rule above holds — the
edits are spliced at token offsets and the result re-parsed. Setting: `TabExpandsSelectStar` (on by default).

- **Only the tables the star covers are aliased, and bare columns elsewhere are left as written.** A user pressing Tab
  asked for one star, not for Qualify Columns over the statement. Qualifiers that name an aliased table by its own name
  (`Person.AddressId`) are still rewritten, or the statement stops resolving. Aliasing is decided in `BuildScope`
  after the FROM is collected (`ScopeTable.AliasAfter`), because which tables a star covers is only known then.
- **Any unknown source the star covers refuses the whole expansion** (uncached table, OPENJSON, a derived table with
  `*` or with an unnamed column). Leaving one table's columns out would be a shorter select list that still runs.
  `OutputColumns` now returns null for an unnamed column rather than dropping it, for that reason.
- **Columns come out in declared order** — `ColumnSet.Ordered`, fed from `CachedColumn.Ordinal` — which is what
  SQL Server returns for `*`. Every column is prefixed, even for one table, as the issue asked.
- **The gate is cheap and the Tab is otherwise passed on.** Nothing happens unless the character before the caret is
  `*`, `SqlContextAnalyzer` reads it as a SELECT-list star, and no completion list or snippet session is open (both own
  Tab). Past the gate the Tab is swallowed even when expansion fails, with the reason on the status bar: a tab
  character typed after the `*` would stop the next Tab from finding it.
- **The GO batch is parsed first, then the statement alone** (`GetBatchSpan` / `GetStatementSpan`) — a script being
  written rarely parses as a whole. All edits go in one `ITextEdit`, so one undo.
- **Layout follows the formatter options**: `SameLine` puts the list on one line; any stacked layout puts one column per
  line, lined up under the first (tabs in front of the `*` kept), with the formatter's comma position.
- The Ctrl+Space item for `*` (`BuildStarExpansionCompletion`) is older and separate: it does not alias.
- `StarExpansionTests` pins all of this, and checks the edits the editor applies give the same text as `Sql`.

## Shift+Tab after `*`: the column picker (issue #24, step 1)

Shift+Tab where Tab would expand opens `ColumnPickerWindow`, and only the columns ticked there replace the star.
Setting: `ShiftTabPicksStarColumns` (on by default); `ColumnPickerTableOrder` is the picker's own "Table order" box,
saved when it changes.

- **It is Tab's expansion with a chooser, not a second implementation.** `ExpandStar(…, choose)` hands the callback
  every column the star covers (`StarColumn`: table, alias, column, inserted text, FROM position) and inserts what
  comes back, so aliasing, bracketing, qualifier rewrites, layout and the re-parse are the same code. The callback
  runs inside the walk, after `BuildScope` has fixed the new aliases — which is why the picker can show `p` before
  `p` exists in the text. **Every table the star covers is still aliased even if none of its columns is picked**:
  harmless, and keeping it means the walker does not need to know the choice before it decides aliases.
- **Only columns that were offered are inserted** (reference equality, duplicates dropped). Null or empty back is
  `Cancelled`: nothing changes and the status bar stays quiet — Esc is not an error.
- **The picker is never opened for a star that cannot be expanded.** An unknown source fails before the callback, so
  the user is not asked to choose from a list that would then be refused. The batch-then-statement loop stops at the
  first region that parses, and the walker reaches the callback at most once there, so the picker shows at most once.
- **Shift+Tab is BACKTAB in the same `StarExpandCommandFilter`**, behind the same gate (the character before the caret
  is a SELECT-list `*`, no completion list or snippet open). Anywhere else Shift+Tab is passed on and unindents as
  usual. No VSCT command and no chord, so nothing to clash with.
- **Order is tick order by default** — what the issue asked for. `ColumnPickerModel` renumbers ticks 1..n on every
  change, so the badge on each row is its place in the insert; unticking and re-ticking moves a column to the end.
  Select All ticks the shown rows top to bottom, after whatever was already ticked. **Enter with nothing ticked takes
  the highlighted row**, as a completion list would.
- **The filter only hides rows; ticks on hidden rows stay**, and None unticks only what is shown. `alias.text`
  narrows to one table, since a join's tables often share a column name.
- **The keyboard stays in the filter box**: Up/Down/PageUp/PageDown move, Space ticks, Ctrl+A / Ctrl+D tick and
  untick what is shown. The checkboxes and buttons are not focusable, or a click would take the keyboard away from
  the box. So Space cannot be typed into the filter — a column name is matched by any part of it, so that costs little.
- **It is placed under the caret line on the caret's monitor** (`Screen.FromPoint`, not `SystemParameters.WorkArea`,
  which is the primary monitor only), and flipped above the line once rendered if it would run off the bottom.
- `ColumnPickerModel` is free of WPF and linked into the tests (`ColumnPickerModelTests`); the chooser path of
  `ExpandStar` is in `StarExpansionTests` (`Picker_…`).
- **Not done yet:** data types beside each column, and a menu entry. **Not yet watched in a running SSMS**: the
  placement under the caret at non-100% DPI, and that the editor's own BACKTAB handling never sees the key first.

## Shift+Tab in a column list (issue #24, step 2)

The same picker after the `(` or a comma of an INSERT column list, and after the `BY` or a comma of GROUP BY,
ORDER BY and PARTITION BY (and inside `ROLLUP(` / `CUBE(`). Same setting; Tab is untouched in those places.

- **`ColumnListSlot` decides from ScriptDom's tokens, not a parse.** A list part-way through being written never
  parses, and the tokens already know strings, comments and brackets. It walks back from the caret at paren depth 0
  to the `BY` (preceded by GROUP, ORDER or the word PARTITION) or to the list's own `(` (preceded by a name and then
  INTO/INSERT, or ROLLUP/CUBE), and gives up at any clause word (`ClauseWords`; END is left out, since CASE … END is
  an ordinary GROUP BY item). **Declining is the safe direction**: outside a list the key goes on to the editor.
- **Shift+Tab with only indentation in front of the caret is always passed on** — that is unindent, whatever the line
  belongs to. So is a caret inside a string or comment, or glued to the start of the next word.
- **GROUP BY / ORDER BY / PARTITION BY parse with a stand-in column at the caret** (`ColumnQualifier.Placeholder`),
  and the stand-in is what the walker expands, covering every table of its query as a bare `*` would. So aliasing,
  bracketing, qualifier rewrites, layout and the re-parse are all Tab's. The stand-in's offsets are mapped back to
  the text without it; an edit overlapping it refuses the whole thing. `GROUP BY|` gets a leading space, or the
  stand-in would run into BY and tokenise as one word.
- **A UNION's ORDER BY is refused**: it names the union's output columns, not any branch's tables (the same reason
  Qualify Columns leaves it alone). The finder tracks set ORDER BYs to tell.
- **Columns already in the list are not offered.** A qualified one must name the table; a bare one counts only when
  exactly one table of the query has that column — a bare name two tables share is ambiguous, and offering both is
  the harmless direction. Everything already listed is a refusal with a reason, not an empty picker.
- **An INSERT list is a single insertion with no parse**: the target's columns, bare (never prefixed — the INSERT
  column list cannot take one), minus those already named on either side of the caret and those an INSERT cannot set
  (`UpdateTemplateBuilder.IsSettable`: identity, computed, rowversion — each fails the whole statement). Identity is
  left out even though `SET IDENTITY_INSERT` would allow it; that is the rare case and the INSERT template agrees.
  `ColumnLookupContext.Columns` gives the flags `Lookup` drops.
- `ColumnListPickTests` pins the slots (both directions, including the places that must stay unindent) and the
  outputs, re-parsing each and checking the edits against `Sql`.
