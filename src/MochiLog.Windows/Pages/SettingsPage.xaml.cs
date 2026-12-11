using System.Diagnostics;
using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using MochiLog_Windows.Services;
using Windows.ApplicationModel.DataTransfer;
using Windows.ApplicationModel.Email;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MochiLog_Windows.Pages;

public sealed partial class SettingsPage : Page
{
    private readonly CompanionRuntime _runtime = CompanionRuntime.Shared;

    private bool _rendering;
    private bool _ready;
    private string _debugContent = "";
    private string _phoneContent = "";
    private int _logGeneration;
    private int _renderQueued;
    private bool _loaded;
    private string? _logRequestKey;

    public SettingsPage()
    {
        InitializeComponent();
        PageTitle.Text = UiText.Get("win_settings");
        AutomaticUpdateToggle.Header = UiText.Get("update_optin_title");
        AutomaticUpdateNote.Text = UiText.Get("update_optin_note");
        AutomaticUpdateToggle.IsOn = UpdatePreferences.Enabled;
        AutomaticUpdateToggle.Toggled += async (_, _) =>
        {
            try
            {
                UpdatePreferences.Enabled = AutomaticUpdateToggle.IsOn;
                if (((App)Application.Current).MainWindow is { } window)
                    await window.ConfigureAutomaticUpdatesAsync();
            }
            catch (Exception error)
            {
                await ShowErrorAsync(error.Message);
            }
        };
        StartupToggle.Header = UiText.Get("win_startup");
        StartupToggle.IsOn = StartupRegistration.Enabled;
        StartupToggle.Toggled += StartupToggled;
        TrayToggle.Header = UiText.Get("win_tray");
        TrayToggle.IsOn = TrayPreferences.Enabled;
        TrayToggle.Toggled += TrayToggled;
        UpdateTrayStatus();
        ReleaseUiToggle.Header = UiText.Get("ui_memory_title");
        ReleaseUiNote.Text = UiText.Get("ui_memory_note");
        ReleaseUiToggle.IsOn = UiMemoryPreferences.Enabled;
        ReleaseUiToggle.Toggled += async (_, _) =>
        {
            try
            {
                UiMemoryPreferences.Enabled = ReleaseUiToggle.IsOn;
            }
            catch (Exception error)
            {
                await ShowErrorAsync(error.Message);
            }
        };
        SupportTitle.Text = UiText.Get("win_support");
        SupportIntro.Text = UiText.Get("win_support_intro");
        SupportDevicePicker.Header = UiText.Get("win_support_device");
        NicknameBox.Header = UiText.Get("win_support_nickname");
        EmailBox.Header = UiText.Get("win_support_email");
        MessageBox.Header = UiText.Get("win_support_message");
        IncidentTitle.Text = UiText.Get("mt_log_incident");
        IncidentHint.Text = UiText.Get("mt_log_support_days");
        IncidentDatePicker.Date = DateTimeOffset.Now;
        IncidentTimePicker.Time = DateTime.Now.TimeOfDay;
        PrivacyNote.Text = UiText.Get("win_privacy");
        ExportButton.Content = UiText.Get("win_export");
        MailButton.Content = UiText.Get("win_mail");
        DebugTitle.Text = UiText.Get("win_debug");
        DebugCategoryPicker.Header = UiText.Get("mt_log_category");
        PhoneCategoryPicker.Header = UiText.Get("mt_log_category");
        DebugDayPicker.Header = UiText.Get("mt_log_date");
        RetentionPicker.Header = UiText.Get("mt_log_retention");
        RetentionPicker.ItemsSource = new[] { 7, 30, 90, 180, 365 };
        RetentionPicker.SelectedItem = _runtime.DebugRetentionDays;
        DeleteDebugButton.Content = UiText.Get("mt_log_delete");
        CopyButton.Content = UiText.Get("win_copy");
        RefreshDebugButton.Content = UiText.Get("mt_015");
        PhoneTitle.Text = UiText.Get("win_phone_report");
        PhoneDayPicker.Header = UiText.Get("mt_log_date");
        CopyPhoneButton.Content = UiText.Get("win_copy");
        HelpTitle.Text = UiText.Get("win_help");
        HelpContent.Text = UiText.Get("win_help_content");
        _ready = true;
        Loaded += (_, _) =>
        {
            _loaded = true;
            _runtime.Changed += RuntimeChanged;
            Render();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _logGeneration++;
            _logRequestKey = null;
            _runtime.Changed -= RuntimeChanged;
            Interlocked.Exchange(ref _renderQueued, 0);
        };
    }

    /// <summary>高頻度なランタイム通知を UI スレッド 1 回の再描画へ合流させる。</summary>
    private void RuntimeChanged()
    {
        if (!_loaded || Interlocked.Exchange(ref _renderQueued, 1) != 0)
            return;
        if (
            !DispatcherQueue.TryEnqueue(() =>
            {
                Interlocked.Exchange(ref _renderQueued, 0);
                if (_loaded)
                    Render();
            })
        )
            Interlocked.Exchange(ref _renderQueued, 0);
    }

    private void UpdateTrayStatus()
    {
        var window = ((App)Microsoft.UI.Xaml.Application.Current).MainWindow;
        TrayStatus.Text = window?.TrayError is { } error
            ? UiText.Format("win_tray_status_failed", error)
            : UiText.Get(
                window?.IsTrayReady == true
                    ? "win_tray_status_ready"
                    : "win_tray_status_unavailable"
            );
    }

    private void Render()
    {
        // Updating picker selections can synchronously raise SelectionChanged.
        if (_rendering)
            return;
        _rendering = true;
        try
        {
            var selected = SupportDevicePicker.SelectedIndex;
            var labels = _runtime
                .GetPhonesSnapshot()
                .Select(phone => $"{phone.Name} ({phone.Model})")
                .ToArray();
            if (
                SupportDevicePicker.ItemsSource is not string[] current
                || !current.SequenceEqual(labels)
            )
            {
                SupportDevicePicker.ItemsSource = labels;
                SupportDevicePicker.SelectedIndex =
                    selected >= 0 && selected < labels.Length ? selected
                    : labels.Length > 0 ? 0
                    : -1;
            }
            UpdateMailButtonState();
        }
        finally
        {
            _rendering = false;
        }
        if (_loaded)
            _ = ReloadLogsAsync();
    }

    /// <summary>サポート入力欄の変更時のみ軽量にメール送信ボタンの有効状態を更新する。</summary>
    private void UpdateMailButtonState()
    {
        MailButton.IsEnabled =
            !string.IsNullOrWhiteSpace(NicknameBox.Text)
            && !string.IsNullOrWhiteSpace(EmailBox.Text)
            && !string.IsNullOrWhiteSpace(MessageBox.Text);
    }

    // Runtime status changes must not repeatedly read and parse multi-MB logs on
    // the UI thread. A viewer snapshot changes only on selection or refresh.
    private async Task ReloadLogsAsync()
    {
        var day = DebugDayPicker.SelectedItem as string;
        var phoneDay = PhoneDayPicker.SelectedItem as string;
        var phone = SelectedPhone();
        var category = SelectedCategory(DebugCategoryPicker);
        var phoneCategory = SelectedCategory(PhoneCategoryPicker);
        var key =
            $"{DateTime.Today:yyyy-MM-dd}|{day}|{phoneDay}|{phone?.PhysicalDeviceId}|{category}|{phoneCategory}";
        if (_logRequestKey == key)
            return;
        _logRequestKey = key;
        var generation = ++_logGeneration;
        CopyButton.IsEnabled = CopyPhoneButton.IsEnabled = false;
        DebugLoading.IsActive = PhoneLoading.IsActive = true;
        DebugLoading.Visibility = PhoneLoading.Visibility = Visibility.Visible;
        try
        {
            var snapshot = await Task.Run(() =>
            {
                var days = _runtime.DebugLogDays.ToArray();
                var phoneDays = _runtime.PhoneDebugDays(phone).ToArray();
                var selectedDay =
                    day is not null && days.Contains(day) ? day : days.FirstOrDefault();
                var selectedPhoneDay =
                    phoneDay is not null && phoneDays.Contains(phoneDay)
                        ? phoneDay
                        : phoneDays.FirstOrDefault();
                var raw = selectedDay is not null
                    ? _runtime.DebugLogForDay(selectedDay)
                    : _runtime.DebugLog;
                var phoneRaw = selectedPhoneDay is not null
                    ? _runtime.PhoneDebugForDay(phone, selectedPhoneDay)
                    : _runtime.PhoneDiagnosticsText(phone);
                var inspected = DiagnosticLogViewer.Inspect(raw, category);
                var selectedCategory =
                    category is not null && inspected.Categories.Contains(category)
                        ? category
                        : null;
                if (category is not null && selectedCategory is null)
                    inspected = DiagnosticLogViewer.Inspect(raw, null);
                var phoneInspected = DiagnosticLogViewer.Inspect(phoneRaw, phoneCategory);
                var selectedPhoneCategory =
                    phoneCategory is not null && phoneInspected.Categories.Contains(phoneCategory)
                        ? phoneCategory
                        : null;
                if (phoneCategory is not null && selectedPhoneCategory is null)
                    phoneInspected = DiagnosticLogViewer.Inspect(phoneRaw, null);
                return (
                    days,
                    phoneDays,
                    selectedDay,
                    selectedPhoneDay,
                    categories: inspected.Categories,
                    phoneCategories: phoneInspected.Categories,
                    selectedCategory,
                    selectedPhoneCategory,
                    text: inspected.FilteredText,
                    phoneText: phoneInspected.FilteredText,
                    lines: inspected.Lines,
                    phoneLines: phoneInspected.Lines
                );
            });
            if (!_loaded || generation != _logGeneration)
                return;
            _rendering = true;
            try
            {
                DebugDayPicker.ItemsSource = snapshot.days;
                DebugDayPicker.SelectedItem = snapshot.selectedDay;
                PhoneDayPicker.ItemsSource = snapshot.phoneDays;
                PhoneDayPicker.SelectedItem = snapshot.selectedPhoneDay;
                UpdateCategoryPicker(
                    DebugCategoryPicker,
                    snapshot.categories,
                    snapshot.selectedCategory
                );
                UpdateCategoryPicker(
                    PhoneCategoryPicker,
                    snapshot.phoneCategories,
                    snapshot.selectedPhoneCategory
                );
                _debugContent = snapshot.text;
                _phoneContent = snapshot.phoneText;
                DebugText.ItemsSource = snapshot.lines;
                PhoneText.ItemsSource = snapshot.phoneLines;
                _logRequestKey =
                    $"{DateTime.Today:yyyy-MM-dd}|{snapshot.selectedDay}|{snapshot.selectedPhoneDay}|{phone?.PhysicalDeviceId}|{snapshot.selectedCategory}|{snapshot.selectedPhoneCategory}";
            }
            finally
            {
                _rendering = false;
            }
        }
        catch (Exception error)
        {
            if (_loaded && generation == _logGeneration)
                await ShowErrorAsync(error.Message);
        }
        finally
        {
            if (_loaded && generation == _logGeneration)
            {
                DebugLoading.IsActive = PhoneLoading.IsActive = false;
                DebugLoading.Visibility = PhoneLoading.Visibility = Visibility.Collapsed;
                CopyButton.IsEnabled = _debugContent.Length > 0;
                CopyPhoneButton.IsEnabled = _phoneContent.Length > 0;
            }
        }
    }

    private static string? SelectedCategory(ComboBox picker) =>
        (picker.SelectedItem as ComboBoxItem)?.Tag as string is { } category && category != "all"
            ? category
            : null;

    private static void UpdateCategoryPicker(ComboBox picker, string[] categories, string? selected)
    {
        var ids = new[] { "all" }.Concat(categories).ToArray();
        if (
            !picker
                .Items.OfType<ComboBoxItem>()
                .Select(item => item.Tag as string)
                .SequenceEqual(ids)
        )
        {
            picker.Items.Clear();
            foreach (var id in ids)
                picker.Items.Add(
                    new ComboBoxItem
                    {
                        Tag = id,
                        Content = UiText.Get("mt_log_" + id.Replace('-', '_')),
                    }
                );
        }
        picker.SelectedIndex = Math.Max(0, Array.IndexOf(ids, selected ?? "all"));
    }

    private void DebugCategoryChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DebugText is not null && PhoneText is not null)
            Render();
    }

    private PairedPhone? SelectedPhone()
    {
        var phones = _runtime.GetPhonesSnapshot();
        return SupportDevicePicker.SelectedIndex is >= 0 and var index && index < phones.Length
            ? phones[index]
            : null;
    }

    private void SupportDeviceChanged(object sender, SelectionChangedEventArgs args) => Render();

    private void SupportTextChanged(object sender, TextChangedEventArgs args) =>
        UpdateMailButtonState();

    private void RefreshDebugClicked(object sender, RoutedEventArgs args)
    {
        _logRequestKey = null;
        Render();
    }

    private void DebugDayChanged(object sender, SelectionChangedEventArgs args)
    {
        if (DebugText is not null)
            Render();
    }

    private void PhoneDayChanged(object sender, SelectionChangedEventArgs args)
    {
        if (PhoneText is not null)
            Render();
    }

    private async void RetentionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_ready || !_loaded)
            return;
        if (RetentionPicker.SelectedItem is int days && _runtime is not null)
        {
            try
            {
                await Task.Run(() => _runtime.DebugRetentionDays = days);
                if (!_loaded)
                    return;
                _logRequestKey = null;
                Render();
            }
            catch (Exception error)
            {
                if (_loaded)
                    await ShowErrorAsync(error.Message);
            }
        }
    }

    private async void DeleteDebugClicked(object sender, RoutedEventArgs args)
    {
        try
        {
            var result = await DialogCoordinator.ShowAsync(
                new ContentDialog
                {
                    XamlRoot = XamlRoot,
                    Title = UiText.Get("mt_log_delete_confirm"),
                    PrimaryButtonText = UiText.Get("mt_log_delete"),
                    CloseButtonText = UiText.Get("win_close"),
                }
            );
            if (result != ContentDialogResult.Primary)
                return;
            await Task.Run(() => _runtime.DeleteDebugLogs());
            if (!_loaded)
                return;
            _logRequestKey = null;
            Render();
        }
        catch (Exception error)
        {
            if (_loaded)
                await ShowErrorAsync(error.Message);
        }
    }

    private void CopyClicked(object sender, RoutedEventArgs args)
    {
        var package = new DataPackage();
        package.SetText(_debugContent);
        Clipboard.SetContent(package);
    }

    private void CopyPhoneClicked(object sender, RoutedEventArgs args)
    {
        var package = new DataPackage();
        package.SetText(_phoneContent);
        Clipboard.SetContent(package);
    }

    private async void StartupToggled(object sender, RoutedEventArgs args)
    {
        try
        {
            StartupRegistration.SetEnabled(StartupToggle.IsOn);
        }
        catch (Exception error)
        {
            await ShowErrorAsync(error.Message);
        }
    }

    private async void TrayToggled(object sender, RoutedEventArgs args)
    {
        try
        {
            TrayPreferences.Enabled = TrayToggle.IsOn;
            ((App)Microsoft.UI.Xaml.Application.Current).MainWindow?.UpdateTrayPreference();
            UpdateTrayStatus();
            if (StartupRegistration.Enabled)
                StartupRegistration.SetEnabled(true);
        }
        catch (Exception error)
        {
            try
            {
                TrayPreferences.Enabled = false;
            }
            catch
            { /* Closing still exits if the icon was not created. */
            }
            TrayToggle.Toggled -= TrayToggled;
            TrayToggle.IsOn = TrayPreferences.Enabled;
            TrayToggle.Toggled += TrayToggled;
            await ShowErrorAsync(error.Message);
        }
    }

    private DateTime IncidentDateTime =>
        (IncidentDatePicker.Date ?? DateTimeOffset.Now).Date.Add(IncidentTimePicker.Time);

    private async Task<string> ExportReportAsync()
    {
        var selected = SelectedPhone();
        var incident = IncidentDateTime;
        var computerData = await Task.Run(() => _runtime.SupportDiagnosticsData(selected));
        var phoneData = _runtime.PhoneSupportDiagnosticsData(selected);
        var directory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads",
            "MochiLog-support-"
                + DateTimeOffset.Now.ToString("yyyyMMdd-HHmmss")
                + "-"
                + Guid.NewGuid().ToString("N")[..8]
        );
        var sources = new List<SupportLogExport.Source>
        {
            new("mochilog-windows", Path.Combine(StateStore.Root, "DebugLogs")),
        };
        if (selected is not null)
            sources.Add(
                new(
                    "mochilog-iphone",
                    Path.Combine(
                        StateStore.Root,
                        "PhoneDebugLogs",
                        selected.PhysicalDeviceId.ToString("D").ToUpperInvariant()
                    )
                )
            );
        var diagnostics = new List<SupportLogExport.Diagnostic>
        {
            new("mochilog-windows-diagnostics.json", computerData),
            new(
                "mochilog-windows-settings.json",
                SupportSettingsSnapshot.Formatted(await Task.Run(_runtime.SettingsSnapshot))
            ),
        };
        var unavailable = new List<string>();
        if (phoneData is not null)
        {
            diagnostics.Add(new("mochilog-iphone-diagnostics.json", phoneData));
            if (SupportSettingsSnapshot.Extract(phoneData) is { } settings)
                diagnostics.Add(
                    new(
                        "mochilog-iphone-settings.json",
                        SupportSettingsSnapshot.Formatted(settings)
                    )
                );
            else
                unavailable.Add(
                    "iphone: settings snapshot not received, omitted or from an older app"
                );
        }
        else
            unavailable.Add(
                "iphone: no selected app-paired device or remote diagnostics not yet received"
            );
        var days = Enumerable
            .Range(0, 3)
            .Select(offset =>
                incident.AddDays(-offset).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)
            )
            .ToArray();
        var files = await Task.Run(() =>
            SupportLogExport.Prepare(sources, days, diagnostics, directory, unavailable.ToArray())
        );
        return await Task.Run(() => SupportArchive.Create(files, directory));
    }

    private async void ExportClicked(object sender, RoutedEventArgs args)
    {
        try
        {
            var files = await ExportReportAsync();
            Process.Start(
                new ProcessStartInfo("explorer.exe", $"/select,\"{files}\"")
                {
                    UseShellExecute = true,
                }
            );
        }
        catch (Exception error)
        {
            await ShowErrorAsync(error.Message);
        }
    }

    private async void MailClicked(object sender, RoutedEventArgs args)
    {
        try
        {
            var files = await ExportReportAsync();
            var subject = "[MochiLog Windows] PC transfer alpha support";
            var body =
                $"{UiText.Get("win_support_nickname")}: {NicknameBox.Text}\r\n"
                + $"{UiText.Get("win_support_email")}: {EmailBox.Text}\r\n"
                + $"{UiText.Get("win_support_device")}: {SelectedPhone()?.Model ?? "-"}\r\n\r\n"
                + $"{UiText.Get("mt_log_incident")}: {IncidentDateTime:g}\r\n\r\n"
                + $"{UiText.Get("win_support_message")}:\r\n{MessageBox.Text}";
            try
            {
                var message = new EmailMessage { Subject = subject, Body = body };
                message.To.Add(new EmailRecipient("support@mochilog.ryuya-dev.net"));
                foreach (var file in new[] { files })
                {
                    var storage = await StorageFile.GetFileFromPathAsync(file);
                    message.Attachments.Add(
                        new EmailAttachment(
                            Path.GetFileName(file),
                            RandomAccessStreamReference.CreateFromFile(storage)
                        )
                    );
                }
                await EmailManager.ShowComposeNewEmailAsync(message);
            }
            catch
            {
                // mailto: の URL 長制限（約 2,000 文字）超過による ShellExecute 失敗を防ぐため安全長へ収め、
                // さらに explorer.exe /select は mailto 起動結果と独立して必ず実行する
                var fullBody = body + "\r\n\r\n" + UiText.Get("win_mail_body") + "\r\n" + files;
                var prefix = $"mailto:support@mochilog.ryuya-dev.net?subject={Uri.EscapeDataString(subject)}&body=";
                var encodedBody = Uri.EscapeDataString(fullBody);
                const int maxMailtoLength = 1900;
                if (prefix.Length + encodedBody.Length > maxMailtoLength)
                {
                    var trimmed = fullBody;
                    while (trimmed.Length > 0 && prefix.Length + Uri.EscapeDataString(trimmed + "...").Length > maxMailtoLength)
                        trimmed = trimmed[..Math.Max(0, trimmed.Length - Math.Max(16, trimmed.Length / 4))];
                    encodedBody = Uri.EscapeDataString(trimmed.Length > 0 ? trimmed + "..." : files);
                }
                Exception? mailError = null;
                try
                {
                    Process.Start(new ProcessStartInfo(prefix + encodedBody) { UseShellExecute = true });
                }
                catch (Exception error)
                {
                    mailError = error;
                }
                try
                {
                    Process.Start(
                        new ProcessStartInfo("explorer.exe", $"/select,\"{files}\"")
                        {
                            UseShellExecute = true,
                        }
                    );
                }
                catch (Exception explorerError)
                {
                    mailError ??= explorerError;
                }
                if (mailError is not null)
                    await ShowErrorAsync(mailError.Message);
            }
        }
        catch (Exception error)
        {
            await ShowErrorAsync(error.Message);
        }
    }

    private async Task ShowErrorAsync(string message) =>
        await DialogCoordinator.ShowAsync(
            new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Get("win_setup_failed"),
                Content = message,
                CloseButtonText = UiText.Get("win_close"),
            }
        );
}
