using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MochiLog_Windows.Services;
using Windows.Storage.Pickers;

namespace MochiLog_Windows.Pages;

public sealed class BatteryLogRow
{
    public StoredBatteryLog Log { get; }
    public string DeviceName => Log.DeviceName;
    public string Name => Log.Name;
    public string KindAndDay =>
        (Log.Kind == "Watch" ? "Apple Watch" : "iPhone / iPad") + " · " + Log.LogDay;
    public string SizeText =>
        Log.Size >= 1_000_000 ? $"{Log.Size / 1_000_000.0:F1} MB" : $"{Log.Size / 1_000.0:F0} KB";
    public string Status => UiText.Get(Log.Pending ? "mt_battery_pending" : "mt_battery_saved");
    public Brush StatusBackground { get; }
    public Brush StatusForeground { get; }

    public BatteryLogRow(
        StoredBatteryLog log,
        Brush pendingBackground,
        Brush pendingForeground,
        Brush savedBackground,
        Brush savedForeground
    )
    {
        Log = log;
        StatusBackground = log.Pending ? pendingBackground : savedBackground;
        StatusForeground = log.Pending ? pendingForeground : savedForeground;
    }
}

public sealed partial class BatteryLogsPage : Page
{
    private readonly CompanionRuntime _runtime = CompanionRuntime.Shared;
    private readonly SemaphoreSlim _saveGate = new(1, 1);
    private List<BatteryLogRow> _all = [];
    private bool _ready;
    private bool _loaded;
    private int _loadGeneration;
    private int _saveGeneration;

    private static Brush ResolveBrush(
        string key,
        Windows.UI.Color fallback,
        double opacity = 1.0
    ) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : new SolidColorBrush(fallback) { Opacity = opacity };

    public BatteryLogsPage()
    {
        InitializeComponent();
        PageTitle.Text = UiText.Get("mt_battery_logs");
        PageIntro.Text = UiText.Get("mt_battery_pending_hint");
        StorageTitle.Text = UiText.Get("mt_battery_storage_policy");
        KeepToggle.Header = UiText.Get("mt_battery_keep_after_send");
        KeepHint.Text = UiText.Get("mt_battery_keep_hint");
        LimitBox.Header = UiText.Get("mt_battery_limit") + " (MB)";
        MonthsBox.Header = UiText.Get("mt_battery_months");
        SearchBox.PlaceholderText = UiText.Get("mt_battery_search");
        RefreshButton.Content = UiText.Get("mt_015");
        ExportButton.Content = UiText.Get("mt_battery_export");
        ResendButton.Content = UiText.Get("mt_battery_resend");
        DeleteButton.Content = UiText.Get("mt_battery_delete");
        PendingHint.Text = UiText.Get("mt_battery_pending_hint");
        EmptyLogsText.Text = UiText.Get("mt_battery_pending_hint");
        var settings = BatteryLogStorage.Settings;
        KeepToggle.IsOn = settings.KeepAfterDelivery;
        LimitBox.Value = settings.LimitMB;
        MonthsBox.Value = settings.RetentionMonths;
        _ready = true;
        ActualThemeChanged += (_, _) =>
        {
            if (_loaded && _all.Count > 0)
                RebuildRowBrushes();
        };
        Loaded += (_, _) =>
        {
            _loaded = true;
            _ = RefreshAsync(prune: true);
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _loadGeneration++;
        };
        SelectionChanged(null!, null!);
    }

    /// <summary>実行時のテーマ変更に合わせて一覧行のステータスバッジ用ブラシを再解決する。</summary>
    private void RebuildRowBrushes()
    {
        var pendingBg = ResolveBrush(
            "CompanionWarningBadgeBackground",
            Microsoft.UI.Colors.Orange,
            0.14
        );
        var pendingFg = ResolveBrush("CompanionWarningAccentBrush", Microsoft.UI.Colors.Orange);
        var savedBg = ResolveBrush(
            "CompanionSuccessBadgeBackground",
            Microsoft.UI.Colors.LimeGreen,
            0.14
        );
        var savedFg = ResolveBrush("CompanionSuccessAccentBrush", Microsoft.UI.Colors.LimeGreen);
        _all = _all
            .Select(row => new BatteryLogRow(row.Log, pendingBg, pendingFg, savedBg, savedFg))
            .ToList();
        ApplySearch();
    }

    private void SettingsChanged(object sender, RoutedEventArgs args) => _ = SaveSettingsAsync();

    private void NumberSettingsChanged(NumberBox sender, NumberBoxValueChangedEventArgs args) =>
        _ = SaveSettingsAsync();

    /// <summary>設定保存を直列化し、連続操作時に古い値が最新値を上書きしないようにする。</summary>
    private async Task SaveSettingsAsync()
    {
        if (!_ready || double.IsNaN(LimitBox.Value) || double.IsNaN(MonthsBox.Value))
            return;
        var generation = ++_saveGeneration;
        var keep = KeepToggle.IsOn;
        var limit = (int)LimitBox.Value;
        var months = (int)MonthsBox.Value;
        await _saveGate.WaitAsync();
        try
        {
            if (generation != _saveGeneration)
                return;
            await Task.Run(() => BatteryLogStorage.UpdateSettings(keep, limit, months));
        }
        catch (Exception error)
        {
            if (_loaded)
                NoticeText.Text = error.Message;
            return;
        }
        finally
        {
            _saveGate.Release();
        }
        if (_loaded && generation == _saveGeneration)
            await RefreshAsync(prune: false);
    }

    /// <summary>ログ一覧の取得とサイズ集計をバックグラウンドスレッドで非同期実行する。</summary>
    private async Task RefreshAsync(bool prune)
    {
        var generation = ++_loadGeneration;
        var phones = _runtime.GetPhonesSnapshot();
        LogsLoading.IsActive = true;
        LogsLoading.Visibility = Visibility.Visible;
        try
        {
            var result = await Task.Run(() =>
            {
                if (prune)
                    BatteryLogStorage.Prune();
                var logs = BatteryLogStorage.List(phones);
                long archived = 0;
                long pending = 0;
                foreach (var log in logs)
                {
                    if (log.Pending)
                        pending += log.Size;
                    else
                        archived += log.Size;
                }
                return (logs, archived, pending, limitMB: BatteryLogStorage.Settings.LimitMB);
            });
            if (!_loaded || generation != _loadGeneration)
                return;
            var pendingBg = ResolveBrush(
                "CompanionWarningBadgeBackground",
                Microsoft.UI.Colors.Orange,
                0.14
            );
            var pendingFg = ResolveBrush(
                "CompanionWarningAccentBrush",
                Microsoft.UI.Colors.Orange
            );
            var savedBg = ResolveBrush(
                "CompanionSuccessBadgeBackground",
                Microsoft.UI.Colors.LimeGreen,
                0.14
            );
            var savedFg = ResolveBrush(
                "CompanionSuccessAccentBrush",
                Microsoft.UI.Colors.LimeGreen
            );
            _all = result
                .logs.Select(log => new BatteryLogRow(log, pendingBg, pendingFg, savedBg, savedFg))
                .ToList();
            ApplySearch();
            UsageText.Text =
                $"{UiText.Get("mt_battery_archive_usage")}: "
                + $"{result.archived / 1_000_000.0:F1} / {result.limitMB} MB  ·  "
                + $"{UiText.Get("mt_battery_pending_usage")}: {result.pending / 1_000_000.0:F1} MB";
        }
        catch (Exception error)
        {
            if (_loaded && generation == _loadGeneration)
                NoticeText.Text = error.Message;
        }
        finally
        {
            if (_loaded && generation == _loadGeneration)
            {
                LogsLoading.IsActive = false;
                LogsLoading.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void ApplySearch()
    {
        var query = SearchBox.Text?.Trim() ?? "";
        IReadOnlyList<BatteryLogRow> filtered = string.IsNullOrEmpty(query)
            ? _all
            : _all.Where(row =>
                    row.DeviceName.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                    || row.KindAndDay.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                )
                .ToArray();
        LogsList.ItemsSource = filtered;
        EmptyLogsText.Visibility = filtered.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        SelectionChanged(null!, null!);
    }

    private StoredBatteryLog[] Selected() =>
        LogsList.SelectedItems.Cast<BatteryLogRow>().Select(row => row.Log).ToArray();

    private void SelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        var selected = Selected();
        var phones = _runtime.GetPhonesSnapshot();
        ExportButton.IsEnabled = selected.Length > 0;
        ResendButton.IsEnabled = selected.Any(row =>
            !row.Pending
            && phones.Any(phone => phone.PhysicalDeviceId == row.DeviceId)
        );
        DeleteButton.IsEnabled = selected.Any(row => !row.Pending);
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) => ApplySearch();

    private void RefreshClicked(object sender, RoutedEventArgs args) => _ = RefreshAsync(prune: true);

    private async void ExportClicked(object sender, RoutedEventArgs args)
    {
        var selected = Selected();
        if (selected.Length == 0)
            return;
        try
        {
            var picker = new FolderPicker();
            picker.FileTypeFilter.Add("*");
            var window = ((App)Microsoft.UI.Xaml.Application.Current).MainWindow;
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker,
                WinRT.Interop.WindowNative.GetWindowHandle(window)
            );
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null)
                return;
            ExportButton.IsEnabled = false;
            await Task.Run(() => BatteryLogStorage.Export(selected, folder.Path));
            NoticeText.Text = $"{selected.Length} {UiText.Get("mt_battery_exported")}";
        }
        catch (Exception error)
        {
            NoticeText.Text = error.Message;
        }
        finally
        {
            SelectionChanged(null!, null!);
        }
    }

    private async void ResendClicked(object sender, RoutedEventArgs args)
    {
        var selected = Selected();
        var phones = _runtime.GetPhonesSnapshot();
        ResendButton.IsEnabled = false;
        try
        {
            var count = await Task.Run(() => BatteryLogStorage.Requeue(selected, phones));
            if (count > 0)
                await Task.Run(_runtime.Server.AnnounceQueuedFiles);
            NoticeText.Text = $"{count} {UiText.Get("mt_battery_requeued")}";
            await RefreshAsync(prune: false);
        }
        catch (Exception error)
        {
            NoticeText.Text = error.Message;
        }
        finally
        {
            SelectionChanged(null!, null!);
        }
    }

    private async void DeleteClicked(object sender, RoutedEventArgs args)
    {
        var selected = Selected().Where(row => !row.Pending).ToArray();
        if (selected.Length == 0)
            return;
        var result = await DialogCoordinator.ShowAsync(
            new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Get("mt_battery_delete"),
                Content = UiText.Get("mt_battery_delete_confirm"),
                PrimaryButtonText = UiText.Get("mt_battery_delete"),
                CloseButtonText = UiText.Get("win_close"),
            }
        );
        if (result != ContentDialogResult.Primary)
            return;
        DeleteButton.IsEnabled = false;
        try
        {
            await Task.Run(() => BatteryLogStorage.Delete(selected));
            await RefreshAsync(prune: false);
        }
        catch (Exception error)
        {
            NoticeText.Text = error.Message;
        }
        finally
        {
            SelectionChanged(null!, null!);
        }
    }
}
