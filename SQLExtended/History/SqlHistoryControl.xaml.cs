using EnvDTE;
using EnvDTE80;
using Microsoft.VisualStudio.Shell;
using SQLExtended.History.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using SQLExtended.Localization;

namespace SQLExtended.History;

public partial class SqlHistoryControl : UserControl
{
    private System.Windows.Threading.DispatcherTimer _debounceTimer;
    private List<HistoryItemViewModel> _items = new();

    public SqlHistoryControl()
    {
        InitializeComponent();
        InitializeSyntaxHighlighting();

        _debounceTimer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250)
        };
        _debounceTimer.Tick += (s, e) => { _debounceTimer.Stop(); ReloadResults(); };

        Loaded += (s, e) =>
        {
            SearchTextBox.Focus();
            ReloadResults();
        };

        HistoryService.Instance.SnapshotAdded += OnSnapshotAdded;
    }

    private void OnSnapshotAdded(object sender, HistorySnapshot e)
    {
        // Auto-refresh the list when new snapshots arrive.
        Dispatcher.BeginInvoke(new Action(ReloadResults));
    }

    private void InitializeSyntaxHighlighting()
    {
        // The embedded T-SQL definition, recoloured for a light theme and re-applied on a switch.
        Theme.TsqlHighlighting.Attach(PreviewEditor);
    }

    // --- Loading + filtering ---

    private void SearchTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        _debounceTimer.Stop();
        _debounceTimer.Start();
    }

    private void SearchTextBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            _debounceTimer.Stop();
            ReloadResults();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            SearchTextBox.Clear();
            ReloadResults();
            e.Handled = true;
        }
    }

    private void DateFilterCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        // Fires once during XAML parse (IsSelected="True" on a ComboBoxItem) before
        // other named controls exist. The Loaded handler will do the initial reload.
        if (!IsLoaded) return;
        ReloadResults();
    }

    private void Refresh_Click(object sender, RoutedEventArgs e) => ReloadResults();

    private void Clear_Click(object sender, RoutedEventArgs e)
    {
        SearchTextBox.Clear();
        ReloadResults();
        SearchTextBox.Focus();
    }

    private DateTime? GetDateFilterCutoff()
    {
        int idx = DateFilterCombo.SelectedIndex;
        return idx switch
        {
            0 => DateTime.UtcNow.Date,
            1 => DateTime.UtcNow.AddDays(-7),
            2 => DateTime.UtcNow.AddDays(-30),
            _ => (DateTime?)null
        };
    }

    private void ReloadResults()
    {
        try
        {
            string term = SearchTextBox.Text?.Trim();
            var since = GetDateFilterCutoff();
            var snaps = HistoryService.Instance.Query(term, since, 500);
            _items = snaps.Select(s => new HistoryItemViewModel(s)).ToList();
            ResultsList.ItemsSource = _items;
            CountText.Text = Loc.Instance.Format("History_Count", _items.Count);
            StatusText.Text = HistoryService.Instance.IsInitialized
                ? Loc.Instance.Format("History_StatusDatabase", HistoryService.Instance.DatabasePath)
                : Loc.Instance["History_Disabled"];
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_LoadError", ex.Message);
        }
    }

    private HistoryItemViewModel SelectedItem => ResultsList.SelectedItem as HistoryItemViewModel;

    private void ResultsList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var vm = SelectedItem;
        if (vm == null) { PreviewEditor.Text = ""; PreviewHeader.Text = Loc.Instance["History_SelectSnapshot"]; return; }

        try
        {
            var full = HistoryService.Instance.GetById(vm.Id);
            PreviewEditor.Text = full?.Text ?? "";
            PreviewHeader.Text = Loc.Instance.Format("History_PreviewHeader", vm.DocumentTitle, vm.FullTimeDisplay);
        }
        catch (Exception ex)
        {
            PreviewEditor.Text = Loc.Instance.Format("History_PreviewError", ex.Message);
        }
    }

    private void ResultsList_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        OpenInNewWindow_Click(sender, null);
    }

    // --- Actions ---

    private void OpenInNewWindow_Click(object sender, RoutedEventArgs e)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        var vm = SelectedItem;
        if (vm == null) return;

        try
        {
            var full = HistoryService.Instance.GetById(vm.Id);
            if (full == null) return;

            _ = ThreadHelper.JoinableTaskFactory.RunAsync(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                OpenTextInNewQueryWindow(full.Text);
            });
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_OpenError", ex.Message);
        }
    }

    private static void OpenTextInNewQueryWindow(string text)
    {
        ThreadHelper.ThrowIfNotOnUIThread();

        var dte = (DTE2)Package.GetGlobalService(typeof(DTE));
        if (dte == null) return;

        // Write the snapshot to a temp .sql file and open it — this makes SSMS treat it as a SQL
        // query window (with T-SQL syntax highlighting and execute support) instead of a plain text doc.
        string tempPath = null;
        try
        {
            var dir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "SQLExtended", "History");
            System.IO.Directory.CreateDirectory(dir);
            tempPath = System.IO.Path.Combine(dir, $"History_{DateTime.Now:yyyyMMdd_HHmmss_fff}.sql");
            System.IO.File.WriteAllText(tempPath, text ?? "", new System.Text.UTF8Encoding(false));

            dte.ItemOperations.OpenFile(tempPath, EnvDTE.Constants.vsViewKindTextView);
        }
        catch
        {
            try { System.Windows.Clipboard.SetText(text); } catch { }
        }
    }

    private void CopyText_Click(object sender, RoutedEventArgs e)
    {
        var vm = SelectedItem;
        if (vm == null) return;
        try
        {
            var full = HistoryService.Instance.GetById(vm.Id);
            if (full != null) System.Windows.Clipboard.SetText(full.Text ?? "");
            StatusText.Text = Loc.Instance["History_Copied"];
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_CopyError", ex.Message);
        }
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        var vm = SelectedItem;
        if (vm == null) return;
        try
        {
            HistoryService.Instance.DeleteById(vm.Id);
            ReloadResults();
        }
        catch (Exception ex)
        {
            StatusText.Text = Loc.Instance.Format("History_DeleteError", ex.Message);
        }
    }
}

/// <summary>Row VM for the history list. Holds enough to render without re-querying.</summary>
public sealed class HistoryItemViewModel
{
    public HistoryItemViewModel(HistorySnapshot snap)
    {
        Id = snap.Id;
        DocumentTitle = snap.DocumentTitle;
        var local = snap.CapturedAtUtc.ToLocalTime();
        TimeDisplay = local.ToString(IsToday(local) ? "HH:mm:ss" : "MMM d HH:mm");
        FullTimeDisplay = local.ToString("yyyy-MM-dd HH:mm:ss");
        LengthDisplay = FormatLength(snap.TextLength);
        PreviewLine = snap.Preview;
    }

    public long Id { get; }
    public string DocumentTitle { get; }
    public string TimeDisplay { get; }
    public string FullTimeDisplay { get; }
    public string LengthDisplay { get; }
    public string PreviewLine { get; }

    private static bool IsToday(DateTime local) => local.Date == DateTime.Now.Date;

    private static string FormatLength(int chars)
    {
        if (chars < 1024) return $"{chars} ch";
        return $"{chars / 1024.0:0.#} KB";
    }
}
