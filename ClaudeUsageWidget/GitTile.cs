using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeUsageWidgetProvider;

public sealed class GitTile : Border
{
    private static readonly Brush Purple = Frozen(142, 91, 223);
    private static readonly Brush Muted = Frozen(173, 179, 202);
    private static readonly Brush Surface = Frozen(30, 33, 47);
    private readonly TextBlock _title = Text("Git", 11, Muted);
    private readonly TextBlock _summary = Text("", 12, Brushes.White);
    private readonly TextBlock _details = Text("", 11, Brushes.LightGray);
    private readonly TextBlock _count = Text("…", 11, Brushes.White);
    private readonly Popup _popup;
    private GitWorkspace? _workspace;
    private bool _private;
    private bool _english;

    public GitTile()
    {
        Visibility = Visibility.Collapsed;
        Cursor = Cursors.Hand;
        CornerRadius = new CornerRadius(9);
        Background = Surface;
        Padding = new Thickness(7, 0, 7, 0);
        _summary.FontWeight = FontWeights.SemiBold;
        var header = new DockPanel();
        var badge = new Border
        {
            Background = Purple,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(6, 1, 6, 1),
            Margin = new Thickness(4, 0, 0, 0),
            Child = _count
        };
        DockPanel.SetDock(badge, Dock.Right);
        header.Children.Add(badge);
        header.Children.Add(new System.Windows.Shapes.Path
        {
            Data = Geometry.Parse("M3,4 L3,12 M3,9 C3,6 12,10 12,4 M1,2 A2,2 0 1 0 5,2 A2,2 0 1 0 1,2 M10,2 A2,2 0 1 0 14,2 A2,2 0 1 0 10,2 M1,14 A2,2 0 1 0 5,14 A2,2 0 1 0 1,14"),
            Stroke = Brushes.Plum,
            StrokeThickness = 1.4,
            Margin = new Thickness(0, 0, 5, 0),
            VerticalAlignment = VerticalAlignment.Center
        });
        header.Children.Add(_title);
        Child = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { header, _summary, _details } };
        _popup = new Popup
        {
            PlacementTarget = this,
            Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = PlaceDetails,
            StaysOpen = false,
            AllowsTransparency = true
        };
        _popup.Closed += (_, _) => { _popup.Child = null; ToolTipService.SetIsEnabled(this, true); };
        IsVisibleChanged += (_, _) => { if (!IsVisible) _popup.IsOpen = false; };
    }

    // Center above the tile, flip below near the top and let WPF slide along the monitor edge.
    internal static CustomPopupPlacement[] PlaceDetails(Size popup, Size tile, Point offset)
    {
        double left = (tile.Width - popup.Width) / 2 + offset.X;
        return [
            new(new Point(left, -popup.Height - 8 + offset.Y), PopupPrimaryAxis.Horizontal),
            new(new Point(left, tile.Height + 8 + offset.Y), PopupPrimaryAxis.Horizontal)
        ];
    }

    internal void Render(int folderCount, GitWorkspace? workspace, bool privateMode, bool compact)
    {
        Visibility = folderCount == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (folderCount == 0 || _private != privateMode || _english != Ui.English) _popup.IsOpen = false;
        _english = Ui.English;
        _workspace = workspace;
        _private = privateMode;
        var first = workspace?.Repositories.FirstOrDefault();
        var name = privateMode || first == null ? $"Git · {folderCount} {Ui.Pick("库", "repos")}" : first.DisplayName;
        _title.Text = folderCount > 1 && first != null && !privateMode ? $"{name} +{folderCount - 1}" : name;
        _count.Text = workspace?.Badge ?? "…";
        _summary.FontSize = compact ? 12 : 14;
        var arrows = workspace == null ? "" : GitRevision.Arrows(workspace.Ahead, workspace.Behind);
        var summary = workspace?.Summary ?? Ui.Pick("读取中…", "Reading…");
        _summary.Text = arrows.Length > 0 ? $"{summary}  {arrows}" : summary;
        _summary.Foreground = workspace?.Incomplete == true || workspace?.Conflicts > 0 ? Brushes.Salmon :
            workspace?.Pending == 0 ? Brushes.LightGreen : Brushes.White;
        _details.Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
        _details.Text = workspace?.Description ?? "";
        var names = privateMode || workspace == null ? name : string.Join("\n", workspace.Repositories.Select(r =>
            $"{r.DisplayName} / {r.Status?.Branch}  ·  {Ui.Status(r.Status?.SyncText ?? r.Error)}"));
        ToolTip = $"{names}\n{_summary.Text}\n{_details.Text}\n{Ui.Pick("箭头基于本地跟踪分支 · 点击查看明细", "Arrows use local refs · Click for details")}";
        if (_popup.IsOpen && _popup.Child is GitDetails details) details.Render(workspace, privateMode);
    }

    protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        // Open on release so the matching mouse-up cannot dismiss the popup.
        e.Handled = true;
        CaptureMouse();
    }

    internal void OpenDetails()
    {
        if (_popup.IsOpen || !IsVisible) return;
        ToolTipService.SetIsEnabled(this, false);
        _popup.Child = CreateDetails();
        _popup.IsOpen = true;
    }

    internal void RefreshOpenDetails(string[] folders)
    {
        if (_popup.IsOpen && _popup.Child is GitDetails details) details.RefreshIfSelected(folders);
    }

    internal GitDetails CreateDetails()
    {
        var details = new GitDetails();
        details.Render(_workspace, _private);
        details.CloseDetails.Click += (_, _) => _popup.IsOpen = false;
        details.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape) _popup.IsOpen = false;
        };
        return details;
    }

    private static TextBlock Text(string text, double size, Brush color) => new()
    {
        Text = text,
        FontSize = size,
        Foreground = color,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis
    };

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}
