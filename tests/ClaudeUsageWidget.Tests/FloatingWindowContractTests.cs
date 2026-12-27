using Xunit;
using System.Reflection;
using System.Windows;
using System.Windows.Media;
using ClaudeUsageWidgetProvider;

namespace ClaudeUsageWidget.Tests;

public sealed class FloatingWindowContractTests
{
    [Fact]
    public void MainWindow_ExposesExpandedAndCollapsedSurfaces()
    {
        var xaml = ReadSource("ClaudeUsageWidget", "MainWindow.xaml");
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.Contains("x:Name=\"ExpandedSurface\"", xaml);
        Assert.Contains("x:Name=\"CollapsedSurface\"", xaml);
        Assert.Contains("x:Name=\"CollapsedAccountsPanel\"", xaml);
        Assert.Contains("x:Name=\"CollapseButton\"", xaml);
        Assert.DoesNotContain("x:Name=\"OrbRing\"", xaml);
        Assert.DoesNotContain("x:Name=\"OrbText\"", xaml);
        Assert.Contains("OnFloatingMouseLeftButtonDown", xaml);
        Assert.Contains("OnFloatingMouseMove", xaml);
        Assert.Contains("OnFloatingMouseLeftButtonUp", xaml);
        Assert.Contains("private void SetCollapsed(bool collapsed", source);
        Assert.Contains("CreateCollapsedAccountGroup", source);
        Assert.Contains("_taskbarMode ? TaskbarAccountWidth : CollapsedAccountWidth", source);
        Assert.Contains("CreateQuotaGauge(\"5h\"", source);
        Assert.Contains("UsageFormat.ShortWindowLabelZh(weeklyLimit.Label)", source);
        Assert.Contains("UsageFormat.ShortWindowLabelZh(slotLimit.Label)", source);
        Assert.Contains("CreateQuotaGaugeTooltip", source);
        Assert.Contains("UsageFormat.FormatQuotaTooltip", source);
        Assert.Contains(
            "panel.RefreshText(lastUsage);\n            UpdateFloatingSummary();",
            source.Replace("\r\n", "\n"));
        Assert.DoesNotContain("SelectMany(account => account.LastUsage!.Limits)", source);
        Assert.DoesNotContain("StartTrayWatchTimer();", source);
        Assert.DoesNotContain("SetTaskbarHeight();", source);
    }

    [Fact]
    public void Startup_CreatesOnlyOneMainWindow()
    {
        var program = ReadSource("ClaudeUsageWidget", "Program.cs");

        Assert.Equal(1, CountOccurrences(program, "new MainWindow("));
        Assert.DoesNotContain("Shell_SecondaryTrayWnd", program);
        Assert.DoesNotContain("secondaryWindows", program);
        Assert.DoesNotContain("EnumWindows(", program);
    }

    [Fact]
    public void AuxiliaryWindows_UseWorkAreaAwarePlacement()
    {
        var popup = ReadSource("ClaudeUsageWidget", "PopupWindow.xaml.cs");
        var menu = ReadSource("ClaudeUsageWidget", "ContextMenuWindow.xaml.cs");

        Assert.Contains("FloatingWindowPlacement.PlaceAdjacent", popup);
        Assert.Contains("FloatingWindowPlacement.PlaceAdjacent", menu);
        Assert.DoesNotContain("Top = widgetTop - height - 4", popup);
        Assert.DoesNotContain("Top = y - ActualHeight - 4", menu);
    }

    [Fact]
    public void ObsoleteTaskbarPositioning_IsNotExposedAtRuntime()
    {
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");
        var readme = ReadSource("README.md");

        Assert.DoesNotContain("StartTrayWatchTimer();", main);
        Assert.DoesNotContain("SetTaskbarHeight();", main);
        Assert.DoesNotContain("自动避让应用图标", main);
        Assert.DoesNotContain("◀ 向左移", main);
        Assert.DoesNotContain("向右移 ▶", main);
        Assert.DoesNotContain("WidgetOffsetX", settings);
        Assert.DoesNotContain("AutoAvoidApps", settings);
        Assert.Contains("draggable floating window", readme, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("collapse", readme, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void FullscreenCheck_CapturesWindowHandleOnUiThread()
    {
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.Contains("Task.Run(() => IsFullscreenOnMyMonitor(myHwnd))", main);
        Assert.Contains("private bool IsFullscreenOnMyMonitor(IntPtr myHwnd)", main);
        Assert.DoesNotContain("private bool IsFullscreenOnMyMonitor()", main);
    }

    [Fact]
    public void CollapsedCodexLogo_ReusesOfficialVectorLogo()
    {
        var logo = AccountPanel.CreateServiceLogo(ServiceType.Codex);
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");

        Assert.IsType<DrawingImage>(logo);
        Assert.Contains("Source = AccountPanel.CreateServiceLogo(service)", main);
        Assert.DoesNotContain("ServiceType.Codex => \"codex-logo.png\"", main);
    }

    [Fact]
    public void FloatingWindow_OffersPersistentWholeWidgetScaleChoices()
    {
        var xaml = ReadSource("ClaudeUsageWidget", "MainWindow.xaml");
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");

        Assert.Contains("x:Name=\"FloatingScaleTransform\"", xaml);
        Assert.Contains("SetFloatingScalePercent", main);
        Assert.Contains("缩放 80%", main);
        Assert.Contains("缩放 100%", main);
        Assert.Contains("缩放 120%", main);
        Assert.Contains("FloatingScalePercent", settings);
        Assert.Contains("key.SetValue(\"FloatingScalePercent\"", settings);
    }

    [Theory]
    [InlineData(92, 80, 73.6)]
    [InlineData(104, 100, 104)]
    [InlineData(232, 120, 278.4)]
    public void FloatingWindow_ScalesPhysicalDimensions(
        double logicalDimension,
        int scalePercent,
        double expected)
    {
        var method = typeof(MainWindow).GetMethod(
            "ScaleDimension",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        Assert.NotNull(method);
        var actual = (double)method.Invoke(null, [logicalDimension, scalePercent])!;
        Assert.Equal(expected, actual, precision: 6);
    }

    [Fact]
    public void FloatingWindow_CanSwitchBetweenFloatingAndTaskbarModes()
    {
        var main = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var settings = ReadSource("ClaudeUsageWidget", "SettingsStore.cs");

        Assert.Contains("SetTaskbarMode", main);
        Assert.Contains("悬浮窗模式", main);
        Assert.Contains("任务栏模式", main);
        Assert.Contains("FindWindow(\"Shell_TrayWnd\"", main);
        Assert.Contains("IsTaskbarVisible", main);
        Assert.Contains("if (_taskbarMode) return;", main);
        Assert.Contains("SetWindowPos(myHwnd, IntPtr.Zero, posXPx, posYPx", main);
        Assert.Contains("SwpNoSize | SwpNoActivate | SwpNoZOrder", main);
        Assert.Contains("_taskbarAnchorTop = placement.Top;", main);
        Assert.DoesNotContain("TaskbarVerticalNudge", main);
        Assert.Contains("_visibilityTimer.Tick += (_, _) => CheckVisibility();", main);
        Assert.Contains("if (_taskbarMode && taskbarVisible && !_pointerCaptured)\n                ApplyTaskbarPlacement();",
            main.Replace("\r\n", "\n"));
        Assert.Contains("args.ClickCount != 2", main);
        Assert.Contains("ForceRefreshAccount(index)", main);
        Assert.Contains("SaveTaskbarPositionOffset", main);
        Assert.Contains("Cursors.SizeAll", main);
        Assert.Contains("public bool TaskbarMode", settings);
        Assert.Contains("TaskbarOffsetX", settings);
        Assert.Contains("TaskbarOffsetY", settings);
        Assert.Contains("TaskbarPositionLocked", settings);
        Assert.Contains("SetTaskbarPositionLocked", main);
        Assert.Contains("UpdateTaskbarDragState", main);
        Assert.Contains("if (_taskbarMode && SettingsStore.Instance.TaskbarPositionLocked)", main);
        Assert.Contains(
            "private void ApplyScaledWindowSize()\n    {\n        if (_taskbarMode)\n        {\n            ApplyTaskbarPlacement();",
            main.Replace("\r\n", "\n"));
        Assert.Contains(
            "private void ResetFloatingPosition()\n    {\n        if (_taskbarMode)\n        {\n            var settings = SettingsStore.Instance;",
            main.Replace("\r\n", "\n"));
        Assert.Contains("key.SetValue(\"TaskbarMode\"", settings);
        Assert.Contains("key.SetValue(\"TaskbarPositionLocked\"", settings);
    }

    [Fact]
    public void FloatingSummary_DoesNotRebuildIdenticalQuotaVisualsDuringRefresh()
    {
        var source = ReadSource("ClaudeUsageWidget", "MainWindow.xaml.cs");
        var guard = source.IndexOf("if (signature == _lastFloatingSummarySignature)",
            StringComparison.Ordinal);
        var clear = source.IndexOf("CollapsedAccountsPanel.Children.Clear();",
            StringComparison.Ordinal);

        Assert.True(guard >= 0, "Missing unchanged-summary guard.");
        Assert.True(clear >= 0, "Missing collapsed panel rebuild.");
        Assert.True(guard < clear, "The unchanged-summary guard must run before clearing visuals.");
        Assert.Contains("BuildFloatingSummarySignature", source);
    }

    [Fact]
    public void TaskbarSummaryRefresh_DoesNotClampWindowIntoDesktopWorkArea()
    {
        var method = typeof(MainWindow).GetMethod(
            "ShouldClampAfterSummaryUpdate",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        Assert.NotNull(method);
        Assert.False((bool)method.Invoke(null, [true])!);
        Assert.True((bool)method.Invoke(null, [false])!);
    }

    [Fact]
    public void TaskbarPlacement_ReappliesOnlyWhenGeometryChanges()
    {
        var method = typeof(MainWindow).GetMethod(
            "TaskbarPlacementChanged",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);

        Assert.NotNull(method);
        Assert.False((bool)method.Invoke(null,
            [new Point(100, 200), new Size(420, 48), 1d,
             new Point(100, 200), new Size(420, 48), 1d])!);
        Assert.True((bool)method.Invoke(null,
            [new Point(100, 200), new Size(420, 48), 1d,
             new Point(101, 200), new Size(420, 48), 1d])!);
        Assert.True((bool)method.Invoke(null,
            [new Point(double.NaN, double.NaN), new Size(420, 48), 1d,
             new Point(100, 200), new Size(420, 48), 1d])!);
    }

    private static int CountOccurrences(string source, string value)
    {
        var count = 0;
        var offset = 0;
        while ((offset = source.IndexOf(value, offset, StringComparison.Ordinal)) >= 0)
        {
            count++;
            offset += value.Length;
        }
        return count;
    }

    private static string ReadSource(params string[] pathParts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null &&
               !File.Exists(Path.Combine(directory.FullName, "ClaudeUsageWidget.sln")))
            directory = directory.Parent;

        var root = directory?.FullName
            ?? throw new DirectoryNotFoundException("Repository root not found.");
        return File.ReadAllText(Path.Combine([root, .. pathParts]));
    }
}
