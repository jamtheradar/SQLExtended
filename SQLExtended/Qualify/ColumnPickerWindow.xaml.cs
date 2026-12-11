using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace SQLExtended.Qualify;

/// <summary>
/// The column picker (GitHub issue #24): the columns a SELECT-list <c>*</c> covers, grouped by table, each with a
/// checkbox, and a box that filters them. Opened by Shift+Tab after the star; Enter puts the ticked columns in its place.
///
/// <para>A transient modal popup at the caret, like <see cref="ResultsGrid.Columns.GoToColumnWindow"/> and for the same
/// reason: shown modelessly from a command filter it is never activated, and every key would go to the query window.
/// The keyboard stays in the filter box throughout — Up/Down move the highlight, Space ticks the highlighted row — so
/// choosing never needs a Tab into the list. The checkboxes are not focusable for that reason; a click still ticks.</para>
///
/// <para>The SSMS completion list cannot draw checkboxes, which is why this is a window and not part of that list.</para>
/// </summary>
public partial class ColumnPickerWindow : Window
{
    private readonly ColumnPickerModel _model;
    private readonly ListCollectionView _view;
    private HashSet<ColumnPickerItem> _visible;
    private bool _closing;

    internal ColumnPickerWindow(IReadOnlyList<StarColumn> columns, bool tableOrder)
    {
        InitializeComponent();
        _model = new ColumnPickerModel(columns);
        _visible = new HashSet<ColumnPickerItem>(_model.Items);
        foreach (var item in _model.Items)
            item.PropertyChanged += (s, e) => { if (e.PropertyName == nameof(ColumnPickerItem.IsChecked)) UpdateStatus(); };

        _view = new ListCollectionView((IList)_model.Items);
        _view.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ColumnPickerItem.Group)));
        _view.Filter = o => _visible.Contains((ColumnPickerItem)o);
        ColumnList.ItemsSource = _view;

        TableOrderCheck.IsChecked = tableOrder;
        SelectFirst();
        UpdateStatus();
        Loaded += (s, e) => { Activate(); QueryBox.Focus(); Keyboard.Focus(QueryBox); };
    }

    /// <summary>The columns to insert, in order, once the dialog has returned true.</summary>
    internal IReadOnlyList<StarColumn> Selected { get; private set; }

    /// <summary>Whether "Table order" was ticked when the picker closed — the caller saves it for next time.</summary>
    internal bool TableOrder => TableOrderCheck.IsChecked == true;

    /// <summary>Owned by the SSMS main window, as the extension's other dialogs are: an unowned window can open behind the
    /// shell, and this one closes on deactivation, so it would close before it was seen.</summary>
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        try
        {
            if (!ThreadHelper.CheckAccess()) return;
            if (Package.GetGlobalService(typeof(SVsUIShell)) is not IVsUIShell shell) return;
            if (shell.GetDialogOwnerHwnd(out IntPtr ownerHwnd) != 0 || ownerHwnd == IntPtr.Zero) return;

            new WindowInteropHelper(this).Owner = ownerHwnd;
        }
        catch { /* an unowned window is still usable */ }
    }

    private ColumnPickerItem Highlighted => ColumnList.SelectedItem as ColumnPickerItem;

    private void QueryBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _visible = new HashSet<ColumnPickerItem>(_model.Filter(QueryBox.Text));
        _view.Refresh();
        SelectFirst();
        UpdateStatus();
    }

    private void SelectFirst()
    {
        if (_view.IsEmpty)
            return;
        _view.MoveCurrentToFirst();
        ColumnList.SelectedItem = _view.CurrentItem;
        ColumnList.ScrollIntoView(_view.CurrentItem);
    }

    private void UpdateStatus()
    {
        int total = _model.Items.Count, shown = _model.Visible.Count, ticked = _model.CheckedCount;
        string columns = shown == total ? $"{total:N0} column{(total == 1 ? "" : "s")}" : shown == 0 ? "No column matches" : $"{shown:N0} of {total:N0} columns";
        StatusText.Text = ticked == 0 ? columns : $"{columns} · {ticked:N0} ticked";
    }

    // Shared by the box and the list (reached only if the list was clicked into); the keys mean the same in both.
    private void QueryBox_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        switch (e.Key)
        {
            case Key.Down: Move(1); break;
            case Key.Up: Move(-1); break;
            case Key.PageDown: Move(10); break;
            case Key.PageUp: Move(-10); break;
            case Key.Space when Highlighted != null: Highlighted.IsChecked = !Highlighted.IsChecked; break;
            case Key.A when ctrl: _model.SelectAllVisible(); break;
            case Key.D when ctrl: _model.DeselectAllVisible(); break;
            case Key.Enter: Commit(); break;
            case Key.Escape: CloseOnce(); break;
            default: return;
        }
        e.Handled = true;
    }

    private void ColumnList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // A double-click on the checkbox itself has already ticked and unticked it; on the row it means "this one, now".
        if (e.OriginalSource is DependencyObject d && FindParent<CheckBox>(d) != null)
            return;
        if (Highlighted != null && _model.CheckedCount == 0)
            Commit();
        else if (Highlighted != null)
            Highlighted.IsChecked = !Highlighted.IsChecked;
    }

    private static T FindParent<T>(DependencyObject d) where T : DependencyObject
    {
        for (; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is T found)
                return found;
        return null;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) { _model.SelectAllVisible(); QueryBox.Focus(); }

    private void DeselectAll_Click(object sender, RoutedEventArgs e) { _model.DeselectAllVisible(); QueryBox.Focus(); }

    private void TableOrderCheck_Changed(object sender, RoutedEventArgs e) => QueryBox?.Focus();

    private void Move(int delta)
    {
        var shown = _view.Cast<ColumnPickerItem>().ToList();
        if (shown.Count == 0)
            return;
        int index = Math.Max(0, Math.Min(shown.Count - 1, shown.IndexOf(Highlighted) + delta));
        ColumnList.SelectedItem = shown[index];
        ColumnList.ScrollIntoView(shown[index]);
    }

    private void Commit()
    {
        if (_closing)
            return;
        var result = _model.Result(TableOrder, Highlighted);
        if (result.Count == 0)
            return;
        Selected = result;
        _closing = true;
        DialogResult = true;   // closes the dialog
    }

    private void Window_Deactivated(object sender, EventArgs e) => CloseOnce();

    // Closing raises Deactivated, which would close again a window that is already closing.
    private void CloseOnce()
    {
        if (_closing)
            return;
        _closing = true;
        Close();
    }
}
