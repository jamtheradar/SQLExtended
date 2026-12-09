# Execute Current Statement

Shift+F5 (Redgate SQL Prompt's chord; issue #20) runs the statement the caret is in. `CurrentStatementFinder` picks the
span and `ExecuteCurrentStatementCommand` selects it and calls the shell's `Query.Execute`.

- **It runs through `Query.Execute`, never a connection of our own.** That keeps the window's connection, its results
  and messages, and the UPDATE/DELETE-without-WHERE guard (`Safety/`, which hooks that command and reads the
  selection) exactly as F5 on a selection. A new execution path would have to re-earn all three.
- **The top-level statement, not the deepest.** Inside an IF, WHILE, BEGIN...END or a procedure body, the whole
  statement runs. Format Selection goes deepest-first, and copying its choice here would lift a DELETE out of the IF
  that guarded it. A test pins this.
- **When in doubt, run nothing.** A caret on a blank or comment line between statements, or in a batch that does not
  parse, runs nothing and says why on the status bar. Only the caret's batch has to parse (batches are split on `GO`
  *tokens*, so a GO in a string or comment is not a break). Never fall back to a span guessed from line breaks: it can
  be half an UPDATE, without its WHERE.
- **A selection runs as it is**, so a second press does not pick a different span.
- **Open questions put to the reporter on #20** (the answers may change these): running the nearest statement above
  from a blank line, running only the inner statement of a block, and adding earlier `DECLARE`s automatically. Today:
  no, no, no.
