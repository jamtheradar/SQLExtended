DataByte for SSMS 2026.12.7.1106

New
- Results grid: Export to Excel, directly under SSMS's own Save Results As (right-click a grid, or the Query menu). It writes the selected cells, rows or columns (Ctrl+A for everything) to a new .xlsx with the column names as a bold, frozen header row and a filter on every column. Numbers and dates go in as numbers and dates, chosen by the SQL type rather than by how the text looks, so a varchar 007 stays 007. Contributed by mmiglioranza.
- ScriptCast: Connect All. When a Cast List names servers that aren't connected, Connect All opens the SSMS connect dialog for each one in turn, and the next opens once Object Explorer has the one you just connected. Stop connecting ends it at any point. Servers that aren't connected are still skipped when you cast.
- Status lines now stand out while work is running (a schema cache export, a ScriptCast run, schema validation, Schema Compare), and go back to normal when it finishes.

Fixed
- Results grid: after dragging a column header to a new position, a selection across several columns could read the wrong columns, miss some, or be ignored. The aggregates pane and Copy as IN Filter now use exactly the columns you selected. (#16)
- Replication monitor: publications that allow anonymous subscriptions or keep their snapshot ready showed two extra "virtual" subscriptions that never run, and they were counted in the totals. They are now hidden, as SQL Server's own Replication Monitor does.
