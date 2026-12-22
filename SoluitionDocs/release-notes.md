DataByte for SSMS 2026.12.23.955

New
- Format on semicolon: typing ; at the end of a statement formats that statement with your active profile, and leaves the rest of the batch alone. Ctrl+Z undoes just the formatting. Off by default: turn it on under Settings > Formatter > While typing. (#27)

Changed
- Schema export: the MSSQLDump folder layout now matches MSSQLDump v2.0.3, including its separate files for keys, triggers, properties, security and full-text, and its role permissions. Expect a one-off set of differences against an export taken with the previous version. (#21)

Fixed
- Schema Compare: the server box in the database chooser was blank even though a server was selected. It now shows the server's name. (#32)
- Chinese (Simplified): two wording corrections, in the History window's time filter and the SQLExtended menu. Suggested by Faywool. (#18)
