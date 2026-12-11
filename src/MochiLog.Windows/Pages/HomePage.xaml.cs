using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using MochiLog_Windows.Services;
using QRCoder;
using Windows.Storage.Streams;

namespace MochiLog_Windows.Pages;

public sealed class DeviceListRow
{
    public string Name { get; }
    public string Model { get; }
    public string DeviceGlyph { get; }
    public string BadgeText { get; }
    public string BadgeGlyph { get; }
    public Brush AccentBrush { get; }
    public Brush BadgeBackground { get; }
    public string Key { get; }

    public static string BuildKey(ConnectedDevice device) =>
        $"{device.Udid}|{device.Name}|{device.Model}|{device.UsbConnected}|{device.UsbTrusted}";

    private static Brush ResolveBrush(string resourceKey, Windows.UI.Color fallback, double opacity = 1.0)
    {
        if (Application.Current.Resources.TryGetValue(resourceKey, out var resource) && resource is Brush brush)
            return brush;
        return new SolidColorBrush(fallback) { Opacity = opacity };
    }

    public DeviceListRow(ConnectedDevice device)
    {
        Name = device.Name;
        Model = string.IsNullOrWhiteSpace(device.Model)
            ? UiText.Get("win_model_unknown")
            : device.Model;
        DeviceGlyph = device.Model.StartsWith("iPad", StringComparison.OrdinalIgnoreCase)
            ? "\uE70A"
            : "\uE8EA";
        var needsTrust = device.UsbConnected && !device.UsbTrusted;
        BadgeText = UiText.Get(
            needsTrust ? "win_badge_trust_needed"
            : device.UsbConnected ? "win_badge_trusted"
            : "win_badge_wireless"
        );
        BadgeGlyph =
            needsTrust ? "\uE7BA"
            : device.UsbConnected ? "\uE73E"
            : "\uE701";
        if (needsTrust)
        {
            AccentBrush = ResolveBrush("CompanionWarningAccentBrush", Microsoft.UI.Colors.Orange);
            BadgeBackground = ResolveBrush("CompanionWarningBadgeBackground", Microsoft.UI.Colors.Orange, 0.14);
        }
        else if (device.UsbConnected)
        {
            AccentBrush = ResolveBrush("CompanionSuccessAccentBrush", Microsoft.UI.Colors.LimeGreen);
            BadgeBackground = ResolveBrush("CompanionSuccessBadgeBackground", Microsoft.UI.Colors.LimeGreen, 0.14);
        }
        else
        {
            AccentBrush = ResolveBrush("CompanionInfoAccentBrush", Microsoft.UI.Colors.DodgerBlue);
            BadgeBackground = ResolveBrush("CompanionInfoBadgeBackground", Microsoft.UI.Colors.DodgerBlue, 0.14);
        }
        Key = BuildKey(device);
    }
}

public sealed partial class HomePage : Page
{
    private readonly CompanionRuntime _runtime = CompanionRuntime.Shared;
    private ConnectedDevice? _usbDevice;
    private string? _selectedUdid;
    private bool _loaded;
    private int _renderQueued;
    private string[] _lastAvailableKeys = [];

    public HomePage()
    {
        InitializeComponent();
        SubtitleText.Text = UiText.Get("win_subtitle");
        LegacyMobileNotice.Title = UiText.Get("win_mobile_update_needed");
        LegacyMobileNotice.Message = UiText.Get("win_mobile_update_detail");
        LegacyMobileLink.Content = UiText.Get("win_mobile_update_link");
        FirstConnectionTitle.Text = UiText.Get("win_intro_title");
        FirstConnectionDescription.Text = UiText.Get("win_intro_detail");
        StatusTitle.Text = UiText.Get("win_status_title");
        RefreshButton.Content = UiText.Get("mt_015");
        CollectButton.Content = UiText.Get("win_collect_now");
        SetupTitle.Text = UiText.Get("win_setup_title");
        SetupStepsTitle.Text = UiText.Get("win_setup_steps_title");
        SetupRequirement.Text = UiText.Get("win_setup_requirement");
        AppleDevicesLink.Content = UiText.Get("win_get_apple_devices");
        ITunesLink.Content = UiText.Get("win_get_itunes");
        SoftwareRefreshButton.Content = UiText.Get("win_check_apple_software");
        SoftwareStatus.Text = UiText.Get("win_software_checking");
        ICloudNote.Text = UiText.Get("win_icloud_note");
        SetupStep1.Text = UiText.Get("win_step_1");
        SetupStep2.Text = UiText.Get("win_step_2");
        SetupStep3.Text = UiText.Get("win_step_3");
        UsbButton.Content = UiText.Get("win_usb");
        RepairUsbButton.Content = UiText.Get("win_usb_repair");
        DeviceHeading.Text = UiText.Get("win_found");
        DeviceSelectionHint.Text = UiText.Get("win_select_device_hint");
        DeviceEmptyText.Text = UiText.Get("win_none_found");
        DeviceList.SelectionChanged += (_, _) =>
        {
            if (DeviceList.SelectedIndex is >= 0 and var index && index < _runtime.Available.Count)
                _selectedUdid = _runtime.Available[index].Udid;
            PairButton.IsEnabled = SelectedDevice() is not null || _usbDevice is not null;
        };
        PairButton.Content = UiText.Get("win_pair");
        PairedTitle.Text = UiText.Get("win_paired");
        UnpairButton.Content = UiText.Get("win_unpair_button");
        ProcessingNote.Text = UiText.Get("win_note");
        ManualAddressHint.Text = UiText.Get("win_manual_device_ip");
        SaveManualAddressButton.Content = UiText.Get("win_save_ip");
        ClearManualAddressButton.Content = UiText.Get("win_clear_ip");
        PairedList.SelectionChanged += (_, _) =>
        {
            var phones = _runtime.GetPhonesSnapshot();
            if (
                PairedList.SelectedIndex is >= 0 and var index
                && index < phones.Length
            )
                ManualAddressBox.Text = phones[index].ManualAddress ?? "";
            UnpairButton.IsEnabled =
                PairedList.SelectedIndex >= 0
                && PairedList.SelectedIndex < phones.Length;
        };
        ActualThemeChanged += (_, _) =>
        {
            _lastAvailableKeys = [];
            if (_loaded)
                Render();
        };
        Loaded += (_, _) =>
        {
            _loaded = true;
            _runtime.Changed += RuntimeChanged;
            Render();
            _ = CheckAppleSoftwareAsync();
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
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

    private async void LegacyMobileClicked(object sender, RoutedEventArgs args) =>
        await Windows.System.Launcher.LaunchUriAsync(
            new Uri("https://apps.apple.com/app/mochilog/id6756904240")
        );

    private void ContentColumnSizeChanged(object sender, SizeChangedEventArgs args)
    {
        // Measure the styled column after its padding and maximum width are applied.
        // This also runs after the initial layout, not just after window resizes.
        var usable = Math.Max(
            0,
            args.NewSize.Width - ContentColumn.Padding.Left - ContentColumn.Padding.Right
        );
        DashboardGrid.Width = usable;
        StatusCard.Width = usable;
        FirstConnectionCard.Width = usable;
        var showIllustration = usable >= 640;
        FirstIllustrationColumn.Width = new GridLength(showIllustration ? 250 : 0);
        FirstConnectionIllustration.Visibility = showIllustration
            ? Visibility.Visible
            : Visibility.Collapsed;

        var wide = usable >= 900;
        var left = wide ? Math.Round((usable - 20) * 0.53) : usable;
        var right = wide ? usable - 20 - left : 0;
        MainColumn.Width = new GridLength(left);
        SideColumn.Width = new GridLength(right);
        PairedCard.Width = left;
        DeviceCard.Width = wide ? right : usable;
        GuideCard.Width = left;
        StepsCard.Width = wide ? right : usable;
        Grid.SetColumn(PairedCard, 0);
        Grid.SetRow(PairedCard, 0);
        Grid.SetColumn(DeviceCard, wide ? 1 : 0);
        Grid.SetRow(DeviceCard, wide ? 0 : 1);
        Grid.SetColumn(GuideCard, 0);
        Grid.SetRow(GuideCard, wide ? 1 : 2);
        Grid.SetColumn(StepsCard, wide ? 1 : 0);
        Grid.SetRow(StepsCard, wide ? 1 : 3);
        Grid.SetColumn(StatusActions, wide ? 2 : 1);
        Grid.SetRow(StatusActions, wide ? 0 : 1);
    }

    private async Task CheckAppleSoftwareAsync()
    {
        SoftwareRefreshButton.IsEnabled = false;
        SoftwareStatus.Text = UiText.Get("win_software_checking");
        try
        {
            var installed = await Task.Run(AppleDeviceSoftwareDetector.Detect);
            SoftwareStatus.Text = UiText.Get(
                installed switch
                {
                    { AppleDevices: true, ClassicITunes: true } => "win_software_both",
                    { AppleDevices: true } => "win_software_apple_devices",
                    { ClassicITunes: true } => "win_software_itunes",
                    { AppleDevicesCheckFailed: true } => "win_software_unknown",
                    _ => "win_software_missing",
                }
            );
            var needed = !installed.AppleDevices && !installed.ClassicITunes;
            SoftwareInfoBar.Severity = needed ? InfoBarSeverity.Warning : InfoBarSeverity.Success;
            AppleDevicesLink.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
            ITunesLink.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
            ICloudNote.Visibility = needed ? Visibility.Visible : Visibility.Collapsed;
        }
        finally
        {
            SoftwareRefreshButton.IsEnabled = true;
        }
    }

    private async void SoftwareRefreshClicked(object sender, RoutedEventArgs args) =>
        await CheckAppleSoftwareAsync();

    private void Render()
    {
        var phones = _runtime.GetPhonesSnapshot();
        LegacyMobileNotice.IsOpen = _runtime.LegacyPhoneIds.Count > 0;
        FirstConnectionCard.Visibility =
            phones.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        var usbDevices = _runtime.Available.Where(device => device.UsbConnected).ToArray();
        var introStatusKey =
            usbDevices.Any(device => !device.UsbTrusted) ? "win_intro_trust"
            : usbDevices.Length > 0 ? "win_intro_connected"
            : _runtime.Available.Count > 0 ? "win_intro_wireless"
            : "win_intro_waiting";
        FirstConnectionStatus.Text = UiText.Get(introStatusKey);
        FirstConnectionStatusIcon.Glyph =
            introStatusKey == "win_intro_waiting" ? "\uE946"
            : introStatusKey == "win_intro_trust" ? "\uE7BA"
            : "\uE73E";
        StatusText.Text = _runtime.Status;
        CollectionText.Text = _runtime.CollectionStatus;
        var currentDevices = _runtime.Available;
        var availableKeys = currentDevices.Select(DeviceListRow.BuildKey).ToArray();
        DeviceList.Visibility = availableKeys.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        DeviceEmptyPanel.Visibility =
            availableKeys.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (!_lastAvailableKeys.SequenceEqual(availableKeys) || DeviceList.ItemsSource is null)
        {
            _lastAvailableKeys = availableKeys;
            DeviceList.ItemsSource = currentDevices
                .Select(device => new DeviceListRow(device))
                .ToArray();
            if (currentDevices.Count == 1)
                _selectedUdid = currentDevices[0].Udid;
            var selected = -1;
            for (var index = 0; index < currentDevices.Count; index++)
            {
                if (currentDevices[index].Udid == _selectedUdid)
                {
                    selected = index;
                    break;
                }
            }
            if (selected >= 0)
                DeviceList.SelectedIndex = selected;
        }
        var pairedSelected = PairedList.SelectedIndex;
        var paired = phones
            .Select(phone =>
                $"{phone.Name} · {phone.Model} · "
                + (
                    phone.ConfirmedAt is null
                        ? UiText.Get("win_waiting_app")
                        : UiText.Get("win_connected")
                )
            )
            .ToArray();
        if (
            PairedList.ItemsSource is not string[] currentPaired
            || !currentPaired.SequenceEqual(paired)
        )
        {
            PairedList.ItemsSource = paired;
            if (pairedSelected >= 0 && pairedSelected < paired.Length)
                PairedList.SelectedIndex = pairedSelected;
        }
        CollectButton.IsEnabled = phones.Length > 0;
        PairButton.IsEnabled =
            _runtime.Available.Any(device => device.Udid == _selectedUdid)
            || _usbDevice is not null;
        UnpairButton.IsEnabled =
            PairedList.SelectedIndex >= 0 && PairedList.SelectedIndex < phones.Length;
    }

    private async void RefreshClicked(object sender, RoutedEventArgs args) =>
        await _runtime.RefreshAsync();

    private async void CollectClicked(object sender, RoutedEventArgs args) =>
        await _runtime.CollectAsync(manual: true);

    private async void UnpairClicked(object sender, RoutedEventArgs args)
    {
        var index = PairedList.SelectedIndex;
        var phones = _runtime.GetPhonesSnapshot();
        if (index < 0 || index >= phones.Length)
            return;
        var phone = phones[index];
        var answer = await DialogCoordinator.ShowAsync(
            new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Format("win_unpair_title", phone.Name),
                Content = UiText.Get("win_unpair_detail"),
                PrimaryButtonText = UiText.Get("win_unpair_button"),
                CloseButtonText = UiText.Get("win_close"),
                DefaultButton = ContentDialogButton.Close,
            }
        );
        if (answer != ContentDialogResult.Primary)
            return;
        try
        {
            _runtime.Unpair(phone);
            Render();
        }
        catch (Exception error)
        {
            await ShowMessageAsync(UiText.Get("win_setup_failed"), error.Message);
        }
    }

    private async void UsbClicked(object sender, RoutedEventArgs args) =>
        await RunUsbSetupAsync(repair: false);

    private async void RepairUsbClicked(object sender, RoutedEventArgs args) =>
        await RunUsbSetupAsync(repair: true);

    private async Task RunUsbSetupAsync(bool repair)
    {
        if (!UsbButton.IsEnabled)
            return;
        UsbButton.IsEnabled = false;
        RepairUsbButton.IsEnabled = false;
        UsbResultBar.Title = UiText.Get("win_usb_done");
        UsbResultBar.Message = UiText.Get("win_usb_wait");
        UsbResultBar.Severity = InfoBarSeverity.Informational;
        UsbResultBar.IsOpen = true;
        UsbProgressRing.Visibility = Visibility.Visible;
        UsbProgressRing.IsActive = true;
        try
        {
            if (repair)
            {
                UsbResultBar.Message = UiText.Get("win_usb_repairing");
                await Task.Run(() => AppleUsbRecovery.RepairAsync(CancellationToken.None));
            }
            _usbDevice = await _runtime.PrepareUsbAsync(
                SelectedDevice()?.Udid,
                (step, message) =>
                    DispatcherQueue.TryEnqueue(() =>
                        UsbResultBar.Message =
                            $"{step}/4 · {message} {UiText.Get("win_usb_wait_note")}"
                    )
            );
            RepairUsbButton.Visibility = Visibility.Collapsed;
            UsbResultBar.Message = UiText.Get("win_usb_done_detail");
            UsbResultBar.Severity = InfoBarSeverity.Success;
        }
        catch (Exception error)
        {
            UsbResultBar.Title = UiText.Get("win_setup_failed");
            UsbResultBar.Message = error.Message;
            UsbResultBar.Severity = InfoBarSeverity.Error;
            RepairUsbButton.Visibility =
                error is AppleUsbBridgeUnavailableException
                    ? Visibility.Visible
                    : Visibility.Collapsed;
        }
        finally
        {
            UsbProgressRing.IsActive = false;
            UsbProgressRing.Visibility = Visibility.Collapsed;
            UsbButton.IsEnabled = true;
            RepairUsbButton.IsEnabled = true;
        }
    }

    private ConnectedDevice? SelectedDevice() =>
        _runtime.Available.FirstOrDefault(device => device.Udid == _selectedUdid);

    private async void PairClicked(object sender, RoutedEventArgs args)
    {
        var device = SelectedDevice() ?? _usbDevice;
        if (device is null)
        {
            await ShowMessageAsync(UiText.Get("win_select"), UiText.Get("win_select_pair"));
            return;
        }
        PairButton.IsEnabled = false;
        try
        {
            if (device.UsbConnected && !device.UsbTrusted)
            {
                device = await _runtime.PrepareUsbAsync(device.Udid);
                _usbDevice = device;
            }
            var invite = _runtime.BeginPairing(device);
            using var qrData = QRCodeGenerator.GenerateQrCode(
                invite.Url,
                QRCodeGenerator.ECCLevel.Q
            );
            var png = new PngByteQRCode(qrData).GetGraphic(7);
            using var memory = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(memory))
            {
                writer.WriteBytes(png);
                await writer.StoreAsync();
                writer.DetachStream();
            }
            memory.Seek(0);
            var image = new BitmapImage();
            await image.SetSourceAsync(memory);
            var detail = new StackPanel { Spacing = 14 };
            detail.Children.Add(
                new TextBlock
                {
                    Text = UiText.Get("win_qr_instruction"),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
            detail.Children.Add(
                new Border
                {
                    Background = new SolidColorBrush(Microsoft.UI.Colors.White),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(12),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = new Image
                    {
                        Source = image,
                        Width = 260,
                        Height = 260,
                    },
                }
            );
            detail.Children.Add(
                new TextBlock
                {
                    Text = UiText.Format("win_code", invite.Code),
                    FontSize = 24,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    IsTextSelectionEnabled = true,
                }
            );
            var dialog = new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = UiText.Format("win_pair_title", device.Name),
                Content = detail,
                CloseButtonText = UiText.Get("win_close"),
            };
            var confirmedHandled = false;
            void OnConfirmed(PairedPhone phone)
            {
                if (phone.Udid != device.Udid || confirmedHandled)
                    return;
                confirmedHandled = true;
                DispatcherQueue.TryEnqueue(() =>
                {
                    dialog.Hide();
                    UsbResultBar.Title = UiText.Get("win_connected");
                    UsbResultBar.Message = UiText.Format("win_pair_confirmed", phone.Name);
                    UsbResultBar.Severity = InfoBarSeverity.Success;
                    UsbResultBar.IsOpen = true;
                    Render();
                    PairedCard.StartBringIntoView();
                });
            }
            _runtime.PairingConfirmed += OnConfirmed;
            ContentDialogResult? presented;
            try
            {
                presented = await DialogCoordinator.ShowAsync(dialog);
            }
            finally
            {
                _runtime.PairingConfirmed -= OnConfirmed;
            }
            if (presented is null)
                ShowInlineError(UiText.Get("win_pair_failed"), UiText.Get("win_setup_failed"));
        }
        catch (Exception error)
        {
            await ShowMessageAsync(UiText.Get("win_pair_failed"), error.Message);
        }
        finally
        {
            PairButton.IsEnabled = true;
        }
    }

    private async Task ShowMessageAsync(string title, string message)
    {
        var presented = await DialogCoordinator.ShowAsync(
            new ContentDialog
            {
                XamlRoot = XamlRoot,
                Title = title,
                Content = message,
                CloseButtonText = UiText.Get("win_close"),
            }
        );
        if (presented is null)
            ShowInlineError(title, message);
    }

    private void ShowInlineError(string title, string message)
    {
        UsbResultBar.Title = title;
        UsbResultBar.Message = message;
        UsbResultBar.Severity = InfoBarSeverity.Error;
        UsbResultBar.IsOpen = true;
    }

    private void SaveManualAddressClicked(object sender, RoutedEventArgs args)
    {
        var index = PairedList.SelectedIndex;
        var phones = _runtime.GetPhonesSnapshot();
        if (index < 0 || index >= phones.Length)
            return;
        try
        {
            _runtime.SetManualAddress(phones[index], ManualAddressBox.Text);
        }
        catch (Exception error)
        {
            _ = ShowMessageAsync(UiText.Get("win_manual_device_ip"), error.Message);
        }
    }

    private void ClearManualAddressClicked(object sender, RoutedEventArgs args)
    {
        var index = PairedList.SelectedIndex;
        var phones = _runtime.GetPhonesSnapshot();
        if (index < 0 || index >= phones.Length)
            return;
        try
        {
            _runtime.SetManualAddress(phones[index], null);
            ManualAddressBox.Text = "";
        }
        catch (Exception error)
        {
            _ = ShowMessageAsync(UiText.Get("win_manual_device_ip"), error.Message);
        }
    }
}
