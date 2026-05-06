using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace DesktopHost;

public partial class MainWindow : Window
{
    public event EventHandler? TogglePanelRequested;

    public MainWindow()
    {
        InitializeComponent();
        Loaded += (_, _) => PositionInitialWindow();
    }

    public void SetPanelOpen(bool isOpen)
    {
        if (OrbBorder.Effect is DropShadowEffect effect)
        {
            effect.BlurRadius = isOpen ? 36 : 28;
            effect.Opacity = isOpen ? 1.0 : 0.8;
        }

        OrbBorder.BorderBrush = isOpen
            ? new SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 255, 255, 255))
            : new SolidColorBrush(System.Windows.Media.Color.FromArgb(102, 255, 255, 255));
    }

    public void ApplyBallSize(double size)
    {
        Width = size;
        Height = size;
        OrbBorder.CornerRadius = new CornerRadius(size / 2);

        if (OrbBorder.Effect is DropShadowEffect effect)
        {
            effect.BlurRadius = Math.Max(20, size * 0.38);
        }

        SnapToEdge();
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
