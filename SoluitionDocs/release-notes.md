DataByte for SSMS 2026.12.11.1420

New
- Column picker. Shift+Tab straight after a * in a SELECT list opens a list of the columns it covers, grouped by table, with a checkbox on each and a filter box. Enter puts just the ticked columns in place of the *, each prefixed with its table's alias, in the order you ticked them (or the tables' own order). Shift+Tab also opens it after GROUP BY, ORDER BY or PARTITION BY (the query's columns) and in an INSERT column list (the table's own columns, without a prefix). Plain Tab still expands every column. (#24)
- Execute Current Statement: Shift+F5 runs the statement the cursor is in, without selecting it first. With a selection, it runs the selection. If the cursor is between statements, or its batch doesn't parse, nothing runs and the status bar says why. (#20)
- Schema export: each object's file now holds everything about it, including its permissions, and modules are scripted as CREATE OR ALTER. Users, roles and assemblies are exported with their memberships. Those three are options under Settings > Schema Cache, all on by default. The folders follow the layout proposed on #21 (Types\User-defined Data Types, Security\Users, Roles and Schemas). (#21)
- Schema export: an MSSQLDump folder layout (Settings > Schema Cache > Folder layout), so an export can be folder-compared file for file with an MSSQLDump run of the same database. (#21)
- Chinese (Simplified): when SSMS runs in Simplified Chinese, the History window and the SQLExtended menu are shown in Chinese. More windows will follow. Contributed by Faywool. (#18)
- Environment Tabs: the rules dialog picks a colour from a dropdown of swatches, in place of the button that stepped through them. (#22)

Fixed
- Microsoft Entra MFA: Schema Cache, ScriptCast, SQL Search, Schema Validation and the dashboards opened from Object Explorer failed to sign in to a server connected with Entra MFA ("Cannot find an authentication provider"). They now use SSMS's own sign-in. (#10)
- Environment Tabs: opening another query tab on the same server could change the colour of the tabs already open. Each tab now keeps its colour. (#22)
