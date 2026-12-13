using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.Text.Editor;
using Microsoft.VisualStudio.Text.Operations;
using Microsoft.VisualStudio.Threading;
using Microsoft.VisualStudio.Utilities;
using SQLExtended.Diagnostics;
using SQLExtended.Settings;
using System;
using System.ComponentModel.Composition;
using System.Threading.Tasks;

namespace SQLExtended.Formatting.Editor;

/// <summary>MEF listener that attaches a <see cref="SemicolonFormatController"/> to every editable SQL view.</summary>
[Export(typeof(IWpfTextViewCreationListener))]
[Name("SQLExtended Semicolon Format Controller")]
[ContentType("SQL")]
[TextViewRole(PredefinedTextViewRoles.Editable)]
internal sealed class SemicolonFormatControllerProvider : IWpfTextViewCreationListener
{
    [Import]
    internal ITextBufferUndoManagerProvider UndoManagerProvider { get; set; }

    public void TextViewCreated(IWpfTextView textView) =>
        textView.Properties.GetOrCreateSingletonProperty(() => new SemicolonFormatController(textView, UndoManagerProvider));
}

/// <summary>
/// Format on semicolon (issue #27, <see cref="SQLExtendedSettings.FormatOnSemicolon"/>, off by default): typing a
/// <c>;</c> that ends a statement formats that statement. <see cref="SemicolonFormatter"/> decides what changes; this
/// class watches the typing and applies it.
///
/// <para><b>The edit happens after the keystroke, never inside the <c>Changed</c> handler</b> — the rule
/// <c>KeywordCaseController</c> learnt the hard way: a re-entrant edit, or one computed against <c>e.After</c> and
/// applied to a later snapshot, lands in the wrong place. The parse and format run on a background thread against the
/// snapshot the semicolon was typed into, and the result is applied on the UI thread only if the statement's text is
/// still exactly what was formatted. Anything typed inside it meanwhile means the result no longer applies.</para>
///
/// <para><b>It is its own undo step</b>, so Ctrl+Z takes back the formatting and leaves the semicolon and the text as
/// they were typed.</para>
/// </summary>
internal sealed class SemicolonFormatController
{
    private const string UndoName = "Format Statement (SQLExtended)";

    private readonly IWpfTextView _textView;
    private readonly ITextBuffer _buffer;
    private readonly ITextBufferUndoManagerProvider _undoManagerProvider;

    public SemicolonFormatController(IWpfTextView textView, ITextBufferUndoManagerProvider undoManagerProvider)
    {
        _textView = textView;
        _buffer = textView.TextBuffer;
        _undoManagerProvider = undoManagerProvider;
        _buffer.Changed += OnChanged;
        _textView.Closed += OnClosed;
    }

    private void OnClosed(object sender, EventArgs e)
    {
        _buffer.Changed -= OnChanged;
        _textView.Closed -= OnClosed;
    }

    private void OnChanged(object sender, TextContentChangedEventArgs e)
    {
        try
        {
            // Only a semicolon typed on its own: not a paste, an overtype, an undo or our own replace.
            if (e.Changes.Count != 1)
                return;
            var change = e.Changes[0];
            if (change.OldLength != 0 || change.NewText != ";")
                return;

            if (!SQLExtendedSettings.Current.FormatOnSemicolon)
                return;

            var options = FormatterOptions.Load();
            var snapshot = e.After;
            int semicolon = change.NewPosition;
            _ = ThreadHelper.JoinableTaskFactory.RunAsync(() => FormatAsync(snapshot, semicolon, options));
        }
        catch (Exception ex)
        {
            // Must never disrupt typing.
            SQLExtendedLog.Error("FormatOnSemicolon", "Could not start formatting the statement.", ex);
        }
    }

    private async Task FormatAsync(ITextSnapshot snapshot, int semicolon, FormatterOptions options)
    {
        try
        {
            await TaskScheduler.Default;
            var result = SemicolonFormatter.Format(snapshot.GetText(), semicolon, options);
            if (result == null)
                return;

            await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
            Apply(snapshot, result);
        }
        catch (Exception ex)
        {
            SQLExtendedLog.Error("FormatOnSemicolon", "Formatting the statement failed.", ex);
        }
    }

    private void Apply(ITextSnapshot formattedFrom, SelectionFormatResult result)
    {
        if (_textView.IsClosed)
            return;

        string original = formattedFrom.GetText(result.Start, result.End - result.Start);
        var current = _buffer.CurrentSnapshot;
        var span = formattedFrom.CreateTrackingSpan(result.Start, result.End - result.Start, SpanTrackingMode.EdgeExclusive).GetSpan(current);
        if (span.Length != original.Length || span.GetText() != original)
            return;

        // The caret is normally just past the semicolon, the end of the span. Keep it at the end of the new text.
        var caret = _textView.Caret.Position.BufferPosition;
        bool caretAtEnd = caret.Snapshot == current && caret.Position == span.End.Position;

        var history = _undoManagerProvider?.GetTextBufferUndoManager(_buffer)?.TextBufferUndoHistory;
        using (var transaction = history?.CreateTransaction(UndoName))
        {
            using (var edit = _buffer.CreateEdit())
            {
                edit.Replace(span, result.Replacement);
                edit.Apply();
            }
            transaction?.Complete();
        }

        if (caretAtEnd)
            _textView.Caret.MoveTo(new SnapshotPoint(_buffer.CurrentSnapshot, span.Start.Position + result.Replacement.Length));
    }
}
