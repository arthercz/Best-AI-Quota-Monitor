using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using Ellipse = System.Windows.Shapes.Ellipse;

namespace ClaudeUsageWidgetProvider;

public partial class MainWindow : Window
{
    // Win32 P/Invoke

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetWindowLong(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

    private const int GWL_EXSTYLE = -20;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int WS_EX_TOOLWINDOW = 0x00000080;

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindow(string lpClassName, string? lpWindowName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(
        IntPtr parentHandle, IntPtr childAfter, string className, string? windowTitle);

    [DllImport("shell32.dll")]
    private static extern uint SHAppBarMessage(uint dwMessage, ref APPBARDATA pData);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(
        IntPtr hdc, IntPtr clipRect, MonitorEnumProc callback, IntPtr data);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(IntPtr hMonitor, int dpiType, out uint dpiX, out uint dpiY);

    private delegate bool MonitorEnumProc(IntPtr monitor, IntPtr hdc, IntPtr rect, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public uint cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct APPBARDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uCallbackMessage;
        public uint uEdge;
        public RECT rc;
        public IntPtr lParam;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int GetClassName(IntPtr hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const int MDT_EFFECTIVE_DPI = 0;
    private const uint AbmGetState = 0x4;
    private const uint AbmGetTaskbarPos = 0x5;
    private const int AbsAutoHide = 0x1;

    // State

    private DispatcherTimer? _spinnerTimer;
    private DispatcherTimer? _refreshTimer;
    private DispatcherTimer? _textTimer;
    private DispatcherTimer? _visibilityTimer;
    private bool _fullscreenMode;
    // accountKey → latest usage, shared across all MainWindow instances
    private static readonly Dictionary<string, UsageData> SharedUsage = [];
    private static readonly Dictionary<string, string?> SharedErrors = [];
    private static event Action? UsageUpdated;

    private readonly List<(IUsageClient Client, AccountPanel Panel, UsageData? LastUsage)> _accounts = [];
    private bool _initialAccountsLoaded;
    private readonly AsyncOperationGate _refreshGate = new();
    private readonly SemaphoreSlim _fetchSlots = new(6);
    private readonly Dictionary<int, long> _fetchRevision = new();
    private bool _closed;
    private bool _summaryQueued;
    private readonly HashSet<int> _visibilityRefreshInFlight = [];
    private readonly UsageHistoryStore _historyStore = UsageHistoryStore.Instance;
    private readonly bool _isPrimary = true;
    private (uint Pid, long Until, bool IsOverlay) _lastOverlayCheck;
    // Procesy, jejichž celoobrazovkové okno NENÍ skutečná fullscreen aplikace (nemáme se kvůli nim skrývat):
    // explorer (taskbar/peek) + nástroje na snímky obrazovky (jejich ztmavení překryje celou obrazovku).
    private static readonly HashSet<string> OverlayProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer",
        "ScreenClippingHost", "SnippingTool", "ScreenSketch",
        "ShareX", "Snagit32", "SnagitEditor", "Greenshot", "Flameshot",
        "Lightshot", "PicPick", "Screenpresso"
    };
    private TopMostEnforcer? _topMostEnforcer;
    private UpdateInfo? _latestRelease;
    private SettingsWindow? _settingsWindow;
    private const double ExpandedHeight = 104;
    private const double CollapsedHeight = 54;
    private const double CollapsedEmptyWidth = 52;
    private const double CollapsedAccountWidth = 98;
    private const double TaskbarAccountWidth = 238;
    private const double TaskbarQuotaWidth = 104;
    private const double ExpandedChromeWidth = 40;
    private double _expandedWidth = DefaultColWidth + ExpandedChromeWidth;
    private Point _pointerDownScreen;
    private Point _windowDown;
    private bool _pointerCaptured;
    private bool _didDrag;
    private bool _isCollapsed;
    private bool _taskbarMode;
    private double _taskbarAnchorLeft;
    private double _taskbarAnchorTop;
    private int _floatingScalePercent = SettingsStore.DefaultFloatingScalePercent;
    private int _orbSpinnerFrame;
    private readonly List<TextBlock> _collapsedSpinners = [];
    private readonly record struct SummaryKey(int Index, IUsageClient Client, string Visual);
    private List<SummaryKey>? _lastFloatingSummarySignature;
    private double _collapsedWidth = CollapsedEmptyWidth;

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoActivate = 0x0010;
    private const int WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    private uint _taskbarCreatedMessage;
    private int _taskbarPlacementRetries;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        var exStyle = GetWindowLong(hwnd, GWL_EXSTYLE);
        SetWindowLong(hwnd, GWL_EXSTYLE, exStyle | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
        HwndSource.FromHwnd(hwnd).AddHook(WndProc);

        System.Diagnostics.Process.GetCurrentProcess().PriorityClass =
            System.Diagnostics.ProcessPriorityClass.BelowNormal;

        _topMostEnforcer = new TopMostEnforcer(hwnd);

        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");

        Closed += (_, _) =>
        {
            _closed = true;
            StopGit();
            _spinnerTimer?.Stop();
            if (!_isPrimary)
                UsageUpdated -= OnSharedUsageUpdated;
            Ui.Changed -= OnLanguageChanged;
            SettingsStore.VisibilityChanged -= OnVisibilityChanged;
            SettingsStore.IncognitoChanged -= OnIncognitoChanged;
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            _topMostEnforcer?.Dispose();
            _refreshTimer?.Stop();
            _textTimer?.Stop();
            _visibilityTimer?.Stop();
        };
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreatedMessage && _taskbarMode)
        {
            // Explorer se restartoval — taskbar je zpět, znovu se dokovat.
            ApplyTaskbarPlacement();
        }

        if (msg == WmMouseActivate)
        {
            handled = true;
            return new IntPtr(MaNoActivate);
        }
        return IntPtr.Zero;
    }

    private void OnCollapseClick(object sender, RoutedEventArgs e)
    {
        if (_taskbarMode) return;
        e.Handled = true;
        SetCollapsed(true);
    }

    private void SetCollapsed(bool collapsed, bool save = true)
    {
        if (_taskbarMode) return;
        _isCollapsed = collapsed;
        ExpandedSurface.Visibility = collapsed ? Visibility.Collapsed : Visibility.Visible;
        CollapsedSurface.Visibility = collapsed ? Visibility.Visible : Visibility.Collapsed;
        if (collapsed)
            UpdateFloatingSummary();
        ApplyScaledWindowSize();

        FloatingRoot.BeginAnimation(OpacityProperty, null);
        FloatingRoot.BeginAnimation(
            OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(120)));

        var settings = SettingsStore.Instance;
        settings.FloatingCollapsed = collapsed;
        if (save)
            settings.Save();

        if (IsLoaded)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                ClampAndApplyPosition(new Point(Left, Top));
                SaveFloatingPosition();
            });
        }
    }

    private void OnFloatingMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_taskbarMode && SettingsStore.Instance.TaskbarPositionLocked)
            return;
        if (e.ChangedButton != MouseButton.Left || sender is not UIElement element)
            return;

        _pointerDownScreen = GetPointerScreenDip(e);
        _windowDown = new Point(Left, Top);
        _pointerCaptured = element.CaptureMouse();
        _didDrag = false;
        e.Handled = true;
    }

    private void OnFloatingMouseMove(object sender, MouseEventArgs e)
    {
        if (!_pointerCaptured || e.LeftButton != MouseButtonState.Pressed)
            return;

        var current = GetPointerScreenDip(e);
        var delta = current - _pointerDownScreen;
        if (!_didDrag &&
            Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        _didDrag = true;
        Left = _windowDown.X + delta.X;
        Top = _windowDown.Y + delta.Y;
        e.Handled = true;
    }

    private void OnFloatingMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pointerCaptured || sender is not UIElement element)
            return;

        element.ReleaseMouseCapture();
        _pointerCaptured = false;
        e.Handled = true;

        if (_didDrag)
        {
            if (_taskbarMode)
            {
                SaveTaskbarPositionOffset();
                ApplyTaskbarPlacement();
            }
            else
            {
                ClampAndApplyPosition(new Point(Left, Top));
                SaveFloatingPosition();
            }
        }
        else if (_isCollapsed && !_taskbarMode)
        {
            SetCollapsed(false);
        }
    }

    private Point GetPointerScreenDip(MouseEventArgs e)
    {
        var devicePoint = PointToScreen(e.GetPosition(this));
        var source = PresentationSource.FromVisual(this);
        return source?.CompositionTarget?.TransformFromDevice.Transform(devicePoint) ?? devicePoint;
    }

    private void RestoreFloatingPosition()
    {
        var settings = SettingsStore.Instance;
        var size = CurrentWindowSize();
        var workAreas = GetMonitorWorkAreasDip();
        Point requested;

        if (settings.FloatingLeft is { } left && settings.FloatingTop is { } top)
        {
            requested = new Point(left, top);
        }
        else
        {
            requested = FloatingWindowPlacement.DefaultPosition(
                SystemParameters.WorkArea, size, margin: 16);
        }

        ClampAndApplyPosition(requested, workAreas);
        SaveFloatingPosition();
    }

    private void ClampAndApplyPosition(Point requested, IReadOnlyList<Rect>? workAreas = null)
    {
        workAreas ??= GetMonitorWorkAreasDip();
        var point = FloatingWindowPlacement.ClampToWorkAreas(
            requested, CurrentWindowSize(), workAreas);
        Left = point.X;
        Top = point.Y;
    }

    private Size CurrentWindowSize()
        => new(
            double.IsFinite(Width) ? Width : ActualWidth,
            double.IsFinite(Height) ? Height : ActualHeight);

    internal static double ScaleDimension(double logicalDimension, int scalePercent) =>
        logicalDimension * SettingsStore.NormalizeFloatingScalePercent(scalePercent) / 100d;

    private void ApplyScaledWindowSize()
    {
        if (_taskbarMode)
        {
            ApplyTaskbarPlacement();
            return;
        }

        var logicalWidth = _isCollapsed ? CalculateCollapsedWidth() : _expandedWidth;
        var logicalHeight = _isCollapsed ? CollapsedHeight : ExpandedHeight;
        var scale = _floatingScalePercent / 100d;

        FloatingRoot.Width = logicalWidth;
        FloatingRoot.Height = logicalHeight;
        FloatingScaleTransform.ScaleX = scale;
        FloatingScaleTransform.ScaleY = scale;
        Width = ScaleDimension(logicalWidth, _floatingScalePercent);
        Height = ScaleDimension(logicalHeight, _floatingScalePercent);
    }

    private void SetFloatingScalePercent(int scalePercent, bool save = true, bool reposition = true)
    {
        _floatingScalePercent = SettingsStore.NormalizeFloatingScalePercent(scalePercent);
        ApplyScaledWindowSize();

        var settings = SettingsStore.Instance;
        settings.FloatingScalePercent = _floatingScalePercent;
        if (save)
            settings.Save();

        if (reposition && IsLoaded)
        {
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
            {
                ClampAndApplyPosition(new Point(Left, Top));
                SaveFloatingPosition();
            });
        }
    }

    private void SaveFloatingPosition()
    {
        if (_taskbarMode) return;
        if (!double.IsFinite(Left) || !double.IsFinite(Top))
            return;

        var settings = SettingsStore.Instance;
        settings.FloatingLeft = Left;
        settings.FloatingTop = Top;
        settings.FloatingCollapsed = _isCollapsed;
        settings.Save();
    }

    private void ResetFloatingPosition()
    {
        if (_taskbarMode)
        {
            var settings = SettingsStore.Instance;
            settings.TaskbarOffsetX = 0;
            settings.TaskbarOffsetY = 0;
            settings.Save();
            ApplyTaskbarPlacement();
            return;
        }
        var point = FloatingWindowPlacement.DefaultPosition(
            SystemParameters.WorkArea, CurrentWindowSize(), margin: 16);
        ClampAndApplyPosition(point);
        SaveFloatingPosition();
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
        => Dispatcher.Invoke(() =>
        {
            if (_taskbarMode)
            {
                ApplyTaskbarPlacement();
                return;
            }
            ClampAndApplyPosition(new Point(Left, Top));
            SaveFloatingPosition();
        });

    private void SetTaskbarMode(bool taskbarMode, bool save = true)
    {
        _taskbarMode = taskbarMode;

        var settings = SettingsStore.Instance;
        settings.TaskbarMode = taskbarMode;

        if (taskbarMode)
        {
            _isCollapsed = true;
            ExpandedSurface.Visibility = Visibility.Collapsed;
            CollapsedSurface.Visibility = Visibility.Visible;
            UpdateTaskbarDragState();
            UpdateFloatingSummary();
            ApplyTaskbarPlacement();
        }
        else
        {
            CollapsedSurface.Cursor = Cursors.Hand;
            CollapsedSurface.ToolTip = Ui.Pick("点击展开，按住可拖动", "Click to expand or drag to move");
            SetCollapsed(settings.FloatingCollapsed, save: false);
            RestoreFloatingPosition();
        }

        if (save)
            settings.Save();
    }

    private void SetTaskbarPositionLocked(bool locked)
    {
        var settings = SettingsStore.Instance;
        if (locked && _taskbarMode)
            SaveTaskbarPositionOffset();
        settings.TaskbarPositionLocked = locked;
        settings.Save();
        UpdateTaskbarDragState();
    }

    private void UpdateTaskbarDragState()
    {
        if (!_taskbarMode)
            return;

        var locked = SettingsStore.Instance.TaskbarPositionLocked;
        CollapsedSurface.Cursor = locked ? Cursors.Arrow : Cursors.SizeAll;
        CollapsedSurface.ToolTip = locked
            ? Ui.Pick("当前位置已锁定，右键可解锁", "Position locked. Right-click to unlock.")
            : Ui.Pick("按住拖动调整位置，右键可锁定", "Drag to move. Right-click to lock.");
    }

    private void ApplyTaskbarPlacement()
    {
        if (!_taskbarMode)
            return;
        if (!TryGetPrimaryTaskbarGeometry(
                out var taskbarPixels, out var trayPixels, out var startButtonPixels, out var dpiScale))
        {
            ScheduleTaskbarPlacementRetry();
            return;
        }
        _taskbarPlacementRetries = 0;

        var logicalSize = new Size(CalculateCollapsedWidth(), CollapsedHeight);
        var taskbar = PixelRectToDip(taskbarPixels, dpiScale);
        var tray = PixelRectToDip(trayPixels, dpiScale);
        var placement = FloatingWindowPlacement.PlaceOnTaskbar(
            taskbar, tray, logicalSize, _floatingScalePercent);
        if (placement.IsEmpty)
            return;

        var scale = placement.Width / logicalSize.Width;
        _taskbarAnchorLeft = placement.Left;
        _taskbarAnchorTop = placement.Top;
        var settings = SettingsStore.Instance;
        var targetPosition = new Point(
            _taskbarAnchorLeft + settings.TaskbarOffsetX,
            _taskbarAnchorTop + settings.TaskbarOffsetY);
        var targetSize = new Size(placement.Width, placement.Height);
        targetPosition = FloatingWindowPlacement.AvoidStartButton(
            targetPosition, targetSize, taskbar, PixelRectToDip(startButtonPixels, dpiScale));
        if (!TaskbarPlacementChanged(
                new Point(Left, Top), CurrentWindowSize(), FloatingScaleTransform.ScaleX,
                targetPosition, targetSize, scale))
            return;

        FloatingRoot.Width = logicalSize.Width;
        FloatingRoot.Height = logicalSize.Height;
        FloatingScaleTransform.ScaleX = scale;
        FloatingScaleTransform.ScaleY = scale;
        Width = placement.Width;
        Height = placement.Height;
        Left = targetPosition.X;
        Top = targetPosition.Y;

        var posXPx = (int)Math.Round(Left * dpiScale);
        var posYPx = (int)Math.Round(Top * dpiScale);
        var myHwnd = new WindowInteropHelper(this).Handle;
        SetWindowPos(myHwnd, IntPtr.Zero, posXPx, posYPx, 0, 0,
            SwpNoSize | SwpNoActivate | SwpNoZOrder);
    }

    /// <summary>Probuzení z druhé instance (dvojklik na exe): okno znovu ukázat a přemístit.</summary>
    internal void ReactivateFromExternal()
    {
        if (!IsVisible)
            Show();
        if (_taskbarMode)
            ApplyTaskbarPlacement();
        else
            RestoreFloatingPosition();
        Activate();
    }

    private void ScheduleTaskbarPlacementRetry()
    {
        // Explorer nemusí být po přihlášení/restartu připraven — zkusíme znovu s backoffem.
        if (_taskbarPlacementRetries >= 12)
            return;
        _taskbarPlacementRetries++;
        System.Windows.Threading.DispatcherTimer? retryTimer = null;
        retryTimer = new System.Windows.Threading.DispatcherTimer(
            TimeSpan.FromSeconds(Math.Min(5 * _taskbarPlacementRetries, 30)),
            System.Windows.Threading.DispatcherPriority.Background,
            (_, _) =>
            {
                retryTimer?.Stop();
                if (_taskbarMode)
                    ApplyTaskbarPlacement();
            },
            Dispatcher);
        retryTimer.Start();
    }

    internal static bool TaskbarPlacementChanged(
        Point currentPosition,
        Size currentSize,
        double currentScale,
        Point targetPosition,
        Size targetSize,
        double targetScale)
    {
        const double epsilon = 0.01;
        if (!double.IsFinite(currentPosition.X) ||
            !double.IsFinite(currentPosition.Y) ||
            !double.IsFinite(currentSize.Width) ||
            !double.IsFinite(currentSize.Height) ||
            !double.IsFinite(currentScale))
            return true;

        return Math.Abs(currentPosition.X - targetPosition.X) > epsilon ||
               Math.Abs(currentPosition.Y - targetPosition.Y) > epsilon ||
               Math.Abs(currentSize.Width - targetSize.Width) > epsilon ||
               Math.Abs(currentSize.Height - targetSize.Height) > epsilon ||
               Math.Abs(currentScale - targetScale) > epsilon;
    }

    private void SaveTaskbarPositionOffset()
    {
        var settings = SettingsStore.Instance;
        settings.TaskbarOffsetX = Left - _taskbarAnchorLeft;
        settings.TaskbarOffsetY = Top - _taskbarAnchorTop;
        settings.Save();
    }

    private static bool TryGetPrimaryTaskbarGeometry(
        out RECT taskbarPixels, out RECT trayPixels, out RECT startButtonPixels, out double dpiScale)
    {
        taskbarPixels = default;
        trayPixels = default;
        startButtonPixels = default;
        dpiScale = 1d;

        var taskbarHwnd = FindWindow("Shell_TrayWnd", null);
        if (taskbarHwnd == IntPtr.Zero)
            return false;

        var data = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
        if (SHAppBarMessage(AbmGetTaskbarPos, ref data) != 0)
            taskbarPixels = data.rc;
        else if (!GetWindowRect(taskbarHwnd, out taskbarPixels))
            return false;

        var monitor = MonitorFromWindow(taskbarHwnd, MONITOR_DEFAULTTONEAREST);
        try
        {
            if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0)
                dpiScale = dpiX / 96d;
        }
        catch
        {
        }

        var trayHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "TrayNotifyWnd", null);
        var startHwnd = FindWindowEx(taskbarHwnd, IntPtr.Zero, "Start", null);
        if (startHwnd != IntPtr.Zero)
            GetWindowRect(startHwnd, out startButtonPixels);
        if (trayHwnd == IntPtr.Zero || !GetWindowRect(trayHwnd, out trayPixels))
            trayPixels = new RECT
            {
                Left = Math.Max(taskbarPixels.Left, taskbarPixels.Right - 200),
                Top = taskbarPixels.Top,
                Right = taskbarPixels.Right,
                Bottom = taskbarPixels.Bottom
            };
        return true;
    }

    private static Rect PixelRectToDip(RECT rect, double dpiScale) =>
        new(
            rect.Left / dpiScale,
            rect.Top / dpiScale,
            (rect.Right - rect.Left) / dpiScale,
            (rect.Bottom - rect.Top) / dpiScale);

    private static bool IsTaskbarVisible()
    {
        var taskbarHwnd = FindWindow("Shell_TrayWnd", null);
        if (taskbarHwnd == IntPtr.Zero)
            return true;

        var state = new APPBARDATA { cbSize = (uint)Marshal.SizeOf<APPBARDATA>() };
        if ((SHAppBarMessage(AbmGetState, ref state) & AbsAutoHide) == 0)
            return true;
        if (!GetWindowRect(taskbarHwnd, out var rect))
            return true;

        var monitor = MonitorFromWindow(taskbarHwnd, MONITOR_DEFAULTTONEAREST);
        var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(monitor, ref info))
            return true;

        var horizontal = rect.Right - rect.Left >= rect.Bottom - rect.Top;
        if (horizontal)
        {
            var bottomEdge = rect.Top >= (info.rcMonitor.Top + info.rcMonitor.Bottom) / 2;
            return bottomEdge
                ? rect.Top < info.rcMonitor.Bottom - 2
                : rect.Bottom > info.rcMonitor.Top + 2;
        }

        var rightEdge = rect.Left >= (info.rcMonitor.Left + info.rcMonitor.Right) / 2;
        return rightEdge
            ? rect.Left < info.rcMonitor.Right - 2
            : rect.Right > info.rcMonitor.Left + 2;
    }

    internal static IReadOnlyList<Rect> GetMonitorWorkAreasDip()
    {
        var monitors = new List<(bool Primary, Rect WorkArea)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (monitor, _, _, _) =>
        {
            var info = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
            if (!GetMonitorInfo(monitor, ref info))
                return true;

            var scale = 1.0;
            try
            {
                if (GetDpiForMonitor(monitor, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 && dpiX > 0)
                    scale = dpiX / 96.0;
            }
            catch
            {
            }

            var work = info.rcWork;
            monitors.Add(((info.dwFlags & 1) != 0, new Rect(
                work.Left / scale,
                work.Top / scale,
                (work.Right - work.Left) / scale,
                (work.Bottom - work.Top) / scale)));
            return true;
        }, IntPtr.Zero);

        return monitors
            .OrderByDescending(item => item.Primary)
            .Select(item => item.WorkArea)
            .ToArray();
    }

    private void UpdateFloatingSummary()
    {
        var signature = BuildFloatingSummarySignature();
        if (signature == _lastFloatingSummarySignature)
            return;

        // Keep unchanged groups attached. Loading spinners share one list, so rebuild
        // the list and controls together when leaving a loading state or changing shape.
        var previous = _lastFloatingSummarySignature;
        if (previous == null || previous.Count != signature.Count || _collapsedSpinners.Count != 0)
        {
            CollapsedAccountsPanel.Children.Clear();
            _collapsedSpinners.Clear();
            previous = null;
        }
        double width = 0;
        for (int i = 0; i < signature.Count; i++)
        {
            if (previous != null && previous[i] == signature[i])
            {
                var existing = (Border)CollapsedAccountsPanel.Children[i];
                width += existing.Width + existing.Margin.Left + existing.Margin.Right;
                continue;
            }
            var account = _accounts[signature[i].Index];
            var error = GetAccountError(account.Client);
            var isLoading = account.LastUsage == null && error == null;
            var failed = ShouldShowFloatingError(error, account.LastUsage);
            var limits = account.LastUsage?.Limits ?? [];
            var summary = FloatingUsageSummary.CalculateAccount(
                limits, isLoading, failed, account.Client.AccountService);
            var quotaLayout = QuotaCardLayout.Create(
                limits, account.Client.AccountService, account.LastUsage != null).ForDisplay(SettingsStore.Instance.HiddenLimits);
            var group = CreateCollapsedAccountGroup(account.Client, summary, quotaLayout);
            if (error != null && account.LastUsage != null)
            {
                group.Opacity = 0.7;
                group.BorderBrush = Brushes.Orange;
                group.BorderThickness = new Thickness(0, 0, 0, 2);
                group.ToolTip = $"{Ui.Pick("刷新失败 · 上次", "Refresh failed · Last")} {account.LastUsage.ObservedAt?.ToLocalTime():HH:mm}";
            }
            if (previous != null) CollapsedAccountsPanel.Children.RemoveAt(i);
            CollapsedAccountsPanel.Children.Insert(i, group);
            width += group.Width + group.Margin.Left + group.Margin.Right;
        }

        if (GitCompact?.Visibility == Visibility.Visible) width += GitCompact.Width;
        if (width == 0)
            CollapsedAccountsPanel.Children.Add(CreateCollapsedEmptyState());
        _collapsedWidth = width == 0 ? CollapsedEmptyWidth : width + 8;
        _lastFloatingSummarySignature = signature;

        if (_isCollapsed)
        {
            ApplyScaledWindowSize();
            if (IsLoaded && ShouldClampAfterSummaryUpdate(_taskbarMode))
                Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                    ClampAndApplyPosition(new Point(Left, Top)));
        }
    }

    internal static bool ShouldClampAfterSummaryUpdate(bool taskbarMode) => !taskbarMode;

    private List<SummaryKey> BuildFloatingSummarySignature()
    {
        var keys = new List<SummaryKey>(_accounts.Count);
        var builder = new System.Text.StringBuilder(160);
        for (int i = 0; i < _accounts.Count; i++)
        {
            var (client, panel, usage) = _accounts[i];
            if (panel.Visibility != Visibility.Visible) continue;
            var error = GetAccountError(client);
            builder.Clear().Append(_taskbarMode).Append(':').Append(client.AccountKey).Append(':').Append(error);
            if (usage == null)
                builder.Append(error == null ? ":loading" : ":error");
            else
            {
                if (error != null) builder.Append(':').Append(usage.ObservedAt?.UtcTicks);
                foreach (var limit in usage.Limits)
                {
                    if (!UsageFormat.IsPrimaryWindow(limit.Label)) continue;
                    // Rounding the input before comparison can mask a 75% or 90% color change.
                    builder.Append(':').Append(limit.Label).Append(':').Append(SettingsStore.Instance.IsLimitHidden(limit.Label))
                        .Append(':').Append(limit.Utilization)
                        .Append(':').Append(limit.CachedAt?.UtcTicks)
                        .Append(':').Append(limit.ResetsAt.UtcTicks)
                        .Append(':').Append(limit.ResetsAt.LocalDateTime.Ticks);
                }
            }
            keys.Add(new SummaryKey(i, client, builder.ToString()));
        }
        return _lastFloatingSummarySignature is { } previous && previous.SequenceEqual(keys) ? previous : keys;
    }

    // The one-second placement check needs the width of the rendered groups, not a new quota layout.
    private double CalculateCollapsedWidth() => _collapsedWidth;

    private double GetCollapsedAccountWidth(QuotaCardLayout layout)
    {
        var accountWidth = _taskbarMode ? TaskbarAccountWidth : CollapsedAccountWidth;
        var quotaWidth = _taskbarMode ? TaskbarQuotaWidth : 34;
        return accountWidth + (Math.Max(1, layout.DisplaySlots.Count) - 2) * quotaWidth;
    }

    private Border CreateCollapsedAccountGroup(
        IUsageClient client,
        FloatingAccountUsageSummary summary,
        QuotaCardLayout quotaLayout)
    {
        var accountWidth = GetCollapsedAccountWidth(quotaLayout);
        var group = new Border
        {
            Width = accountWidth - 4,
            Height = 46,
            Margin = new Thickness(2, 0, 2, 0),
            CornerRadius = new CornerRadius(9),
            Background = new SolidColorBrush(Color.FromArgb(0x36, 0x25, 0x26, 0x2A)),
            ToolTip = string.IsNullOrWhiteSpace(client.AccountKey)
                ? SettingsStore.ServiceDisplayName(client.AccountService)
                : $"{SettingsStore.ServiceDisplayName(client.AccountService)} · {client.AccountKey}"
        };

        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(26) });
        if (quotaLayout.CustomSlots is { Count: 0 })
        {
            layout.ColumnDefinitions.Add(new ColumnDefinition());
        }
        else if (client.AccountService == ServiceType.Antigravity || quotaLayout.CustomSlots != null)
        {
            foreach (var _ in quotaLayout.DisplaySlots)
                layout.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(_taskbarMode ? TaskbarQuotaWidth : 34)
                });
        }
        else
        {
            if (quotaLayout.ShowFiveHour)
                layout.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(_taskbarMode ? TaskbarQuotaWidth : 34)
                });
            layout.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(_taskbarMode ? TaskbarQuotaWidth : 34)
            });
        }

        var icon = CreateCollapsedServiceIcon(client.AccountService);
        Grid.SetColumn(icon, 0);
        layout.Children.Add(icon);

        if (quotaLayout.CustomSlots is { Count: 0 })
        {
            var hidden = new TextBlock
            {
                Text = _taskbarMode ? Ui.Pick("额度已隐藏", "Quotas hidden") : Ui.Pick("隐藏", "Off"),
                FontSize = 11,
                Foreground = Brushes.LightGray,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(hidden, 1);
            layout.Children.Add(hidden);
        }
        else if (client.AccountService == ServiceType.Antigravity || quotaLayout.CustomSlots != null)
        {
            var error = GetAccountError(client);
            var hint = client.AccountService == ServiceType.Antigravity ? AntigravityApiClient.TaskbarError(error) : null;
            for (var slotIndex = 0; slotIndex < quotaLayout.DisplaySlots.Count; slotIndex++)
            {
                var slot = quotaLayout.DisplaySlots[slotIndex];
                var label = slot.Limit == null ? "--" : client.AccountService == ServiceType.Antigravity
                    ? UsageFormat.AntigravityGaugeLabel(slot.Limit.Label)
                    : UsageFormat.ShortWindowLabelZh(slot.Limit.Label);
                var slotSummary = FloatingUsageSummary.Calculate(
                    slot.Limit?.Utilization,
                    summary.FiveHour.State == FloatingUsageState.Loading,
                    summary.FiveHour.State == FloatingUsageState.Error);
                var gauge = _taskbarMode
                    ? CreateTaskbarQuotaGauge(slotSummary, slot, label, hint)
                    : CreateQuotaGauge(label, slotSummary, slot);
                if (hint != null)
                {
                    gauge.ToolTip = Ui.Status(error);
                    if (gauge.Tag is GaugeClock clock) gauge.Tag = clock with { PreserveError = true };
                }
                Grid.SetColumn(gauge, slotIndex + 1);
                layout.Children.Add(gauge);
            }
        }
        else
        {
            if (quotaLayout.ShowFiveHour)
            {
                var fiveHour = _taskbarMode
                    ? CreateTaskbarQuotaGauge(summary.FiveHour, quotaLayout.FiveHour)
                    : CreateQuotaGauge("5h", summary.FiveHour, quotaLayout.FiveHour);
                Grid.SetColumn(fiveHour, 1);
                layout.Children.Add(fiveHour);
            }

            var weekly = _taskbarMode
                ? CreateTaskbarQuotaGauge(summary.Weekly, quotaLayout.Weekly)
                : CreateQuotaGauge(
                    quotaLayout.Weekly.Limit is { } weeklyLimit
                        ? UsageFormat.ShortWindowLabelZh(weeklyLimit.Label)
                        : Ui.Pick("周", "W"),
                    summary.Weekly, quotaLayout.Weekly);
            Grid.SetColumn(weekly, quotaLayout.ShowFiveHour ? 2 : 1);
            layout.Children.Add(weekly);
        }

        var index = _accounts.FindIndex(account => ReferenceEquals(account.Client, client));
        group.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount != 2)
                return;

            if (index >= 0)
                _ = ForceRefreshAccount(index);
            args.Handled = true;
        };

        group.Child = layout;
        return group;
    }

    private sealed record GaugeClock(QuotaCardSlot Slot, FloatingUsageSummary Summary, TextBlock? Countdown, bool PreserveError = false);

    private void RefreshCollapsedClocks(DateTimeOffset now)
    {
        // Only the displayed gauge owns its bindings. Replaced groups leave no timer subscriptions.
        foreach (Border group in CollapsedAccountsPanel.Children)
        {
            if (group.Child is not Grid layout) continue;
            foreach (UIElement child in layout.Children)
            {
                if (child is not Grid { Tag: GaugeClock clock } gauge || clock.Slot.Limit is not { } limit) continue;
                if (clock.Countdown != null)
                    clock.Countdown.Text = Ui.Pick("剩 ", "") + UsageFormat.FormatCountdownZh(limit.ResetsAt, now);
                if (!clock.PreserveError) gauge.ToolTip = CreateQuotaGaugeTooltip(clock.Slot, clock.Summary, now);
            }
        }
    }

    private Grid CreateTaskbarQuotaGauge(
        FloatingUsageSummary summary,
        QuotaCardSlot slot,
        string? gaugeLabel = null,
        string? errorHint = null)
    {
        var container = new Grid
        {
            Width = TaskbarQuotaWidth,
            Height = 44,
            ToolTip = CreateQuotaGaugeTooltip(slot, summary)
        };
        TextOptions.SetTextFormattingMode(container, TextFormattingMode.Display);
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
        container.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(70) });

        var gauge = CreateQuotaGauge(
            gaugeLabel ?? (slot.IsWeekly
                ? slot.Limit is { } slotLimit ? UsageFormat.ShortWindowLabelZh(slotLimit.Label) : Ui.Pick("周", "W")
                : "5h"),
            summary, slot);
        container.Children.Add(gauge);

        var details = new StackPanel
        {
            Margin = new Thickness(4, 10, 1, 0),
            VerticalAlignment = VerticalAlignment.Top
        };
        var limit = slot.Limit;
        var countdown = new TextBlock
        {
            Text = limit == null
                ? summary.State switch
                {
                    FloatingUsageState.Loading => Ui.Pick("加载中", "Loading"),
                    FloatingUsageState.Error => Ui.Status(errorHint) ?? Ui.Pick("获取失败", "Failed"),
                    _ => Ui.Pick("暂无数据", "No data")
                }
                : limit.ResetUnknown ? Ui.Pick("重置时间", "Reset time") : Ui.Pick("剩 ", "") + UsageFormat.FormatCountdownZh(limit.ResetsAt),
            Foreground = new SolidColorBrush(Color.FromRgb(0xF1, 0xF2, 0xF4)),
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        details.Children.Add(countdown);
        if (limit is { ResetUnknown: false }) container.Tag = new GaugeClock(slot, summary, countdown);
        details.Children.Add(new TextBlock
        {
            Text = limit == null
                ? ""
                : limit.ResetUnknown ? Ui.Pick("未提供", "Unknown")
                : UsageFormat.IsMonthly(limit.Label)
                    ? UsageFormat.FormatAbsoluteFullZh(limit.ResetsAt)
                    : UsageFormat.FormatAbsoluteZh(limit.ResetsAt, slot.IsWeekly),
            Margin = new Thickness(0, 1, 0, 0),
            Foreground = new SolidColorBrush(Color.FromRgb(0xB8, 0xBB, 0xC2)),
            FontSize = 10,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        Grid.SetColumn(details, 1);
        container.Children.Add(details);
        return container;
    }

    private static Image CreateCollapsedServiceIcon(ServiceType service) =>
        new()
        {
            Width = 22,
            Height = 22,
            Margin = new Thickness(2, 0, 2, 0),
            Stretch = Stretch.Uniform,
            Source = AccountPanel.CreateServiceLogo(service)
        };

    private Grid CreateQuotaGauge(
        string label,
        FloatingUsageSummary summary,
        QuotaCardSlot slot)
    {
        var gauge = new Grid
        {
            Width = 34,
            Height = 44,
            ToolTip = _taskbarMode ? null : CreateQuotaGaugeTooltip(slot, summary)
        };
        if (!_taskbarMode && slot.Limit is { ResetUnknown: false }) gauge.Tag = new GaugeClock(slot, summary, null);
        gauge.RowDefinitions.Add(new RowDefinition { Height = new GridLength(12) });
        gauge.RowDefinitions.Add(new RowDefinition { Height = new GridLength(32) });

        var period = new TextBlock
        {
            Text = slot.Limit?.CachedAt != null ? Ui.Pick("旧", "~") + label : label,
            Foreground = slot.Limit?.CachedAt != null ? Brushes.Orange : new SolidColorBrush(Color.FromRgb(0xAA, 0xAC, 0xB1)),
            FontSize = 9,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        gauge.Children.Add(period);

        var ringArea = new Grid { Width = 30, Height = 30 };
        Grid.SetRow(ringArea, 1);
        ringArea.Children.Add(new Ellipse
        {
            Stroke = new SolidColorBrush(Color.FromRgb(0x4B, 0x4D, 0x52)),
            StrokeThickness = 3,
            Fill = Brushes.Transparent
        });

        if (summary.State == FloatingUsageState.Ready && summary.Percent is { } percent)
        {
            const double circumferenceInStrokeWidths = 28.27;
            var progress = new Ellipse
            {
                Stroke = ParseBrush(summary.Color),
                StrokeThickness = 3,
                StrokeDashCap = PenLineCap.Round,
                StrokeDashArray =
                [
                    Math.Max(0.01, circumferenceInStrokeWidths * percent / 100d),
                    circumferenceInStrokeWidths
                ],
                Fill = Brushes.Transparent,
                RenderTransform = new RotateTransform(-90, 15, 15)
            };
            ringArea.Children.Add(progress);
        }

        var value = new TextBlock
        {
            Text = summary.State switch
            {
                FloatingUsageState.Ready => summary.Percent?.ToString() ?? "--",
                FloatingUsageState.Error => "!",
                FloatingUsageState.Loading => "",
                _ => "--"
            },
            Foreground = summary.State == FloatingUsageState.Error
                ? ParseBrush("#FF5C5C")
                : Brushes.White,
            FontSize = 9,
            FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        ringArea.Children.Add(value);

        if (summary.State == FloatingUsageState.Loading)
        {
            var spinner = new TextBlock
            {
                Text = "·",
                Foreground = new SolidColorBrush(Color.FromRgb(0xDC, 0xE5, 0xF3)),
                FontSize = 14,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            _collapsedSpinners.Add(spinner);
            ringArea.Children.Add(spinner);
        }

        gauge.Children.Add(ringArea);
        return gauge;
    }

    private static string CreateQuotaGaugeTooltip(
        QuotaCardSlot slot,
        FloatingUsageSummary summary,
        DateTimeOffset? now = null)
    {
        if (slot.Limit != null)
        {
            var prefix = slot.Limit.CachedAt is { } at ? $"{Ui.Pick("旧数据 · 上次", "Cached · Last")} {at.ToLocalTime():HH:mm}\n" : "";
            return prefix + UsageFormat.FormatQuotaTooltip(slot.Title, slot.Limit, now);
        }

        var status = summary.State switch
        {
            FloatingUsageState.Loading => Ui.Pick("正在加载", "Loading"),
            FloatingUsageState.Error => Ui.Pick("获取失败", "Request failed"),
            _ => Ui.Pick("暂无数据", "No data")
        };
        return $"{slot.Title}{Ui.Pick("额度", " quota")}\n{status}";
    }

    private static Border CreateCollapsedEmptyState() => new()
    {
        Width = 42,
        Height = 44,
        Child = new TextBlock
        {
            Text = "--",
            Foreground = new SolidColorBrush(Color.FromRgb(0x9D, 0xA9, 0xBC)),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        }
    };

    private static SolidColorBrush ParseBrush(string color) =>
        new((Color)ColorConverter.ConvertFromString(color));

    internal MainWindow(List<IUsageClient> clients)
    {
        InitializeComponent();

        foreach (var client in clients)
            AppendAccountPanel(client);

        ApplyTileVisibility();
        SetFloatingScalePercent(SettingsStore.Instance.FloatingScalePercent, save: false, reposition: false);
        Ui.Changed += OnLanguageChanged;
        SettingsStore.VisibilityChanged += OnVisibilityChanged;
        SettingsStore.IncognitoChanged += OnIncognitoChanged;
        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;

        if (!_isPrimary)
            UsageUpdated += OnSharedUsageUpdated;

        Loaded += async (_, _) =>
        {
            _ = RefreshGitAsync();
#if DEBUG
            RemoveStartupIfThisExe();
#endif
            if (SettingsStore.Instance.TaskbarMode)
                SetTaskbarMode(true, save: false);
            else
            {
                SetCollapsed(SettingsStore.Instance.FloatingCollapsed, save: false);
                RestoreFloatingPosition();
            }

            if (_isPrimary)
            {
                foreach (var (_, panel, _) in _accounts)
                    if (panel.Visibility == Visibility.Visible)
                        panel.ShowLoadingState();

                StartSpinnerTimer();

                await RefreshVisibleAccountsAsync();
                if (_closed) return;

                StopSpinner();
                UsageUpdated?.Invoke();
                StartRefreshTimer();
            }
            else
            {
                // Secondary: apply any data already fetched by primary
                OnSharedUsageUpdated();
            }

            StartTextTimer();
            StartVisibilityTimer();
            UpdateFloatingSummary();
            if (_isPrimary) _ = LoadLatestReleaseAsync();
        };
    }

    private void StartSpinnerTimer()
    {
        if (_spinnerTimer != null) return;
        _spinnerTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        _spinnerTimer.Tick += (_, _) =>
        {
            foreach (var (_, panel, _) in _accounts)
                panel.AdvanceSpinner();
            if (_collapsedSpinners.Count > 0)
            {
                string[] frames = ["·", "··", "···"];
                var frame = frames[_orbSpinnerFrame++ % frames.Length];
                foreach (var spinner in _collapsedSpinners)
                    spinner.Text = frame;
            }
        };
        _spinnerTimer.Start();
    }

    private void AppendAccountPanel(IUsageClient client)
    {
        var index = _accounts.Count;
        var panel = new AccountPanel(client.AccountService);
        panel.MouseLeftButtonDown += (_, args) =>
        {
            if (args.ClickCount == 2) _ = ForceRefreshAccount(index);
        };
        AccountsPanel.Children.Add(panel);
        _accounts.Add((client, panel, null));
    }

    /// <summary>Asynchronně doplní Claude/Codex klienty po Show() — voláno z Program.cs.</summary>
    internal async Task AddAccountsAsync(List<IUsageClient> clients)
    {
        foreach (var client in clients)
        {
            AppendAccountPanel(client);
            var (_, panel, _) = _accounts[^1];
            if (panel.Visibility == Visibility.Visible)
                panel.ShowLoadingState();
        }

        // Re-applikuj viditelnost podle nastavení (filtry per-service)
        ApplyTileVisibility();

        if (!_isPrimary)
        {
            // Sekundární okno bere data z primárního přes UsageUpdated event
            OnSharedUsageUpdated();
            return;
        }

        StartSpinnerTimer();

        await RefreshVisibleAccountsAsync();
        if (_closed) return;

        StopSpinner();
        UpdateFloatingSummary();
        UsageUpdated?.Invoke();
        StartRefreshTimer();
        _initialAccountsLoaded = true;
    }

    private async Task<int> RefreshVisibleAccountsAsync()
    {
        var tasks = new List<Task>();
        for (int i = 0; i < _accounts.Count; i++)
        {
            var (client, panel, _) = _accounts[i];
            if (!ShouldFetchUsage(client.AccountService, panel.Visibility == Visibility.Visible)) continue;
            tasks.Add(FetchAccountAsync(i, client, false));
        }
        await Task.WhenAll(tasks);
        return tasks.Count;
    }

    // Each completion resumes on the dispatcher independently; the slowest provider
    // only delays completion of the batch, never the display of earlier results.
    private async Task FetchAccountAsync(int index, IUsageClient client, bool forceRefresh)
    {
        var revision = _fetchRevision[index] = _fetchRevision.GetValueOrDefault(index) + 1;
        bool Current() => !_closed && _fetchRevision[index] == revision &&
            ReferenceEquals(_accounts[index].Client, client) && _accounts[index].Panel.Visibility == Visibility.Visible;
        await _fetchSlots.WaitAsync();
        try
        {
            if (!Current()) return;
            UsageData? usage;
            try { usage = await client.GetUsageAsync(forceRefresh); }
            catch (Exception)
            {
                if (!Current()) return;
                const string message = "刷新失败，稍后自动重试";
                if (client.AccountKey != null) SharedErrors[client.AccountKey] = message;
                _accounts[index].Panel.ShowErrorState(message);
                QueueSummary();
                return;
            }
            if (!Current()) return;
            ApplyAccountUsageResult(index, usage);
            QueueSummary();
        }
        finally { _fetchSlots.Release(); }
    }

    private void QueueSummary()
    {
        if (_summaryQueued || _closed) return;
        _summaryQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
        {
            _summaryQueued = false;
            if (_closed) return;
            UpdateFloatingSummary();
            UsageUpdated?.Invoke();
        });
    }

    private void StopSpinner()
    {
        _spinnerTimer?.Stop();
        _spinnerTimer = null;
    }

    private void StartRefreshTimer()
    {
        if (_refreshTimer != null) return; // idempotent — accounts can be added po Loaded
        _refreshTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _refreshTimer.Tick += async (_, _) =>
            await _refreshGate.TryRunAsync(RefreshUsageAsync);
        _refreshTimer.Start();
    }

    internal static bool ShouldShowFloatingError(string? error, UsageData? lastUsage) =>
        error is not null && lastUsage is null;

    private static string? GetAccountError(IUsageClient client) =>
        client.AccountKey != null && SharedErrors.TryGetValue(client.AccountKey, out var error)
            ? error : client.LastError;

    private void ApplyAccountUsageResult(int index, UsageData? usage)
    {
        var (client, panel, previous) = _accounts[index];
        var error = client.LastError ?? (usage == null ? "No usage data available" : null);
        if (client.AccountKey != null) SharedErrors[client.AccountKey] = error;
        if (error != null)
        {
            // Losing the login or switching accounts must not leave another account's figures on screen.
            if (usage == null && client.AccountService is ServiceType.Codex or ServiceType.Antigravity)
            {
                _accounts[index] = (client, panel, null);
                if (client.AccountKey != null) SharedUsage.Remove(client.AccountKey);
            }
            if (panel.Visibility == Visibility.Visible) panel.ShowErrorState(error);
            return;
        }

        usage!.ObservedAt ??= DateTimeOffset.UtcNow;
        var isNewSample = previous == null || previous.ObservedAt != usage.ObservedAt;
        // CLI usage has no stable account identifier; never mix partial data across CLI logins.
        var display = client.AccountService == ServiceType.Antigravity && client is not AntigravityCliClient
            ? QuotaDisplay.MergeMissing(usage, previous, DateTimeOffset.UtcNow) : usage;
        _accounts[index] = (client, panel, display);
        if (panel.Visibility == Visibility.Visible) panel.UpdateBars(display);
        if (isNewSample)
        {
            SettingsStore.Instance.RegisterKnownLabels(client.AccountService, usage);
            _historyStore.Append(client.AccountKey, usage);
            NotificationService.Instance.CheckAndNotify(client.AccountKey, usage);
        }
        if (client.AccountKey != null) SharedUsage[client.AccountKey] = display;
    }

    private async Task RefreshUsageAsync()
    {
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await RecoverMissingClaudeAccountAsync();

        var fetched = await RefreshVisibleAccountsAsync();
        if (_closed) return;
        Perf.Log($"refresh accounts: {stopwatch.ElapsedMilliseconds} ms ({fetched} fetched)");

        UpdateFloatingSummary();
        UsageUpdated?.Invoke();
        Perf.Log($"refresh total: {stopwatch.ElapsedMilliseconds} ms");
    }

    private async Task RecoverMissingClaudeAccountAsync()
    {
        if (!_initialAccountsLoaded || !SettingsStore.Instance.ShowClaude)
            return;

        List<AccountInfo> discovered;
        try
        {
            discovered = await DiscoverMissingClaudeAccountsAsync(
                _accounts.Select(account => account.Client), CredentialStore.LoadClaudeAccounts);
        }
        catch { return; }

        foreach (var account in discovered)
        {
            var client = new ClaudeApiClient(account);
            var placeholderIndex = _accounts.FindIndex(existing =>
                existing.Client.AccountService == ServiceType.Claude &&
                string.IsNullOrEmpty(existing.Client.CredentialPath));
            if (placeholderIndex >= 0)
            {
                var placeholder = _accounts[placeholderIndex];
                placeholder.Client.Dispose();
                _accounts[placeholderIndex] = (client, placeholder.Panel, null);
                placeholder.Panel.ShowLoadingState();
            }
            else
            {
                AppendAccountPanel(client);
                _accounts[^1].Panel.ShowLoadingState();
            }
        }
        if (discovered.Count > 0)
            ApplyTileVisibility();
    }

    internal static Task<List<AccountInfo>> DiscoverMissingClaudeAccountsAsync(
        IEnumerable<IUsageClient> clients, Func<List<AccountInfo>> loadAccounts)
    {
        if (clients.Any(client => client.AccountService == ServiceType.Claude &&
                !string.IsNullOrEmpty(client.CredentialPath)))
            return Task.FromResult(new List<AccountInfo>());
        return Task.Run(loadAccounts);
    }

    private const double DefaultColWidth = 170.0;

    // Hidden usage accounts do not issue quota requests.
    private static bool IsLazyFetchService(ServiceType service) =>
        service is ServiceType.Claude or ServiceType.Codex or ServiceType.Kimi or ServiceType.Grok or ServiceType.Antigravity;

    internal static bool ShouldFetchUsage(ServiceType service, bool isVisible) =>
        !IsLazyFetchService(service) || isVisible;

    private static bool ShouldFetchUsage(ServiceType service) =>
        service switch
        {
            ServiceType.Claude => SettingsStore.Instance.ShowClaude,
            ServiceType.Codex => SettingsStore.Instance.ShowCodex,
            ServiceType.Kimi => SettingsStore.Instance.ShowKimi,
            ServiceType.Grok => SettingsStore.Instance.ShowGrok,
            ServiceType.Antigravity => SettingsStore.Instance.ShowAntigravity,
            _ => true
        };

    internal static bool ShouldFetchWhenShown(
        bool isPrimary,
        ServiceType service,
        bool wasVisible,
        bool isVisible,
        bool _hasUsage) =>
        isPrimary &&
        IsLazyFetchService(service) &&
        !wasVisible &&
        isVisible;

    private void ApplyTileVisibility()
    {
        var settings = SettingsStore.Instance;
        double totalWidth = 0;

        foreach (var (client, panel, _) in _accounts)
        {
            bool show = client.AccountService switch
            {
                ServiceType.Claude => settings.ShowClaude,
                ServiceType.Codex => settings.ShowCodex,
                ServiceType.Kimi => settings.ShowKimi,
                ServiceType.Grok => settings.ShowGrok,
                ServiceType.Antigravity => settings.ShowAntigravity,
                _ => true
            };
            panel.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
            double configuredWidth = client.AccountService switch
            {
                ServiceType.Claude => settings.ClaudeWidth,
                ServiceType.Codex => settings.CodexWidth,
                ServiceType.Kimi => settings.KimiWidth,
                ServiceType.Grok => settings.GrokWidth,
                ServiceType.Antigravity => settings.AntigravityWidth,
                _ => DefaultColWidth
            };
            double w = AccountPanel.EffectiveTileWidth(client.AccountService, configuredWidth);
            panel.SetTileWidth(w);
            if (show) totalWidth += w;
        }

        ConfigureGit(settings.Git);
        if (GitExpanded.Visibility == Visibility.Visible) totalWidth += GitExpanded.Width;

        // If nothing is visible, keep one default-width surface so the window stays usable.
        _expandedWidth = (totalWidth > 0 ? totalWidth : DefaultColWidth) + ExpandedChromeWidth;
        if (!_isCollapsed)
            ApplyScaledWindowSize();
        if (IsLoaded)
            ClampAndApplyPosition(new Point(Left, Top));
        UpdateFloatingSummary();
    }

    internal void RefreshQuotaLanguage()
    {
        foreach (var (client, panel, _) in _accounts) panel.RefreshLanguage(GetAccountError(client));
        _lastFloatingSummarySignature = null;
        UpdateFloatingSummary();
    }

    private void OnLanguageChanged()
    {
        RefreshQuotaLanguage();
        RenderGit();
        if (_taskbarMode) UpdateTaskbarDragState();
        else CollapsedSurface.ToolTip = Ui.Pick("点击展开，按住可拖动", "Click to expand or drag to move");
    }

    private void OnVisibilityChanged()
    {
        Dispatcher.Invoke(() =>
        {
            var accountWasVisible = _accounts
                .Select(account => account.Panel.Visibility == Visibility.Visible)
                .ToArray();
            ApplyTileVisibility();

            // HiddenLimits se mohly změnit — překreslit Claude/Codex bary z cached usage.
            for (int i = 0; i < _accounts.Count; i++)
            {
                var (client, panel, lastUsage) = _accounts[i];
                bool isVisible = panel.Visibility == Visibility.Visible;
                if (isVisible)
                {
                    if (GetAccountError(client) is { } error) panel.ShowErrorState(error);
                    else if (lastUsage != null) panel.UpdateBars(lastUsage);
                }

                if (ShouldFetchWhenShown(
                        _isPrimary,
                        client.AccountService,
                        accountWasVisible[i],
                        isVisible,
                        lastUsage != null))
                {
                    QueueForceRefreshAccount(i);
                }
            }
            UpdateFloatingSummary();
        });
    }

    private void QueueForceRefreshAccount(int index)
    {
        if (!_visibilityRefreshInFlight.Add(index)) return;
        _ = ForceRefreshVisibleAccountAsync(index);
    }

    private async Task ForceRefreshVisibleAccountAsync(int index)
    {
        try
        {
            await ForceRefreshAccount(index);
        }
        catch
        {
        }
        finally
        {
            _visibilityRefreshInFlight.Remove(index);
        }
    }

    private void OnIncognitoChanged() => Dispatcher.Invoke(RenderGit);

    private void OnSharedUsageUpdated()
    {
        Dispatcher.Invoke(() =>
        {
            for (int i = 0; i < _accounts.Count; i++)
            {
                var (client, panel, _) = _accounts[i];
                if (client.AccountKey != null && SharedUsage.TryGetValue(client.AccountKey, out var usage))
                {
                    _accounts[i] = (client, panel, usage);
                    SettingsStore.Instance.RegisterKnownLabels(client.AccountService, usage);
                    panel.UpdateBars(usage);
                }
                if (GetAccountError(client) is { } error) panel.ShowErrorState(error);
            }

            UpdateFloatingSummary();
        });
    }

    private void StartTextTimer()
    {
        _textTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
        _textTimer.Tick += (_, _) =>
        {
            _ = RefreshGitAsync();
            RefreshVisibleText();
        };
        _textTimer.Start();
    }

    private void RefreshVisibleText()
    {
        if (!_closed && !_fullscreenMode)
        {
            ExpireDisplayedQuotas();
            RefreshCollapsedClocks(DateTimeOffset.UtcNow);
            foreach (var (_, panel, lastUsage) in _accounts)
                panel.RefreshText(lastUsage);
            UpdateFloatingSummary();
        }
    }

    private void ExpireDisplayedQuotas()
    {
        var now = DateTimeOffset.UtcNow;
        for (int i = 0; i < _accounts.Count; i++)
        {
            var (client, panel, data) = _accounts[i];
            if (data == null || client.AccountService is not (ServiceType.Antigravity or ServiceType.Codex)) continue;
            var current = QuotaDisplay.WithoutExpired(data, now);
            if (ReferenceEquals(current, data)) continue;
            _accounts[i] = (client, panel, current);
            if (client.AccountKey != null) SharedUsage[client.AccountKey] = current;
            if (GetAccountError(client) == null && panel.Visibility == Visibility.Visible) panel.UpdateBars(current);
        }
    }

    private void StartVisibilityTimer()
    {
        _visibilityTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _visibilityTimer.Tick += (_, _) => CheckVisibility();
        _visibilityTimer.Start();
    }

    private bool _visibilityCheckRunning;

    private async void CheckVisibility()
    {
        if (_visibilityCheckRunning) return;
        _visibilityCheckRunning = true;
        try
        {
            var myHwnd = new WindowInteropHelper(this).Handle;
            var fullscreen = await Task.Run(() => IsFullscreenOnMyMonitor(myHwnd));
            if (_closed) return;
            var taskbarVisible = !_taskbarMode || IsTaskbarVisible();

            if (fullscreen && !_fullscreenMode)
                EnterFullscreenMode();
            else if (!fullscreen && _fullscreenMode)
                ExitFullscreenMode();

            if (_taskbarMode && taskbarVisible && !_pointerCaptured)
                ApplyTaskbarPlacement();
            Visibility = fullscreen || !taskbarVisible ? Visibility.Hidden : Visibility.Visible;
        }
        finally
        {
            _visibilityCheckRunning = false;
        }
    }

    private void EnterFullscreenMode()
    {
        _fullscreenMode = true;
        _refreshTimer?.Stop();
        _textTimer?.Stop();
        _topMostEnforcer?.Pause();
    }

    private void ExitFullscreenMode()
    {
        _fullscreenMode = false;
        _ = RefreshGitAsync();
        RefreshVisibleText();
        _refreshTimer?.Start();
        _textTimer?.Start();
        _topMostEnforcer?.Resume();
    }

    private bool IsFullscreenOnMyMonitor(IntPtr myHwnd)
    {
        var foreground = GetForegroundWindow();
        if (foreground == IntPtr.Zero) return false;

        // Desktop/shell windows cover full screen but aren't "fullscreen apps"
        var cls = new System.Text.StringBuilder(256);
        GetClassName(foreground, cls, 256);
        if (cls.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "TaskListThumbnailWnd" or "MultitaskingViewFrame")
            return false;

        // Tool-window překryvy (typicky snímací nástroje, peek overlay) nejsou fullscreen aplikace.
        var fgExStyle = GetWindowLong(foreground, GWL_EXSTYLE);
        if ((fgExStyle & WS_EX_TOOLWINDOW) != 0) return false;

        var myMonitor = MonitorFromWindow(myHwnd, MONITOR_DEFAULTTONEAREST);
        var mi = new MONITORINFO { cbSize = (uint)Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(myMonitor, ref mi)) return false;

        var fgMonitor = MonitorFromWindow(foreground, MONITOR_DEFAULTTONEAREST);
        if (fgMonitor != myMonitor) return false;

        if (!GetWindowRect(foreground, out RECT fgRect)) return false;
        var mon = mi.rcMonitor;
        if (fgRect.Left > mon.Left || fgRect.Top > mon.Top ||
            fgRect.Right < mon.Right || fgRect.Bottom < mon.Bottom) return false;

        // Query the process only for a real fullscreen candidate. PIDs can be reused.
        GetWindowThreadProcessId(foreground, out uint pid);
        var now = Environment.TickCount64;
        if (_lastOverlayCheck.Pid == pid && now < _lastOverlayCheck.Until)
            return !_lastOverlayCheck.IsOverlay;
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById((int)pid);
            var overlay = OverlayProcessNames.Contains(process.ProcessName);
            _lastOverlayCheck = (pid, now + 30_000, overlay);
            return !overlay;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return true; // Keep the prior fullscreen behavior, but don't cache failed lookups.
        }
    }

    private async Task LoadLatestReleaseAsync()
    {
        _latestRelease = await Updater.CheckAsync();
    }

    private async Task UpdateAsync()
    {
        var info = await Updater.FreshCheckAsync();
        if (info == null || !UpdateSecurity.IsNewerVersion(info.Version, Updater.CurrentVersion)) return;
        Updater.LaunchUpdaterTerminal(info);
    }

    private const string RunRegistryKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunRegistryValue = "ClaudeUsageWidget";

    private static bool StartupEnabled()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKey);
        return !string.IsNullOrEmpty(key?.GetValue(RunRegistryValue) as string);
    }

    private static void SetStartup(bool enabled)
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunRegistryKey, writable: true);
        if (key == null) return;
        if (enabled)
        {
            var exe = Environment.ProcessPath;
            if (exe != null) key.SetValue(RunRegistryValue, $"\"{exe}\"");
        }
        else
        {
            key.DeleteValue(RunRegistryValue, throwOnMissingValue: false);
        }
    }

#if DEBUG
    private static void RemoveStartupIfThisExe()
    {
        using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunRegistryKey, writable: true);
        if (key == null) return;
        var value = key.GetValue(RunRegistryValue) as string;
        var thisExe = $"\"{Environment.ProcessPath}\"";
        if (string.Equals(value, thisExe, StringComparison.OrdinalIgnoreCase))
            key.DeleteValue(RunRegistryValue, throwOnMissingValue: false);
    }
#endif

    private async Task ForceRefreshAccount(int index)
    {
        if (!_isPrimary || index >= _accounts.Count) return;
        var (client, panel, _) = _accounts[index];
        if (!ShouldFetchUsage(client.AccountService)) return;

        panel.ShowLoadingState();
        UpdateFloatingSummary();
        StartSpinnerTimer();

        try { await FetchAccountAsync(index, client, true); }
        finally { StopSpinner(); }
    }

    private void OnRightClick(object sender, MouseButtonEventArgs e)
    {
        var settings = SettingsStore.Instance;
        var menu = new ContextMenuWindow { Owner = this };

        menu.AddCheckItem(Ui.Pick("开机自启", "Start with Windows"), StartupEnabled(), true, on => SetStartup(on));
        menu.AddCheckItem(Ui.Pick("隐身模式", "Incognito mode"), settings.IncognitoMode, true, on =>
        {
            settings.IncognitoMode = on;
            settings.Save();
            SettingsStore.RaiseIncognitoChanged();
        });
#if !DEBUG
        menu.AddCheckItem(Ui.Pick("桌面快捷方式", "Desktop shortcut"), DesktopShortcutExists(), true, on =>
        {
            if (on) CreateDesktopShortcut();
            else RemoveDesktopShortcut();
        });
#endif
        menu.AddSeparator();
        menu.AddItem(Ui.Pick("位置复位", "Reset position"), ResetFloatingPosition);
        menu.AddCheckItem(Ui.Pick("锁定当前位置", "Lock position"), settings.TaskbarPositionLocked, _taskbarMode,
            SetTaskbarPositionLocked);
        menu.AddSeparator();
        menu.AddCheckItem(Ui.Pick("悬浮窗模式", "Floating window"), !_taskbarMode, true,
            _ => SetTaskbarMode(false));
        menu.AddCheckItem(Ui.Pick("任务栏模式", "Taskbar mode"), _taskbarMode, true,
            _ => SetTaskbarMode(true));
        menu.AddSeparator();
        menu.AddCheckItem(Ui.Pick("缩放 80%", "Scale 80%"), settings.FloatingScalePercent == 80, true,
            _ => SetFloatingScalePercent(80));
        menu.AddCheckItem(Ui.Pick("缩放 100%", "Scale 100%"), settings.FloatingScalePercent == 100, true,
            _ => SetFloatingScalePercent(100));
        menu.AddCheckItem(Ui.Pick("缩放 120%", "Scale 120%"), settings.FloatingScalePercent == 120, true,
            _ => SetFloatingScalePercent(120));
        menu.AddSeparator();
        if (_latestRelease != null)
        {
            var isNewer = UpdateSecurity.IsNewerVersion(_latestRelease.Version, Updater.CurrentVersion);
            var label = !isNewer
                ? $"v{Updater.CurrentVersion}{Ui.Pick("(最新)", " (latest)")}"
                : $"{Ui.Pick("更新到", "Update to")} v{_latestRelease.Version}";
            menu.AddItem(label, () => _ = UpdateAsync());
            menu.AddSeparator();
        }
        menu.AddItem(Ui.Pick("打开设置", "Settings"), OpenSettings);
        menu.AddItem(Ui.Pick("English", "简体中文"), Ui.Toggle);
        menu.AddSeparator();
        menu.AddItem(Ui.Pick("退出", "Exit"), () => Application.Current.Shutdown());

        var clickPoint = e.GetPosition(this);
        menu.ShowAbove(Left + clickPoint.X, Top);
    }

    internal static string DesktopShortcutPath() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Desktop), "Claude Usage Widget.lnk");

    internal static bool DesktopShortcutExists() => File.Exists(DesktopShortcutPath());

    internal static void CreateDesktopShortcut()
    {
        var exePath = Environment.ProcessPath;
        if (exePath == null) return;
        var script = $"$ws = New-Object -ComObject WScript.Shell; $sc = $ws.CreateShortcut('{DesktopShortcutPath().Replace("'", "''")}'); $sc.TargetPath = '{exePath.Replace("'", "''")}'; $sc.Save()";
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = "powershell",
            Arguments = $"-NoProfile -WindowStyle Hidden -Command \"{script}\"",
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }

    internal static void RemoveDesktopShortcut()
    {
        var path = DesktopShortcutPath();
        if (File.Exists(path)) File.Delete(path);
    }

    private void OpenSettings()
    {
        if (_settingsWindow != null)
        {
            if (_settingsWindow.WindowState == WindowState.Minimized)
                _settingsWindow.WindowState = WindowState.Normal;
            _settingsWindow.Topmost = true;
            _settingsWindow.Activate();
            _settingsWindow.Topmost = false;
            return;
        }
        _settingsWindow = new SettingsWindow();
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
        _settingsWindow.Activate();
    }
}
