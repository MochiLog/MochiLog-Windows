using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using MochiLog_Windows.Services;

namespace MochiLog_Windows.Pages;

public sealed partial class LiveBatteryPage : Page
{
    private static readonly FontFamily MonoFont = new("Cascadia Mono, Consolas");
    private readonly CompanionRuntime _runtime = CompanionRuntime.Shared;
    private readonly HashSet<Guid> _liveDetailsExpanded = [];
    private readonly HashSet<(Guid Device, string Group)> _liveGroupsExpanded = [];
    private bool _loaded;
    private int _renderQueued;
    private string? _lastRenderSignature;

    private static Brush? TryThemeBrush(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Brush brush
            ? brush
            : null;

    private static Style? TryThemeStyle(string key) =>
        Application.Current.Resources.TryGetValue(key, out var value) && value is Style style
            ? style
            : null;

    public LiveBatteryPage()
    {
        InitializeComponent();
        LiveBatteryTitle.Text = UiText.Get("live_title");
        LiveBatteryNote.Text = UiText.Get("live_note") + "\n" + UiText.Get("live_network_note");
        LiveBatteryReceive.Content = UiText.Get("live_receive");
        LiveBatterySend.Content = UiText.Get("live_send");
        ActualThemeChanged += (_, _) =>
        {
            _lastRenderSignature = null;
            if (_loaded)
                RenderLiveBattery();
        };
        Loaded += (_, _) =>
        {
            _loaded = true;
            _runtime.Changed += RuntimeChanged;
            _lastRenderSignature = null;
            RenderLiveBattery();
            _runtime.WatchBattery(true);
        };
        Unloaded += (_, _) =>
        {
            _loaded = false;
            _runtime.WatchBattery(false);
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
                    RenderLiveBattery();
            })
        )
            Interlocked.Exchange(ref _renderQueued, 0);
    }

    private async void LiveBatteryReceiveClicked(object sender, RoutedEventArgs args) =>
        await _runtime.RefreshAllBatteryAsync();

    private async void LiveBatterySendClicked(object sender, RoutedEventArgs args) =>
        await _runtime.SendBatteryNowAsync();

    private string BuildRenderSignature(PairedPhone[] phones)
    {
        var sb = new System.Text.StringBuilder(phones.Length * 96);
        foreach (var phone in phones)
        {
            _runtime.LiveBatterySnapshots.TryGetValue(phone.PhysicalDeviceId, out var snapshot);
            var failed = _runtime.LiveBatteryFailures.ContainsKey(phone.PhysicalDeviceId);
            sb.Append(phone.PhysicalDeviceId)
                .Append('|')
                .Append(phone.Name)
                .Append('|')
                .Append(phone.Model)
                .Append('|')
                .Append(snapshot?.Revision)
                .Append('|')
                .Append(snapshot?.DetailsRevision)
                .Append('|')
                .Append(snapshot?.AcquiredAt.UtcTicks)
                .Append('|')
                .Append(failed)
                .Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>詳細 Expander 展開時にのみ詳細フィールド行を構築して初期描画コストを抑える。</summary>
    private UIElement BuildDetailsContent(Guid deviceId, LiveBatterySnapshot snapshot)
    {
        var secondaryBrush = TryThemeBrush("TextFillColorSecondaryBrush");
        var details = new StackPanel { Spacing = 12 };
        var note = new TextBlock
        {
            Text = UiText.Get("live_details_note"),
            TextWrapping = TextWrapping.Wrap,
        };
        if (secondaryBrush is not null)
            note.Foreground = secondaryBrush;
        details.Children.Add(note);
        var fields = BatteryPresentation.Details(
            snapshot.Values,
            snapshot.Charging,
            snapshot.Fields
        );
        if (snapshot.Fields.Length == 0)
            details.Children.Add(
                new TextBlock
                {
                    Text = UiText.Get("live_details_missing"),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        if (snapshot.Fields.Length > 0 && fields.Length == 0)
            details.Children.Add(
                new TextBlock
                {
                    Text = UiText.Get("live_details_empty"),
                    TextWrapping = TextWrapping.Wrap,
                }
            );
        foreach (
            var group in fields.GroupBy(f => f.Group).OrderBy(g => g.Key, StringComparer.Ordinal)
        )
        {
            var rows = new StackPanel { Spacing = 10 };
            foreach (var field in group)
            {
                var row = new Grid { ColumnSpacing = 16 };
                row.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                );
                row.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
                );
                row.Children.Add(
                    new TextBlock
                    {
                        Text = field.Label,
                        TextWrapping = TextWrapping.Wrap,
                        IsTextSelectionEnabled = true,
                    }
                );
                var value = new TextBlock
                {
                    Text =
                        field.Kind == "boolean"
                            ? UiText.Get(field.Value == "true" ? "live_true" : "live_false")
                            : (field.Kind == "data" ? "Base64 · " : "") + field.Value,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontFamily = MonoFont,
                };
                Grid.SetColumn(value, 1);
                row.Children.Add(value);
                rows.Children.Add(row);
            }
            var groupKey = (deviceId, group.Key);
            var groupExpander = new Expander
            {
                Header =
                    (group.Key.Length == 0 ? UiText.Get("live_details_general") : group.Key)
                    + " · "
                    + group.Count(),
                Content = rows,
                IsExpanded = _liveGroupsExpanded.Contains(groupKey),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
            };
            groupExpander.Expanding += (_, _) => _liveGroupsExpanded.Add(groupKey);
            groupExpander.Collapsed += (_, _) => _liveGroupsExpanded.Remove(groupKey);
            details.Children.Add(groupExpander);
        }
        return details;
    }

    private void RenderLiveBattery()
    {
        var phones = _runtime.State.Phones.ToArray();
        var busy = !_runtime.LiveBatteryBusy.IsEmpty;
        LiveBatteryReceive.IsEnabled = !busy && phones.Length > 0;
        LiveBatterySend.IsEnabled = LiveBatteryReceive.IsEnabled;
        LiveBatteryProgress.IsActive = busy;
        LiveBatteryProgress.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;

        var signature = BuildRenderSignature(phones);
        if (_lastRenderSignature == signature)
            return;
        _lastRenderSignature = signature;

        var cardStyle = TryThemeStyle("CompanionCardStyle");
        var insetStyle = TryThemeStyle("CompanionInsetSurfaceStyle");
        var secondaryBrush = TryThemeBrush("TextFillColorSecondaryBrush");
        var warningBrush =
            TryThemeBrush("CompanionWarningAccentBrush")
            ?? new SolidColorBrush(Microsoft.UI.Colors.Orange);
        var infoBadgeBrush = TryThemeBrush("CompanionInfoBadgeBackground");
        var infoAccentBrush = TryThemeBrush("CompanionInfoAccentBrush");

        LiveBatteryCards.Children.Clear();
        if (phones.Length == 0)
        {
            var emptyText = new TextBlock
            {
                Text = UiText.Get("mt_nav_no_devices"),
                TextWrapping = TextWrapping.Wrap,
            };
            if (secondaryBrush is not null)
                emptyText.Foreground = secondaryBrush;
            var emptyCard = new Border { Child = emptyText, Padding = new Thickness(20) };
            if (insetStyle is not null)
                emptyCard.Style = insetStyle;
            LiveBatteryCards.Children.Add(emptyCard);
            return;
        }
        foreach (var phone in phones)
        {
            _runtime.LiveBatterySnapshots.TryGetValue(phone.PhysicalDeviceId, out var snapshot);
            var panel = new StackPanel { Spacing = 14 };
            var header = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 12,
            };
            var iconBadge = new Border
            {
                Width = 36,
                Height = 36,
                CornerRadius = new CornerRadius(10),
                Child = new FontIcon
                {
                    Glyph = phone.Model.StartsWith("iPad", StringComparison.OrdinalIgnoreCase)
                        ? "\uE70A"
                        : "\uE8EA",
                    FontSize = 18,
                    Foreground = infoAccentBrush,
                },
            };
            if (infoBadgeBrush is not null)
                iconBadge.Background = infoBadgeBrush;
            header.Children.Add(iconBadge);
            var titleStack = new StackPanel
            {
                Spacing = 2,
                VerticalAlignment = VerticalAlignment.Center,
            };
            titleStack.Children.Add(
                new TextBlock
                {
                    Text = phone.Name,
                    FontSize = 17,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                }
            );
            var modelBlock = new TextBlock { Text = phone.Model, FontSize = 12 };
            if (secondaryBrush is not null)
                modelBlock.Foreground = secondaryBrush;
            titleStack.Children.Add(modelBlock);
            header.Children.Add(titleStack);
            panel.Children.Add(header);

            var table = new Grid { ColumnSpacing = 24, RowSpacing = 10 };
            table.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            );
            table.ColumnDefinitions.Add(
                new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) }
            );
            var summary = BatteryPresentation.Summary(
                snapshot?.Values ?? new(),
                snapshot?.Charging,
                snapshot?.Fields ?? []
            );
            void AddRow(int index, string label, string value, bool heading = false)
            {
                table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var left = new TextBlock
                {
                    Text = label,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = heading ? 12 : 14,
                };
                var right = new TextBlock
                {
                    Text = value,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = !heading,
                    FontSize = heading ? 12 : 14,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                };
                if (heading && secondaryBrush is not null)
                {
                    left.Foreground = secondaryBrush;
                    right.Foreground = secondaryBrush;
                }
                Grid.SetRow(left, index);
                Grid.SetRow(right, index);
                Grid.SetColumn(right, 1);
                table.Children.Add(left);
                table.Children.Add(right);
            }
            AddRow(0, UiText.Get("live_field"), UiText.Get("live_value"), true);
            for (var index = 0; index < summary.Length; index++)
                AddRow(
                    index + 1,
                    UiText.Get("live_" + summary[index].Key),
                    summary[index].Display(UiText.Get)
                );
            panel.Children.Add(table);
            if (snapshot is not null)
            {
                var acquiredText = new TextBlock
                {
                    Text =
                        UiText.Get("live_last")
                        + " · "
                        + snapshot.AcquiredAt.ToLocalTime().ToString("G"),
                    FontSize = 12,
                };
                if (secondaryBrush is not null)
                    acquiredText.Foreground = secondaryBrush;
                panel.Children.Add(acquiredText);

                var deviceId = phone.PhysicalDeviceId;
                var capturedSnapshot = snapshot;
                var isExpanded = _liveDetailsExpanded.Contains(deviceId);
                var detailExpander = new Expander
                {
                    Header = UiText.Get("live_details"),
                    Content = isExpanded ? BuildDetailsContent(deviceId, capturedSnapshot) : null,
                    IsExpanded = isExpanded,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                };
                detailExpander.Expanding += (sender, _) =>
                {
                    _liveDetailsExpanded.Add(deviceId);
                    if (sender.Content is null)
                        sender.Content = BuildDetailsContent(deviceId, capturedSnapshot);
                };
                detailExpander.Collapsed += (_, _) => _liveDetailsExpanded.Remove(deviceId);
                panel.Children.Add(detailExpander);
            }
            if (_runtime.LiveBatteryFailures.ContainsKey(phone.PhysicalDeviceId))
                panel.Children.Add(
                    new TextBlock
                    {
                        Text = UiText.Get("live_unavailable"),
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = warningBrush,
                    }
                );
            var card = new Border { Child = panel };
            if (cardStyle is not null)
                card.Style = cardStyle;
            else
            {
                card.Padding = new Thickness(20);
                card.CornerRadius = new CornerRadius(16);
                card.Background = TryThemeBrush("CardBackgroundFillColorDefaultBrush");
                card.BorderBrush = TryThemeBrush("CardStrokeColorDefaultBrush");
                card.BorderThickness = new Thickness(1);
            }
            LiveBatteryCards.Children.Add(card);
        }
    }
}
