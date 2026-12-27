using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace ClaudeUsageWidgetProvider;

public partial class AccountPanel : UserControl
{
    private static readonly string[] SpinnerFrames = ["|", "/", "—", "\\"];
    private int _spinnerFrame;
    private bool _isLoading;
    private readonly ServiceType _service;

    private readonly List<(ProgressBar Bar, TextBlock PctText, TextBlock TimeText, Grid Container)> _bars = [];
    private readonly List<TextBlock> _quotaStatusTexts = [];

    // Vlastní layout pro Claude/Codex: jeden řádek na okno (5h + týden) — čínský popisek,
    // odpočet a absolutní čas resetu, plus řádek "naposledy aktualizováno".
    private readonly List<(DateTimeOffset Reset, TextBlock TimeText)> _windowRows = [];
    // RateLimitEntry is mutable, so compare displayed values rather than object identity.
    private (string Label, double Used, DateTimeOffset Reset, DateTimeOffset? CachedAt, bool Hidden)[]? _renderedLimits;
    private TextBlock? _refreshText;
    private UsageData? _lastData;
    private DateTimeOffset _lastRefresh;

    internal AccountPanel(ServiceType service)
    {
        InitializeComponent();
        _service = service;
        Width = SettingsStore.DefaultTileWidth;
        ServiceIcon.Source = CreateServiceLogo(service);
        ServiceName.Text = SettingsStore.ServiceDisplayName(service);
    }

    // Frozen images can be shared by the expanded and taskbar views across dispatchers.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<ServiceType, ImageSource> Logos = new();

    internal static ImageSource CreateServiceLogo(ServiceType service) =>
        Logos.GetOrAdd(service, static key => LoadServiceLogo(key));

    private static ImageSource LoadServiceLogo(ServiceType service) =>
        service switch
        {
            ServiceType.Claude => MakeVectorLogo(ClaudeLogoPath, Color.FromRgb(0xD9, 0x77, 0x57))
                                  ?? LoadPng("claude-logo.png"),
            ServiceType.Codex => MakeVectorLogo(OpenAiLogoPath, Colors.White)
                                  ?? LoadPng("codex-logo.png"),
            ServiceType.Kimi => LoadPng("kimi-logo.png"),
            ServiceType.Toggl => LoadPng("toggl-logo.png"),
            ServiceType.Jira => LoadPng("jira-logo.png"),
            ServiceType.Grok => LoadPng("grok-logo.png"),
            ServiceType.Antigravity => LoadPng("antigravity-logo.png"),
            _ => MakeVectorLogo(ClaudeLogoPath, Color.FromRgb(0xD9, 0x77, 0x57)) ?? LoadPng("claude-logo.png")
        };

    private static ImageSource LoadPng(string file)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.UriSource = new Uri($"pack://application:,,,/ClaudeUsageWidget;component/Assets/{file}");
        image.EndInit();
        image.Freeze();
        return image;
    }

    // Oficiální značky (simple-icons, viewBox 0 0 24 24) — vektorové, ostré v jakémkoli DPI.
    private const string ClaudeLogoPath =
        "m4.7144 15.9555 4.7174-2.6471.079-.2307-.079-.1275h-.2307l-.7893-.0486-2.6956-.0729-2.3375-.0971-2.2646-.1214-.5707-.1215-.5343-.7042.0546-.3522.4797-.3218.686.0608 1.5179.1032 2.2767.1578 1.6514.0972 2.4468.255h.3886l.0546-.1579-.1336-.0971-.1032-.0972L6.973 9.8356l-2.55-1.6879-1.3356-.9714-.7225-.4918-.3643-.4614-.1578-1.0078.6557-.7225.8803.0607.2246.0607.8925.686 1.9064 1.4754 2.4893 1.8336.3643.3035.1457-.1032.0182-.0728-.164-.2733-1.3539-2.4467-1.445-2.4893-.6435-1.032-.17-.6194c-.0607-.255-.1032-.4674-.1032-.7285L6.287.1335 6.6997 0l.9957.1336.419.3642.6192 1.4147 1.0018 2.2282 1.5543 3.0296.4553.8985.2429.8318.091.255h.1579v-.1457l.1275-1.706.2368-2.0947.2307-2.6957.0789-.7589.3764-.9107.7468-.4918.5828.2793.4797.686-.0668.4433-.2853 1.8517-.5586 2.9021-.3643 1.9429h.2125l.2429-.2429.9835-1.3053 1.6514-2.0643.7286-.8196.85-.9046.5464-.4311h1.0321l.759 1.1293-.34 1.1657-1.0625 1.3478-.8804 1.1414-1.2628 1.7-.7893 1.36.0729.1093.1882-.0183 2.8535-.607 1.5421-.2794 1.8396-.3157.8318.3886.091.3946-.3278.8075-1.967.4857-2.3072.4614-3.4364.8136-.0425.0304.0486.0607 1.5482.1457.6618.0364h1.621l3.0175.2247.7892.522.4736.6376-.079.4857-1.2142.6193-1.6393-.3886-3.825-.9107-1.3113-.3279h-.1822v.1093l1.0929 1.0686 2.0035 1.8092 2.5075 2.3314.1275.5768-.3218.4554-.34-.0486-2.2039-1.6575-.85-.7468-1.9246-1.621h-.1275v.17l.4432.6496 2.3436 3.5214.1214 1.0807-.17.3521-.6071.2125-.6679-.1214-1.3721-1.9246L14.38 17.959l-1.1414-1.9428-.1397.079-.674 7.2552-.3156.3703-.7286.2793-.6071-.4614-.3218-.7468.3218-1.4753.3886-1.9246.3157-1.53.2853-1.9004.17-.6314-.0121-.0425-.1397.0182-1.4328 1.9672-2.1796 2.9446-1.7243 1.8456-.4128.164-.7164-.3704.0667-.6618.4008-.5889 2.386-3.0357 1.4389-1.882.929-1.0868-.0062-.1579h-.0546l-6.3385 4.1164-1.1293.1457-.4857-.4554.0608-.7467.2307-.2429 1.9064-1.3114Z";
    private const string OpenAiLogoPath =
        "M22.2819 9.8211a5.9847 5.9847 0 0 0-.5157-4.9108 6.0462 6.0462 0 0 0-6.5098-2.9A6.0651 6.0651 0 0 0 4.9807 4.1818a5.9847 5.9847 0 0 0-3.9977 2.9 6.0462 6.0462 0 0 0 .7427 7.0966 5.98 5.98 0 0 0 .511 4.9107 6.051 6.051 0 0 0 6.5146 2.9001A5.9847 5.9847 0 0 0 13.2599 24a6.0557 6.0557 0 0 0 5.7718-4.2058 5.9894 5.9894 0 0 0 3.9977-2.9001 6.0557 6.0557 0 0 0-.7475-7.0729zm-9.022 12.6081a4.4755 4.4755 0 0 1-2.8764-1.0408l.1419-.0804 4.7783-2.7582a.7948.7948 0 0 0 .3927-.6813v-6.7369l2.02 1.1686a.071.071 0 0 1 .038.052v5.5826a4.504 4.504 0 0 1-4.4945 4.4944zm-9.6607-4.1254a4.4708 4.4708 0 0 1-.5346-3.0137l.142.0852 4.783 2.7582a.7712.7712 0 0 0 .7806 0l5.8428-3.3685v2.3324a.0804.0804 0 0 1-.0332.0615L9.74 19.9502a4.4992 4.4992 0 0 1-6.1408-1.6464zM2.3408 7.8956a4.485 4.485 0 0 1 2.3655-1.9728V11.6a.7664.7664 0 0 0 .3879.6765l5.8144 3.3543-2.0201 1.1685a.0757.0757 0 0 1-.071 0l-4.8303-2.7865A4.504 4.504 0 0 1 2.3408 7.872zm16.5963 3.8558L13.1038 8.364 15.1192 7.2a.0757.0757 0 0 1 .071 0l4.8303 2.7913a4.4944 4.4944 0 0 1-.6765 8.1042v-5.6772a.79.79 0 0 0-.407-.667zm2.0107-3.0231l-.142-.0852-4.7735-2.7818a.7759.7759 0 0 0-.7854 0L9.409 9.2297V6.8974a.0662.0662 0 0 1 .0284-.0615l4.8303-2.7866a4.4992 4.4992 0 0 1 6.6802 4.66zM8.3065 12.863l-2.02-1.1638a.0804.0804 0 0 1-.038-.0567V6.0742a4.4992 4.4992 0 0 1 7.3757-3.4537l-.142.0805L8.704 5.459a.7948.7948 0 0 0-.3927.6813zm1.0976-2.3654l2.602-1.4998 2.6069 1.4998v2.9994l-2.5974 1.4997-2.6067-1.4997Z";

    private static ImageSource? MakeVectorLogo(string pathData, Color color)
    {
        try
        {
            var geometry = Geometry.Parse(pathData);
            var drawing = new GeometryDrawing(new SolidColorBrush(color), null, geometry);
            var image = new DrawingImage(drawing);
            image.Freeze();
            return image;
        }
        catch
        {
            return null;
        }
    }

    public void SetTileWidth(double width)
    {
        Width = width;
        // Text scaling is handled by Viewbox wrappers around each TextBlock
        // (see WrapInShrinkingViewbox). The viewbox shrinks text only when it would
        // overflow the available space, so we don't need to recompute anything here.
    }

    /// <summary>
    /// Wraps a TextBlock so it renders at its natural FontSize but visually shrinks
    /// (never grows) when its parent doesn't have enough horizontal room.
    /// </summary>
    private static Viewbox WrapInShrinkingViewbox(TextBlock text, HorizontalAlignment align = HorizontalAlignment.Center)
    {
        return new Viewbox
        {
            Stretch = Stretch.Uniform,
            StretchDirection = StretchDirection.DownOnly,
            HorizontalAlignment = align,
            VerticalAlignment = VerticalAlignment.Center,
            Child = text
        };
    }

    public void UpdateBars(UsageData data)
    {
        _isLoading = false;
        _lastData = data;
        data.ObservedAt ??= DateTimeOffset.UtcNow;
        _lastRefresh = data.ObservedAt.Value.ToLocalTime();
        LastUpdatedText.Text = $"{Ui.Pick("更新", "Updated")} {_lastRefresh:HH:mm}";
        LastUpdatedText.ToolTip = null;
        if (CanReuseCards(data.Limits))
        {
            RefreshText(data);
            return;
        }
        RenderWindows(data);
        _renderedLimits = data.Limits.Select(l =>
            (l.Label, l.Utilization, l.ResetsAt, l.CachedAt, SettingsStore.Instance.IsLimitHidden(l.Label))).ToArray();
    }

    internal void RefreshLanguage(string? error)
    {
        _renderedLimits = null;
        if (_isLoading) ShowLoadingState();
        else if (error != null) ShowErrorState(error);
        else if (_lastData != null) UpdateBars(_lastData);
    }

    private bool CanReuseCards(List<RateLimitEntry> limits)
    {
        if (_renderedLimits == null || _renderedLimits.Length != limits.Count) return false;
        for (int i = 0; i < limits.Count; i++)
        {
            var limit = limits[i];
            if (_renderedLimits[i] != (limit.Label, limit.Utilization, limit.ResetsAt, limit.CachedAt,
                SettingsStore.Instance.IsLimitHidden(limit.Label))) return false;
        }
        return true;
    }

    internal const double MinimumUsageCardWidth = 232;

    internal static double EffectiveTileWidth(ServiceType service, double configuredWidth)
    {
        if (service == ServiceType.Antigravity)
            return Math.Max(MinimumUsageCardWidth * 2, configuredWidth);
        return service is ServiceType.Claude or ServiceType.Codex or ServiceType.Kimi or ServiceType.Grok
            ? Math.Max(MinimumUsageCardWidth, configuredWidth)
            : configuredWidth;
    }

    /// <summary>
    /// Vykreslí pro Claude/Codex jen 5h a týdenní okno: čínský popisek + odpočet + absolutní čas,
    /// plus malý řádek "naposledy aktualizováno". Ostatní limity (review, per-model) se skryjí.
    /// </summary>
    private static readonly Color LabelColor = Color.FromRgb(0xB5, 0xB7, 0xBC);
    private static readonly Color CountdownColor = Color.FromRgb(0xA4, 0xA6, 0xAC);

    private const double QuotaUsageFontSize = 14;
    private const double QuotaTrackHeight = 4;
    private const double QuotaVerticalPadding = 2;
    private const double QuotaCountdownRowHeight = 12;

    private void RenderWindows(UsageData data)
    {
        _bars.Clear();
        _quotaStatusTexts.Clear();
        _windowRows.Clear();
        _refreshText = LastUpdatedText;
        BarsPanel.RowDefinitions.Clear();
        BarsPanel.ColumnDefinitions.Clear();
        BarsPanel.Children.Clear();

        var layout = QuotaCardLayout.Create(data.Limits, _service).ForDisplay(SettingsStore.Instance.HiddenLimits);
        if (layout.CustomSlots is { Count: 0 })
        {
            BarsPanel.Children.Add(new TextBlock
            {
                Text = Ui.Pick("额度已隐藏", "Quotas hidden"),
                Foreground = Brushes.LightGray,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            });
            return;
        }
        if (_service == ServiceType.Antigravity || layout.CustomSlots != null)
        {
            for (var index = 0; index < layout.DisplaySlots.Count; index++)
            {
                BarsPanel.ColumnDefinitions.Add(
                    new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                var card = CreateQuotaCard(layout.DisplaySlots[index]);
                Grid.SetColumn(card, index);
                BarsPanel.Children.Add(card);
            }
            return;
        }

        BarsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (layout.ShowFiveHour)
        {
            BarsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var fiveHourCard = CreateQuotaCard(layout.FiveHour);
            Grid.SetColumn(fiveHourCard, 0);
            BarsPanel.Children.Add(fiveHourCard);
        }

        var weeklyCard = CreateQuotaCard(layout.Weekly);
        Grid.SetColumn(weeklyCard, layout.ShowFiveHour ? 1 : 0);
        BarsPanel.Children.Add(weeklyCard);
    }

    private Border CreateQuotaCard(QuotaCardSlot slot, string? statusText = null, string? errorMessage = null)
    {
        var card = new Border
        {
            Margin = new Thickness(3, 0, 3, 0),
            Padding = new Thickness(8, QuotaVerticalPadding, 8, QuotaVerticalPadding),
            Background = new SolidColorBrush(Color.FromArgb(0x70, 0x24, 0x25, 0x29)),
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8)
        };

        var content = new Grid();
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(13) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(20) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
        content.RowDefinitions.Add(new RowDefinition { Height = new GridLength(QuotaCountdownRowHeight) });

        var title = new TextBlock
        {
            Text = slot.Limit?.CachedAt != null ? Ui.Pick("旧 · ", "Cached · ") + slot.Title : slot.Title,
            Foreground = new SolidColorBrush(LabelColor),
            FontSize = 9,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top
        };
        content.Children.Add(title);

        var limit = slot.Limit;
        var isEmpty = limit == null && statusText == null;
        var displayText = statusText ?? (limit == null
            ? Ui.Pick("暂无数据", "No data")
            : UsageFormat.FormatCompactPercent(limit.Utilization));
        var value = new TextBlock
        {
            Text = displayText,
            Foreground = errorMessage != null
                ? new SolidColorBrush(Color.FromRgb(0xFF, 0x5C, 0x5C))
                : limit == null
                    ? new SolidColorBrush(Color.FromRgb(0x84, 0x8B, 0x9D))
                    : new SolidColorBrush(UsageFormat.UtilizationColor(limit.Utilization)),
            FontSize = isEmpty ? 9 : QuotaUsageFontSize,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = limit == null
                ? HorizontalAlignment.Center
                : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetRow(value, 1);
        if (limit == null)
            Grid.SetRowSpan(value, 3);
        content.Children.Add(value);
        if (statusText != null && errorMessage == null)
            _quotaStatusTexts.Add(value);

        if (limit != null)
        {
            var track = new ProgressBar
            {
                Minimum = 0,
                Maximum = 100,
                Value = limit.Utilization,
                Height = QuotaTrackHeight,
                VerticalAlignment = VerticalAlignment.Center
            };
            track.Template = CreateBarTemplate();
            SetBarColor(GetBarIndicator(track), limit.Utilization);
            Grid.SetRow(track, 2);
            content.Children.Add(track);

            var countdown = new TextBlock
            {
                Text = limit.ResetUnknown ? UsageFormat.UnknownReset : UsageFormat.FormatCountdownZh(limit.ResetsAt),
                Foreground = new SolidColorBrush(CountdownColor),
                FontSize = 9,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Bottom
            };
            Grid.SetRow(countdown, 3);
            content.Children.Add(countdown);
            if (limit.CachedAt is { } cachedAt)
            {
                countdown.Text = $"{Ui.Pick("上次", "Last")} {cachedAt.ToLocalTime():HH:mm}";
                countdown.Foreground = Brushes.Orange;
            }
            else if (!limit.ResetUnknown) _windowRows.Add((limit.ResetsAt, countdown));
        }

        if (!string.IsNullOrEmpty(errorMessage))
        {
            card.ToolTip = errorMessage;
            card.Tag = errorMessage;
            card.ContextMenu = CreateCopyErrorMenu(errorMessage);
        }

        card.Child = content;
        return card;
    }

    private TextBlock? _togglLine1;
    private TextBlock? _togglLine2;
    private ProgressBar? _togglBar;
    private TextBlock? _togglBarOverlay;
    private TextBlock? _jiraLine1;
    private TextBlock? _jiraLine2;

    public void UpdateTogglBars(TogglUsageData data)
    {
        _isLoading = false;
        SetUpdatedNow();
        _bars.Clear();
        BarsPanel.RowDefinitions.Clear();
        BarsPanel.ColumnDefinitions.Clear();
        BarsPanel.Children.Clear();

        // Row layout: month bar | spacer | today bar | "Nd left" line
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });   // month bar
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Pixel) });
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });   // today bar
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });   // line2

        // Build bar
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0 };
        bar.Template = CreateBarTemplate();
        double pct = data.TargetCzk > 0
            ? Math.Min(100.0, data.EarnedCzk / data.TargetCzk * 100.0)
            : 0.0;
        bar.Value = pct;

        bool incognito = SettingsStore.Instance.IncognitoMode;
        string barOverlayText;
        if (incognito)
            barOverlayText = data.TargetCzk > 0 ? $"{pct:0}%" : "•••";
        else
            barOverlayText = data.TargetCzk > 0
                ? $"{pct:0}%  {FormatCzk(data.EarnedCzk)} / {FormatCzk(data.TargetCzk)}"
                : $"{FormatCzk(data.EarnedCzk)}  (no target)";
        var barOverlay = new TextBlock
        {
            Text = barOverlayText,
            Foreground = Brushes.White,
            FontSize = 9
        };

        var barContainer = new Grid();
        barContainer.Children.Add(bar);
        barContainer.Children.Add(WrapInShrinkingViewbox(barOverlay));
        Grid.SetRow(barContainer, 0);
        BarsPanel.Children.Add(barContainer);
        _togglBar = bar;
        _togglBarOverlay = barOverlay;
        SetTogglBarColor(GetBarIndicator(bar), data.EarnedCzk, data.TargetCzk);

        // Compute pace info (same formula as PopupWindow)
        var now = DateTimeOffset.Now;
        int wdTotal = Pace.CountWorkingDays(data.MonthStart, data.MonthResetsAt.AddDays(-1));
        int wdRemainingDisplay = (int)Math.Ceiling(Pace.WorkingDaysRemainingFractional(now, data.MonthResetsAt));
        double wdRemainingFractional = Pace.WorkingDaysRemainingFractional(now, data.MonthResetsAt);
        double remaining = Math.Max(0, data.TargetCzk - data.EarnedCzk);
        double impliedRate = (wdTotal > 0 && data.TargetCzk > 0) ? data.TargetCzk / (wdTotal * 8.0) : 0;
        double reqHoursPerDay = (impliedRate > 0 && wdRemainingFractional > 0) ? remaining / (impliedRate * wdRemainingFractional) : 0;

        // Today's progress bar — actual hours worked today vs the ideal hours/day computed above.
        double todayHours = 0;
        var todayDateLocal = DateTimeOffset.Now.Date;
        foreach (var day in data.DailyBreakdown)
            if (day.Date.Date == todayDateLocal) { todayHours = day.Hours; break; }
        double todayTarget = reqHoursPerDay > 0 ? reqHoursPerDay : 8.0;
        double todayPct = todayTarget > 0 ? Math.Min(100.0, todayHours / todayTarget * 100.0) : 0;

        // Special states override the bar text
        string todayText;
        if (data.TargetCzk <= 0)
            todayText = $"Today: {todayHours:0.#}h  (no monthly target)";
        else if (remaining <= 0)
            todayText = $"✓ Target reached · {todayHours:0.#}h today";
        else if (wdRemainingFractional <= 0)
            todayText = $"Month over · {todayHours:0.#}h today";
        else
            todayText = $"Today: {todayHours:0.#}h / {todayTarget:0.#}h";

        var todayBar = new ProgressBar { Minimum = 0, Maximum = 100, Value = todayPct };
        todayBar.Template = CreateBarTemplate();
        var todayOverlay = new TextBlock
        {
            Text = todayText,
            Foreground = Brushes.White,
            FontSize = 9
        };
        var todayContainer = new Grid();
        todayContainer.Children.Add(todayBar);
        todayContainer.Children.Add(WrapInShrinkingViewbox(todayOverlay));
        Grid.SetRow(todayContainer, 2);
        BarsPanel.Children.Add(todayContainer);
        SetTodayBarColor(GetBarIndicator(todayBar), todayHours, todayTarget);
        _togglLine1 = todayOverlay; // keep reference for spinner/error handlers

        string line2;
        if (wdRemainingFractional > 0 && remaining > 0 && data.TargetCzk > 0)
        {
            double perDay = remaining / wdRemainingFractional;
            line2 = incognito
                ? $"{wdRemainingDisplay}d left"
                : $"{wdRemainingDisplay}d left · {FormatCzk(perDay)}/day";
        }
        else
        {
            line2 = $"{data.HoursWorked:0.#}h worked this month";
        }

        var line2Block = new TextBlock
        {
            Text = line2,
            Foreground = new SolidColorBrush(Color.FromRgb(0x99, 0x99, 0x99)),
            FontSize = 9
        };
        var line2Vb = WrapInShrinkingViewbox(line2Block);
        Grid.SetRow(line2Vb, 3);
        BarsPanel.Children.Add(line2Vb);
        _togglLine2 = line2Block;
    }

    private static void SetTodayBarColor(Border? indicator, double hours, double target)
    {
        if (indicator == null) return;
        string color;
        if (target <= 0) color = "#888888";
        else if (hours >= target) color = "#2196F3";       // blue — daily goal met
        else if (hours >= target * 0.5) color = "#4CAF50"; // green — past halfway
        else color = "#FF9800";                            // orange — early in day
        indicator.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }

    public void UpdateJiraBars(JiraUsageData data)
    {
        _isLoading = false;
        SetUpdatedNow();
        _bars.Clear();
        BarsPanel.RowDefinitions.Clear();
        BarsPanel.ColumnDefinitions.Clear();
        BarsPanel.Children.Clear();

        // Layout: bar | spacer | line1 | line2
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(2, GridUnitType.Pixel) });
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Compute "my" stats for the progress bar
        int myTotal = data.MyByCategory.Values.Sum();
        int myDone = data.MyByCategory.TryGetValue("done", out var d) ? d : 0;
        double pct = myTotal > 0 ? Math.Min(100.0, myDone * 100.0 / myTotal) : 0;

        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = pct };
        bar.Template = CreateBarTemplate();

        var barOverlay = new TextBlock
        {
            Text = myTotal > 0
                ? $"{myDone}/{myTotal} done · {data.MyDoneStoryPoints:0.#}/{data.MyStoryPoints:0.#} SP"
                : "No assigned issues",
            Foreground = Brushes.White,
            FontSize = 9
        };

        var barContainer = new Grid();
        barContainer.Children.Add(bar);
        barContainer.Children.Add(WrapInShrinkingViewbox(barOverlay));
        Grid.SetRow(barContainer, 0);
        BarsPanel.Children.Add(barContainer);
        SetJiraBarColor(GetBarIndicator(bar), pct, myTotal);

        // Line 1: status breakdown
        int todo = data.MyByCategory.TryGetValue("new", out var n) ? n : 0;
        int inprog = data.MyByCategory.TryGetValue("indeterminate", out var i) ? i : 0;
        string line1 = myTotal > 0
            ? $"{todo} todo · {inprog} doing · {myDone} done"
            : $"Project: {data.ProjectKey}";
        var line1Block = new TextBlock
        {
            Text = line1,
            Foreground = new SolidColorBrush(Color.FromRgb(0xCC, 0xCC, 0xCC)),
            FontSize = 9
        };
        var jiraLine1Vb = WrapInShrinkingViewbox(line1Block);
        Grid.SetRow(jiraLine1Vb, 2);
        BarsPanel.Children.Add(jiraLine1Vb);
        _jiraLine1 = line1Block;

        // Line 2: ranking position
        string line2;
        Color line2Color;
        if (data.MyRank > 0 && data.DeveloperRanking.Count > 1)
        {
            line2 = $"#{data.MyRank} of {data.DeveloperRanking.Count}";
            line2Color = data.MyRank == 1
                ? Color.FromRgb(0xFF, 0xC1, 0x07)            // gold
                : data.MyRank <= data.DeveloperRanking.Count / 2
                    ? Color.FromRgb(0x4C, 0xAF, 0x50)        // top half: green
                    : Color.FromRgb(0xFF, 0x98, 0x00);       // bottom half: orange
        }
        else
        {
            line2 = data.Me?.DisplayName ?? "—";
            line2Color = Color.FromRgb(0x99, 0x99, 0x99);
        }
        var line2Block = new TextBlock
        {
            Text = line2,
            Foreground = new SolidColorBrush(line2Color),
            FontSize = 9
        };
        var jiraLine2Vb = WrapInShrinkingViewbox(line2Block);
        Grid.SetRow(jiraLine2Vb, 3);
        BarsPanel.Children.Add(jiraLine2Vb);
        _jiraLine2 = line2Block;
    }

    private static void SetJiraBarColor(Border? indicator, double pct, int total)
    {
        if (indicator == null) return;
        string color;
        if (total <= 0) color = "#888888";
        else if (pct >= 100) color = "#2196F3";          // blue — done
        else if (pct >= 50) color = "#4CAF50";           // green — making progress
        else color = "#FF9800";                          // orange — early
        indicator.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }

    private static string FormatCzk(double czk)
    {
        if (czk >= 1_000_000) return $"{czk / 1_000_000.0:0.#}M Kč";
        if (czk >= 10_000) return $"{czk / 1000.0:0}k Kč";
        if (czk >= 1000) return $"{czk / 1000.0:0.#}k Kč";
        return $"{czk:0} Kč";
    }

    private static void SetTogglBarColor(Border? indicator, double earned, double target)
    {
        if (indicator == null) return;
        // Toggl: green while building toward target, blue when target reached/exceeded
        string color;
        if (target <= 0) color = "#888888";
        else if (earned >= target) color = "#2196F3"; // blue — goal reached
        else color = "#4CAF50";                        // green — in progress
        indicator.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }

    /// <summary>Zahodí vlastní Claude/Codex layout (řádky oken + "naposledy"), aby na něj
    /// loading/error stav mohl postavit obecné bary z čistého stavu.</summary>
    private void ClearCustomWindows()
    {
        _renderedLimits = null;
        _windowRows.Clear();
        _quotaStatusTexts.Clear();
        _refreshText = null;
        _bars.Clear();
        BarsPanel.RowDefinitions.Clear();
        BarsPanel.ColumnDefinitions.Clear();
        BarsPanel.Children.Clear();
    }

    private bool IsQuotaService() =>
        _service is ServiceType.Claude or ServiceType.Codex or ServiceType.Kimi or ServiceType.Grok or ServiceType.Antigravity;

    private void RenderQuotaStatus(string text, string? errorMessage = null)
    {
        var layout = QuotaCardLayout.Create(_lastData?.Limits ?? [], _service, _lastData != null);
        BarsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (layout.ShowFiveHour)
        {
            BarsPanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var fiveHourCard = CreateQuotaCard(layout.FiveHour with { Limit = null }, text, errorMessage);
            Grid.SetColumn(fiveHourCard, 0);
            BarsPanel.Children.Add(fiveHourCard);
        }

        var weeklyCard = CreateQuotaCard(layout.Weekly with { Limit = null }, text, errorMessage);
        Grid.SetColumn(weeklyCard, layout.ShowFiveHour ? 1 : 0);
        BarsPanel.Children.Add(weeklyCard);
    }

    private void SetUpdatedNow()
    {
        _lastRefresh = DateTimeOffset.Now;
        LastUpdatedText.Text = $"{Ui.Pick("更新", "Updated")} {_lastRefresh:HH:mm}";
    }

    public void ShowLoadingState()
    {
        _isLoading = true;
        ClearCustomWindows();
        LastUpdatedText.Text = Ui.Pick("加载中", "Loading");
        if (IsQuotaService())
        {
            RenderQuotaStatus(SpinnerFrames[_spinnerFrame]);
            return;
        }

        EnsureBarCount(2);
        foreach (var (bar, pctText, timeText, container) in _bars)
        {
            bar.Value = 0;
            container.ToolTip = null;
            container.ContextMenu = null;
            pctText.Text = SpinnerFrames[_spinnerFrame];
            timeText.Text = "";
        }
    }

    public void AdvanceSpinner()
    {
        if (!_isLoading) return;
        _spinnerFrame = (_spinnerFrame + 1) % SpinnerFrames.Length;
        foreach (var (_, pctText, _, _) in _bars)
            pctText.Text = SpinnerFrames[_spinnerFrame];
        foreach (var statusText in _quotaStatusTexts)
            statusText.Text = SpinnerFrames[_spinnerFrame];
    }

    public void ClearSpinner()
    {
        foreach (var (_, pctText, timeText, _) in _bars)
        {
            pctText.Text = "";
            timeText.Text = "";
        }
        foreach (var statusText in _quotaStatusTexts)
            statusText.Text = "";
    }

    public void ShowErrorState(string? errorMessage = null)
    {
        _isLoading = false;
        ClearCustomWindows();
        errorMessage = Ui.Status(errorMessage);
        LastUpdatedText.Text = _lastData != null
            ? $"{Ui.Pick("刷新失败 · 上次", "Failed · Last")} {_lastRefresh:HH:mm}"
            : Ui.Pick("请求失败", "Request failed");
        LastUpdatedText.ToolTip = errorMessage;
        if (IsQuotaService())
        {
            RenderQuotaStatus("!", errorMessage ?? Ui.Pick("请求失败", "Request failed"));
            return;
        }

        EnsureBarCount(Math.Max(_bars.Count, 2));
        var maroon = new SolidColorBrush(Colors.Maroon);
        foreach (var (bar, pctText, timeText, container) in _bars)
        {
            bar.Value = 100;
            var ind = GetBarIndicator(bar);
            if (ind != null) ind.Background = maroon;
            pctText.Foreground = Brushes.White;
            pctText.Text = "Error";
            timeText.Text = "";

            if (!string.IsNullOrEmpty(errorMessage))
            {
                container.ToolTip = errorMessage;
                container.Tag = errorMessage;
                container.ContextMenu = CreateCopyErrorMenu(errorMessage);
            }
            else
            {
                container.ToolTip = null;
                container.Tag = null;
                container.ContextMenu = null;
            }
        }
    }

    private static ContextMenu CreateCopyErrorMenu(string error)
    {
        var menu = new ContextMenu();
        var item = new MenuItem { Header = Ui.Pick("复制错误信息", "Copy error") };
        item.Click += (_, _) => Clipboard.SetText(error);
        menu.Items.Add(item);
        return menu;
    }

    public void RefreshText(UsageData? lastUsage)
    {
        // Jen překreslit odpočty z uložených oken — bez změny času "naposledy aktualizováno".
        if (_windowRows.Count == 0) return;
        foreach (var (reset, countdownText) in _windowRows)
            countdownText.Text = UsageFormat.FormatCountdownZh(reset);
    }

    private void EnsureBarCount(int count)
    {
        // Remove excess bars
        while (_bars.Count > count)
        {
            BarsPanel.Children.RemoveAt(BarsPanel.Children.Count - 1);
            _bars.RemoveAt(_bars.Count - 1);
        }

        // Add missing bars
        while (_bars.Count < count)
        {
            var entry = CreateBarEntry();
            _bars.Add(entry);
            BarsPanel.Children.Add(entry.Container);
        }

        // Rebuild row definitions: bar* / spacing / bar* / spacing / bar*
        double spacing = count <= 2 ? 5 : count <= 4 ? 3 : 2;
        BarsPanel.RowDefinitions.Clear();
        for (int i = 0; i < count; i++)
        {
            if (i > 0)
                BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(spacing, GridUnitType.Pixel) });
            BarsPanel.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

            int row = i == 0 ? 0 : i * 2; // bar rows: 0, 2, 4, ...
            Grid.SetRow(_bars[i].Container, row);
        }
    }

    private (ProgressBar Bar, TextBlock PctText, TextBlock TimeText, Grid Container) CreateBarEntry()
    {
        var bar = new ProgressBar { Minimum = 0, Maximum = 100, Value = 0 };
        bar.Template = CreateBarTemplate();

        // Overlay grid: [0..35%] pct right-aligned | [55%..100%] time left-aligned
        var overlay = new Grid();
        overlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(35, GridUnitType.Star) });
        overlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(20, GridUnitType.Star) });
        overlay.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(45, GridUnitType.Star) });

        var pctText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 9
        };
        var pctVb = WrapInShrinkingViewbox(pctText, HorizontalAlignment.Right);
        Grid.SetColumn(pctVb, 0);

        var timeText = new TextBlock
        {
            Foreground = Brushes.White,
            FontSize = 9
        };
        var timeVb = WrapInShrinkingViewbox(timeText, HorizontalAlignment.Left);
        Grid.SetColumn(timeVb, 2);

        overlay.Children.Add(pctVb);
        overlay.Children.Add(timeVb);

        var container = new Grid();
        container.Children.Add(bar);
        container.Children.Add(overlay);

        return (bar, pctText, timeText, container);
    }

    private static ControlTemplate CreateBarTemplate()
    {
        var template = new ControlTemplate(typeof(ProgressBar));

        var gridFactory = new FrameworkElementFactory(typeof(Grid));

        var bgFactory = new FrameworkElementFactory(typeof(Border));
        bgFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)));
        bgFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));

        var trackFactory = new FrameworkElementFactory(typeof(Border));
        trackFactory.Name = "PART_Track";

        var indicatorFactory = new FrameworkElementFactory(typeof(Border));
        indicatorFactory.Name = "PART_Indicator";
        indicatorFactory.SetValue(HorizontalAlignmentProperty, HorizontalAlignment.Left);
        indicatorFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(0x4C, 0xAF, 0x50)));
        indicatorFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(3));

        gridFactory.AppendChild(bgFactory);
        gridFactory.AppendChild(trackFactory);
        gridFactory.AppendChild(indicatorFactory);

        template.VisualTree = gridFactory;
        return template;
    }

    private static void SetBarColor(Border? indicator, double utilization)
    {
        if (indicator == null) return;
        var color = utilization >= 100 ? "#F44336"
            : utilization >= 90 ? "#9C27B0"
            : utilization >= 75 ? "#FF9800"
            : "#4CAF50";
        indicator.Background = new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    }

    private static Border? GetBarIndicator(ProgressBar bar)
    {
        bar.ApplyTemplate();
        return bar.Template.FindName("PART_Indicator", bar) as Border;
    }

    private static string FormatLabel(string apiLabel)
    {
        var parts = apiLabel.Split('-');
        return parts.Length >= 2 ? parts[^1].ToUpperInvariant() : apiLabel.ToUpperInvariant();
    }

}
