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
        Log.RawSize >= 1_000_000
            ? $"{Log.RawSize / 1_000_000.0:F1} MB"
            : $"{Log.RawSize / 1_000.0:F0} KB";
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
        CompressionToggle.Header = UiText.Get("win_archive_compress");
        OptimizeButton.Content = UiText.Get("win_archive_optimize");
        ZipButton.Content = UiText.Get("win_archive_zip");
        LimitBox.Header = UiText.Get("mt_battery_limit");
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
        CompressionToggle.IsOn = settings.CompressionEnabled;
        OptimizeButton.IsEnabled = settings.CompressionEnabled;
        SetChoices(LimitBox, [0, 100, 500, 1000, 5000], settings.LimitMB, FormatLimit);
        SetChoices(
            MonthsBox,
            [0, 1, 3, 6, 12, 24],
            settings.RetentionMonths,
            value => value.ToString()
        );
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
        _all = _all.Select(row => new BatteryLogRow(
                row.Log,
                pendingBg,
                pendingFg,
                savedBg,
                savedFg
            ))
            .ToList();
        ApplySearch();
    }

    private static string FormatLimit(int value) =>
        value switch
        {
            0 => UiText.Get("win_archive_unlimited"),
            _ when value % 1000 == 0 => $"{value / 1000} GB",
            _ => $"{value} MB",
        };

    private static void SetChoices(
        ComboBox box,
        int[] choices,
        int current,
        Func<int, string> format
    )
    {
        // 過去に数値入力した独自の上限も選択肢として残す。
        foreach (var value in choices.Append(current).Distinct().Order())
        {
            var item = new ComboBoxItem
            {
                Content = value == 0 ? UiText.Get("win_archive_unlimited") : format(value),
                Tag = value,
            };
            box.Items.Add(item);
            if (value == current)
                box.SelectedItem = item;
        }
    }

    private void SettingsChanged(object sender, RoutedEventArgs args) => _ = SaveSettingsAsync();

    private void PolicyChanged(object sender, SelectionChangedEventArgs args) =>
        _ = SaveSettingsAsync();

    /// <summary>設定保存を直列化し、連続操作時に古い値が最新値を上書きしないようにする。</summary>
    private async Task SaveSettingsAsync()
    {
        if (
            !_ready
            || LimitBox.SelectedItem is not ComboBoxItem { Tag: int limit }
            || MonthsBox.SelectedItem is not ComboBoxItem { Tag: int months }
        )
            return;
        var generation = ++_saveGeneration;
        var keep = KeepToggle.IsOn;
        var compress = CompressionToggle.IsOn;
        OptimizeButton.IsEnabled = false;
        await _saveGate.WaitAsync();
        try
        {
            if (generation != _saveGeneration)
                return;
            await Task.Run(() => BatteryLogStorage.UpdateSettings(keep, limit, months, compress));
            if (generation == _saveGeneration)
                OptimizeButton.IsEnabled = compress && !Optimizing.IsActive;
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
                var usage = BatteryLogStorage.GetArchiveUsage();
                var pending = logs.Where(log => log.Pending).Sum(log => log.RawSize);
                return (logs, usage, pending, limitMB: BatteryLogStorage.Settings.LimitMB);
            });
            if (!_loaded || generation != _loadGeneration)
                return;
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
            var savedFg = ResolveBrush(
                "CompanionSuccessAccentBrush",
                Microsoft.UI.Colors.LimeGreen
            );
            _all = result
                .logs.Select(log => new BatteryLogRow(log, pendingBg, pendingFg, savedBg, savedFg))
                .ToList();
            ApplySearch();
            var (stored, raw, _) = result.usage;
            var saved = raw == 0 ? 0 : 100.0 * (raw - stored) / raw;
            UsageText.Text =
                UiText.Format(
                    "win_archive_usage",
                    FormatSize(stored),
                    FormatSize(raw),
                    saved,
                    FormatLimit(result.limitMB)
                )
                + Environment.NewLine
                + UiText.Get("mt_battery_pending_usage")
                + " · "
                + FormatSize(result.pending);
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

    private static string FormatSize(long bytes) =>
        bytes switch
        {
            >= 1_000_000_000 => $"{bytes / 1_000_000_000.0:F2} GB",
            >= 1_000_000 => $"{bytes / 1_000_000.0:F2} MB",
            >= 1_000 => $"{bytes / 1_000.0:F1} KB",
            _ => $"{bytes} B",
        };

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
        ZipButton.IsEnabled = selected.Length > 0;
        ResendButton.IsEnabled = selected.Any(row =>
            !row.Pending && phones.Any(phone => phone.PhysicalDeviceId == row.DeviceId)
        );
        DeleteButton.IsEnabled = selected.Any(row => !row.Pending);
    }

    private void SearchChanged(object sender, TextChangedEventArgs args) => ApplySearch();

    private void RefreshClicked(object sender, RoutedEventArgs args) =>
        _ = RefreshAsync(prune: true);

    private async void OptimizeClicked(object sender, RoutedEventArgs args)
    {
        OptimizeButton.IsEnabled = false;
        Optimizing.IsActive = true;
        StorageNotice.Visibility = Visibility.Collapsed;
        try
        {
            await Task.Run(() =>
            {
                BatteryLogStorage.CompactArchives();
                BatteryLogStorage.Prune();
            });
            await RefreshAsync(prune: false);
            StorageNotice.Text = UiText.Get("win_archive_optimized");
        }
        catch (Exception error)
        {
            StorageNotice.Text = error.Message;
        }
        finally
        {
            StorageNotice.Visibility = Visibility.Visible;
            Optimizing.IsActive = false;
            OptimizeButton.IsEnabled = CompressionToggle.IsOn;
        }
    }

    private async void ExportZipClicked(object sender, RoutedEventArgs args)
    {
        var selected = Selected();
        if (selected.Length == 0)
            return;
        try
        {
            var picker = new FileSavePicker { SuggestedFileName = "MochiLog" };
            picker.FileTypeChoices.Add("ZIP", new List<string> { ".zip" });
            WinRT.Interop.InitializeWithWindow.Initialize(
                picker,
                WinRT.Interop.WindowNative.GetWindowHandle(((App)Application.Current).MainWindow)
            );
            var file = await picker.PickSaveFileAsync();
            if (file is null)
                return;
            ZipButton.IsEnabled = false;
            var path = file.Path;
            await Task.Run(() => BatteryLogStorage.ExportToZip(selected, path));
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
