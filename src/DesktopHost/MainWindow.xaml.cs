using System.Windows;
using System.ComponentModel;
using System.Windows.Input;
using System.Windows.Media;
using DesktopHost.Services;

namespace DesktopHost;

public partial class MainWindow : Window
{
    private bool _allowClose;

    public event EventHandler? TogglePanelRequested;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) =>
        {
            WindowRegionHelper.ApplyEllipseRegion(this);
            PositionInitialWindow();
            KeepAboveOtherWindows();
        };
        SourceInitialized += (_, _) =>
        {
            WindowSwitcherVisibilityHelper.HideFromSwitcher(this);
            KeepAboveOtherWindows();
        };
        SizeChanged += (_, _) => WindowRegionHelper.ApplyEllipseRegion(this);
    }

    public void AllowClose()
    {
        _allowClose = true;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!_allowClose)
        {
            e.Cancel = true;
            Show();
            WindowSwitcherVisibilityHelper.HideFromSwitcher(this);
            KeepAboveOtherWindows();
            return;
        }

        base.OnClosing(e);
    }

    public void SetPanelOpen(bool isOpen)
    {
        OrbBorder.BorderBrush = isOpen
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(70, 255, 255, 255))
            : System.Windows.Media.Brushes.Transparent;
        OrbBorder.BorderThickness = isOpen
            ? new Thickness(1)
            : new Thickness(0);
    }

    public void ApplyBallSize(double size)
    {
        Width = size;
        Height = size;
        OrbBorder.Margin = new Thickness(Math.Max(2, size * 0.045));
        OrbBorder.CornerRadius = new CornerRadius(Math.Max(1, (size - (OrbBorder.Margin.Left * 2)) / 2));
        WindowRegionHelper.ApplyEllipseRegion(this);

        SnapToEdge();
        KeepAboveOtherWindows();
    }

    public void KeepAboveOtherWindows()
    {
        WindowZOrderHelper.KeepTopmost(this);
    }

    public bool IsActuallyTopmost()
    {
        return WindowZOrderHelper.IsTopmost(this);
    }

    private void HandleSurfaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var beforeLeft = Left;
        var beforeTop = Top;

        try
        {
            DragMove();
        }
        catch
        {
            return;
        }

        SnapToEdge();

        var distance = Math.Abs(Left - beforeLeft) + Math.Abs(Top - beforeTop);
        if (distance < 3)
        {
            TogglePanelRequested?.Invoke(this, EventArgs.Empty);
        }
    }

    private void PositionInitialWindow()
    {
        var area = SystemParameters.WorkArea;
        Left = area.Right - Width - 28;
        Top = area.Top + area.Height * 0.24;
    }

    private void SnapToEdge()
    {
        var area = SystemParameters.WorkArea;
        var snapMargin = 18d;
        var middleX = Left + Width / 2;
        Left = middleX < area.Left + area.Width / 2
            ? area.Left + snapMargin
            : area.Right - Width - snapMargin;
        Top = Math.Clamp(Top, area.Top + snapMargin, area.Bottom - Height - snapMargin);
    }
}
