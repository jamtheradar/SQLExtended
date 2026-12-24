using Microsoft.VisualStudio;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Language.Intellisense.AsyncCompletion;
using Microsoft.VisualStudio.OLE.Interop;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.TextManager.Interop;
using Microsoft.VisualStudio.Utilities;
using SQLExtended.Cache.Models;
using SQLExtended.Formatting;
using SQLExtended.IntelliSense;
using SQLExtended.Settings;
using SQLExtended.Snippets;
using System;
using System.Collections.Generic;
using System.Linq;
using System.ComponentModel.Composition;
using System.Windows;
using System.Windows.Media;

namespace SQLExtended.Qualify;

[Export(typeof(IVsTextViewCreationListener))]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
[Name("SQLExtended Star Expand Command Filter")]
internal sealed class StarExpandCommandFilterProvider : IVsTextViewCreationListener
{
    [Import]
    internal IVsEditorAdaptersFactoryService AdapterFactory { get; set; }

    [Import]
    internal IAsyncCompletionBroker CompletionBroker { get; set; }

    public void VsTextViewCreated(IVsTextView textViewAdapter)
    {
        var wpfView = AdapterFactory?.GetWpfTextView(textViewAdapter);
        if (wpfView == null)
            return;

        wpfView.Properties.GetOrCreateSingletonProperty(() => new StarExpandCommandFilter(textViewAdapter, wpfView, CompletionBroker));
    }
}

/// <summary>
/// Tab straight after a SELECT-list <c>*</c> or <c>alias.*</c> expands it to the column list, each column prefixed with its
/// table's alias (GitHub issue #4) — <see cref="ColumnQualifier.ExpandStar"/> does the work, under one undo step.
/// Shift+Tab in the same place opens <see cref="ColumnPickerWindow"/> first and expands only the columns ticked there
/// (issue #24).
///
/// <para>Tab is passed on untouched unless the character before the caret is a <c>*</c> the context analyzer reads as a
/// SELECT-list star, with no completion list or snippet open. Past that gate the Tab is always swallowed, expanded or not:
/// a tab character typed after the <c>*</c> would stop the next Tab from finding it, and the status bar says why.</para>
/// </summary>
internal sealed class StarExpandCommandFilter : IOleCommandTarget
{
    private const string Title = "Expand *";
    private const string PickTitle = "Pick columns";

    private readonly IWpfTextView _textView;
    private readonly IAsyncCompletionBroker _broker;
    private readonly IOleCommandTarget _next;

    public StarExpandCommandFilter(IVsTextView textViewAdapter, IWpfTextView textView, IAsyncCompletionBroker broker)
    {
        _textView = textView;
        _broker = broker;

        ThreadHelper.ThrowIfNotOnUIThread();
        textViewAdapter.AddCommandFilter(this, out _next);
    }

    public int QueryStatus(ref Guid pguidCmdGroup, uint cCmds, OLECMD[] prgCmds, IntPtr pCmdText)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        return _next?.QueryStatus(ref pguidCmdGroup, cCmds, prgCmds, pCmdText) ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
    }

    public int Exec(ref Guid pguidCmdGroup, uint nCmdID, uint nCmdexecopt, IntPtr pvaIn, IntPtr pvaOut)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        if (pguidCmdGroup == VSConstants.VSStd2K && (VSConstants.VSStd2KCmdID)nCmdID is VSConstants.VSStd2KCmdID.TAB or VSConstants.VSStd2KCmdID.BACKTAB)
        {
            bool pick = (VSConstants.VSStd2KCmdID)nCmdID == VSConstants.VSStd2KCmdID.BACKTAB;
            try
            {
                if (HandleTab(pick))
                    return VSConstants.S_OK;
            }
            catch (Exception ex)
            {
                // Expanding must never cost the user the keystroke - fall through to an ordinary Tab.
                Diagnostics.SQLExtendedLog.Error("StarExpand", pick ? "Shift+Tab after * failed" : "Tab after * failed", ex);
            }
        }

        return _next?.Exec(ref pguidCmdGroup, nCmdID, nCmdexecopt, pvaIn, pvaOut) ?? (int)Constants.OLECMDERR_E_NOTSUPPORTED;
    }

    /// <param name="pick">Shift+Tab: ask which columns in the picker, rather than taking them all.</param>
    private bool HandleTab(bool pick)
    {
        var settings = SQLExtendedSettings.Current;
        if (!(pick ? settings.ShiftTabPicksStarColumns : settings.TabExpandsSelectStar) || !_textView.Selection.IsEmpty || _textView.Caret.InVirtualSpace)
            return false;

        // An open list owns Tab (it commits the selected item), and so does a snippet moving between its fields.
        if (_broker?.IsCompletionActive(_textView) == true)
            return false;
        if (_textView.Properties.TryGetProperty(typeof(SnippetSession), out SnippetSession snippet) && snippet?.IsActive == true)
            return false;

        var snapshot = _textView.TextBuffer.CurrentSnapshot;
        int caret = _textView.Caret.Position.BufferPosition.Position;
        if (caret == 0)
            return false;

        string text = null;
        int starLength = 0;
        if (snapshot[caret - 1] == '*')
        {
            text = snapshot.GetText();
            var analysis = SqlContextAnalyzer.Analyze(text, caret);
            if (analysis.Type == SqlContextAnalyzer.CompletionType.StarExpansion)
                starLength = analysis.StarReplaceLength;
        }

        // Not after a *: Shift+Tab may still be in a column list (issue #24, step 2). Tab is not — after GROUP BY it is
        // an ordinary Tab.
        ColumnListSlot slot = null;
        if (starLength == 0)
        {
            if (!pick)
                return false;

            // With only indentation in front of it, Shift+Tab is the editor's unindent, whatever the line is part of.
            var line = snapshot.GetLineFromPosition(caret);
            if (string.IsNullOrWhiteSpace(snapshot.GetText(line.Start, caret - line.Start)))
                return false;

            text ??= snapshot.GetText();
            var (batchStart, batchLength) = SqlContextAnalyzer.GetBatchSpan(text, caret);
            slot = ColumnListSlot.Find(text.Substring(batchStart, batchLength), caret - batchStart);
            if (slot == null)
                return false;
        }

        string title = pick ? PickTitle : Title;
        var context = ColumnLookupContext.TryCreate(out string notReady);
        if (context == null)
        {
            QualifyColumnsCommand.SetStatusBarText($"{title}: {notReady}");
            return true;
        }

        // Asked at most once: the walker reaches the chooser only once a region has parsed and the star's columns are all
        // known, and the loop below stops at the first region that parses.
        ColumnPickerWindow picker = null;
        Func<IReadOnlyList<StarColumn>, IReadOnlyList<StarColumn>> choose = null;
        if (pick)
        {
            choose = columns =>
            {
                picker = new ColumnPickerWindow(columns, settings.ColumnPickerTableOrder);
                PlaceAtCaret(picker, caret);
                return picker.ShowDialog() == true ? picker.Selected : null;
            };
        }

        var layout = Layout(snapshot, caret - starLength);
        // "GROUP BY|" gets a space in front of the list, so the lines under it line up one further along.
        if (slot != null && IsWordChar(snapshot[caret - 1]))
            layout.Indent += " ";
        var localTables = LocalTableScanner.Scan(text);

        StarExpansionResult result = null;
        int regionStart = 0;
        if (slot?.Kind == ColumnListKind.InsertColumns)
        {
            result = PickInsertColumns(slot, context.Columns(slot.Target, localTables), caret, layout, choose);
        }
        else
        {
            // The batch first, so a table aliased by name elsewhere in it is followed; the statement alone when the batch
            // does not parse, which is the usual state of a script part-way through being written.
            foreach (var (start, length) in new[] { SqlContextAnalyzer.GetBatchSpan(text, caret), SqlContextAnalyzer.GetStatementSpan(text, caret) })
            {
                regionStart = start;
                string region = text.Substring(start, length);
                Func<QualifierTableName, IReadOnlyCollection<string>> lookup = t => context.Lookup(t, localTables);
                result = slot == null
                    ? ColumnQualifier.ExpandStar(region, caret - start, lookup, layout, choose)
                    : ColumnQualifier.PickIntoList(region, caret - start, lookup, layout, choose);
                if (!result.DidNotParse)
                    break;
            }
        }

        if (picker != null && picker.TableOrder != settings.ColumnPickerTableOrder)
            RememberTableOrder(picker.TableOrder);

        if (result.Cancelled)
            return true;
        if (!result.Success)
        {
            QualifyColumnsCommand.SetStatusBarText($"{title}: {result.ErrorMessage}.");
            return true;
        }

        // The picker was modal; nothing could have typed into the buffer meanwhile, but say so if something did rather
        // than splice offsets into a different text.
        if (_textView.TextBuffer.CurrentSnapshot != snapshot)
        {
            QualifyColumnsCommand.SetStatusBarText($"{title}: the query changed while the picker was open, so nothing was inserted.");
            return true;
        }

        using (var edit = _textView.TextBuffer.CreateEdit())
        {
            foreach (var (start, length, replacement) in result.Edits)
                edit.Replace(regionStart + start, length, replacement);
            snapshot = edit.Apply();
        }
        _textView.Caret.MoveTo(new SnapshotPoint(snapshot, regionStart + result.ExpansionEnd));

        string aliased = result.TablesAliased == 0 ? "" : result.TablesAliased == 1 ? ", aliased 1 table" : $", aliased {result.TablesAliased} tables";
        string count = result.ColumnsExpanded == 1 ? "1 column" : $"{result.ColumnsExpanded} columns";
        QualifyColumnsCommand.SetStatusBarText($"{title}: {count}{aliased}.");
        return true;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c is '_' or ']';

    /// <summary>
    /// An INSERT column list: the target's own columns, bare, minus the ones it already names and the ones an INSERT
    /// cannot set — identity, computed and rowversion, each of which fails the whole statement. Nothing else in the
    /// statement changes, so this is a single insertion at the caret and needs no parse.
    /// </summary>
    private static StarExpansionResult PickInsertColumns(ColumnListSlot slot, IReadOnlyList<CachedColumn> columns, int caret, StarListLayout layout,
        Func<IReadOnlyList<StarColumn>, IReadOnlyList<StarColumn>> choose)
    {
        if (columns == null)
            return new StarExpansionResult { ErrorMessage = $"the columns of {slot.Target} are not known" };

        var listed = new HashSet<string>(slot.Listed, StringComparer.OrdinalIgnoreCase);
        string table = slot.Target.ToString();
        var offered = columns.Where(c => UpdateTemplateBuilder.IsSettable(c) && !listed.Contains(c.ColumnName))
            .Select(c => new StarColumn(table, null, c.ColumnName, SqlIdentifierQuoting.QuoteIfNeeded(c.ColumnName), 0)).ToList();
        if (offered.Count == 0)
            return new StarExpansionResult { ErrorMessage = $"every column of {slot.Target} that an INSERT can set is already in the list" };

        var allowed = new HashSet<StarColumn>(offered);
        var chosen = choose(offered)?.Where(allowed.Contains).Distinct().ToList();
        if (chosen == null || chosen.Count == 0)
            return new StarExpansionResult { Cancelled = true, ErrorMessage = "no columns were picked" };

        string inserted = layout.Join(chosen.Select(c => c.Text).ToList());
        return new StarExpansionResult
        {
            Success = true,
            Edits = new[] { (caret, 0, inserted) },
            ExpansionEnd = caret + inserted.Length,
            ColumnsExpanded = chosen.Count
        };
    }

    private static void RememberTableOrder(bool tableOrder)
    {
        try
        {
            var saved = SQLExtendedSettings.Load();
            saved.ColumnPickerTableOrder = tableOrder;
            saved.Save();
        }
        catch (Exception ex)
        {
            Diagnostics.SQLExtendedLog.Warning("StarExpand", "Could not save the column picker's order", ex);
        }
    }

    /// <summary>
    /// Just below the caret's line, left edge at the <c>*</c>, the way a completion list sits; pulled back on screen when it
    /// would run off the bottom or right. The view reports its own coordinates, PointToScreen gives device pixels, and
    /// the window wants device-independent ones, so the view's DPI converts between them.
    /// </summary>
    private void PlaceAtCaret(Window window, int caret)
    {
        try
        {
            var view = _textView;
            var line = view.TextViewLines?.GetTextViewLineContainingBufferPosition(new SnapshotPoint(view.TextSnapshot, caret));
            if (line != null && view.VisualElement.IsVisible)
            {
                var bounds = line.GetCharacterBounds(new SnapshotPoint(view.TextSnapshot, Math.Max(0, caret - 1)));
                var device = view.VisualElement.PointToScreen(new Point(bounds.Left - view.ViewportLeft, line.Bottom - view.ViewportTop));
                var fromDevice = PresentationSource.FromVisual(view.VisualElement)?.CompositionTarget?.TransformFromDevice ?? Matrix.Identity;
                var at = fromDevice.Transform(device);

                // The work area of the monitor the caret is on, not the primary one, or SSMS on a second screen would get
                // its picker pulled across to the first.
                var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)device.X, (int)device.Y)).WorkingArea;
                var area = new Rect(fromDevice.Transform(new Point(screen.Left, screen.Top)), fromDevice.Transform(new Point(screen.Right, screen.Bottom)));
                window.Left = Math.Max(area.Left, Math.Min(at.X, area.Right - window.Width));
                window.Top = at.Y + 2;
                // SizeToContent fixes the height only once shown, so the bottom edge is checked then.
                window.ContentRendered += (s, e) =>
                {
                    if (window.Top + window.ActualHeight > area.Bottom)
                        window.Top = Math.Max(area.Top, at.Y - line.Height - window.ActualHeight - 2);
                };
                return;
            }
        }
        catch (Exception ex)
        {
            Diagnostics.SQLExtendedLog.Warning("StarExpand", "Could not place the column picker at the caret", ex);
        }

        window.WindowStartupLocation = WindowStartupLocation.CenterScreen;
    }

    /// <summary>The formatter's own choices: one line, or one column per line lined up under the first, with its commas.</summary>
    private static StarListLayout Layout(ITextSnapshot snapshot, int starStart)
    {
        FormatterOptions options;
        try { options = FormatterOptions.Load(); }
        catch { options = new FormatterOptions(); }

        var line = snapshot.GetLineFromPosition(starStart);
        string newLine = line.GetLineBreakText();
        if (string.IsNullOrEmpty(newLine))
            newLine = snapshot.LineCount > 1 ? snapshot.GetLineFromLineNumber(0).GetLineBreakText() : Environment.NewLine;

        return new StarListLayout
        {
            Stacked = options.SelectColumnLayout != SelectColumnLayoutOption.SameLine,
            LeadingCommas = options.CommaPosition == CommaPositionOption.LeadingComma,
            LeadingCommaKeepIndent = options.LeadingCommaKeepIndent,
            Indent = StarListLayout.IndentFor(snapshot.GetText(line.Start, starStart - line.Start)),
            NewLine = newLine
        };
    }
}
