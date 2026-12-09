using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.ComponentModel.Design;
using Task = System.Threading.Tasks.Task;

namespace SQLExtended.Execution;

/// <summary>
/// Execute Current Statement (Shift+F5; issue #20): selects the statement the caret is in and runs SSMS's own
/// <c>Query.Execute</c> on it. <see cref="CurrentStatementFinder"/> decides the span.
///
/// <para>Running through <c>Query.Execute</c> rather than a connection of our own is the point: results, messages,
/// the window's connection and the "UPDATE/DELETE without WHERE" check (<c>Safety/UnsafeDmlGuard</c>, which hooks that
/// command and reads the selection) all behave exactly as for F5 on a selection. The statement stays selected
/// afterwards, so it is plain what ran.</para>
///
/// <para>With a selection already made it runs the selection unchanged, as F5 would, so pressing it twice in a row
/// does not select something else the second time.</para>
/// </summary>
internal sealed class ExecuteCurrentStatementCommand
{
    public const int ExecuteCurrentStatementCommandId = 0x0280;

    private const string Title = "Execute Current Statement";

    private readonly AsyncPackage _package;

    private ExecuteCurrentStatementCommand(AsyncPackage package, OleMenuCommandService commandService)
    {
        _package = package;
        commandService.AddCommand(new MenuCommand(Execute, new CommandID(FormatCommand.CommandSet, ExecuteCurrentStatementCommandId)));
    }

    public static async Task InitializeAsync(AsyncPackage package)
    {
        await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
        if (await package.GetServiceAsync(typeof(IMenuCommandService)) is OleMenuCommandService commandService)
            _ = new ExecuteCurrentStatementCommand(package, commandService);
    }

    private void Execute(object sender, EventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        try
        {
            var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
            if (dte?.ActiveDocument?.Object("TextDocument") is not TextDocument textDocument)
            {
                FormatSelectionCommand.SetStatusBarText($"{Title}: no active query window.");
                return;
            }

            var selection = textDocument.Selection;
            if (selection.IsEmpty)
            {
                string text = textDocument.StartPoint.CreateEditPoint().GetText(textDocument.EndPoint);
                var lineStarts = FormatSelectionCommand.LineStarts(text);
                int caret = FormatSelectionCommand.ToOffset(lineStarts, text, selection.ActivePoint.Line, selection.ActivePoint.LineCharOffset);

                var result = CurrentStatementFinder.Find(text, caret);
                if (!result.Success)
                {
                    FormatSelectionCommand.SetStatusBarText($"{Title}: {result.ErrorMessage}");
                    return;
                }

                var (startLine, startCol) = FormatSelectionCommand.ToLineCol(lineStarts, result.Start);
                var (endLine, endCol) = FormatSelectionCommand.ToLineCol(lineStarts, result.End);
                selection.MoveToLineAndOffset(startLine, startCol);
                selection.MoveToLineAndOffset(endLine, endCol, true);
            }

            dte.ExecuteCommand("Query.Execute");
        }
        catch (Exception ex)
        {
            Diagnostics.SQLExtendedLog.Error("ExecuteCurrentStatement", $"{Title} failed", ex);
            VsShellUtilities.ShowMessageBox(_package, ex.Message, $"{Title} - Error", OLEMSGICON.OLEMSGICON_INFO, OLEMSGBUTTON.OLEMSGBUTTON_OK, OLEMSGDEFBUTTON.OLEMSGDEFBUTTON_FIRST);
        }
    }
}
