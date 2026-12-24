using System;
using SQLExtended.Cache;
using SQLExtended.Cache.Models;
using SQLExtended.Localization;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace SQLExtended;

/// <summary>
/// Shows schema cache state in the VS/SSMS status bar.
/// </summary>
internal static class CacheStatusBar
{
    private static IVsStatusbar _statusBar;

    public static void Initialize(IServiceProvider serviceProvider)
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _statusBar = serviceProvider.GetService(typeof(SVsStatusbar)) as IVsStatusbar;

        // Subscribe to cache events
        SchemaCache.Instance.CacheRefreshed += OnCacheRefreshed;
    }

    public static void SetText(string text)
    {
        try
        {
            ThreadHelper.JoinableTaskFactory.Run(async () =>
            {
                await ThreadHelper.JoinableTaskFactory.SwitchToMainThreadAsync();
                _statusBar?.SetText(text);
            });
        }
        catch
        {
            // Status bar update failure is non-critical
        }
    }

    private static void OnCacheRefreshed(object sender, CacheRefreshEventArgs args)
    {
        string message = args.NewState switch
        {
            CacheState.Ready => Loc.Instance.Format("CacheStatus_Ready", args.DatabaseName, args.ObjectCount),
            CacheState.Loading => Loc.Instance.Format("CacheStatus_Loading", args.DatabaseName),
            CacheState.Error => Loc.Instance.Format("CacheStatus_Error", args.DatabaseName),
            CacheState.Stale => Loc.Instance.Format("CacheStatus_Stale", args.DatabaseName),
            _ => Loc.Instance["CacheStatus_NotLoaded"]
        };

        SetText(message);
    }

    public static void Dispose()
    {
        SchemaCache.Instance.CacheRefreshed -= OnCacheRefreshed;
    }
}
