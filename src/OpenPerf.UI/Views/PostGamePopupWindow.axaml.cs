using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media.Transformation;
using Avalonia.Platform;
using Avalonia.Threading;
using OpenPerf.UI.Models;
using OpenPerf.UI.Services;
using OpenPerf.UI.ViewModels;
using ScottPlot;

namespace OpenPerf.UI.Views;

public sealed partial class PostGamePopupWindow : Window
{
    private PostGamePopupViewModel? _subscribedVm;
    private IDisposable? _topmostTimer;
    private bool _userMoved;

    public PostGamePopupWindow()
    {
        InitializeComponent();
        PlotThemeHelper.ConfigureChrome(MiniFpsPlot);
        DataContextChanged += OnWindowDataContextChanged;
        PropertyChanged += OnWindowPropertyChanged;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        PositionBottomRight();
        Opacity = 1;
        RenderTransform = TransformOperations.Parse("translateY(0px)");
        _topmostTimer = DispatcherTimer.RunOnce(() => Topmost = false, TimeSpan.FromMilliseconds(1200));
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            _userMoved = true;
            BeginMoveDrag(e);
        }
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == BoundsProperty && !_userMoved && IsVisible)
            Dispatcher.UIThread.Post(PositionBottomRight, DispatcherPriority.Render);
    }

    private void OnWindowDataContextChanged(object? sender, EventArgs e)
    {
        if (_subscribedVm is not null)
            _subscribedVm.TimelineChanged -= RenderMiniChart;

        _subscribedVm = DataContext as PostGamePopupViewModel;
        if (_subscribedVm is not null)
        {
            _subscribedVm.TimelineChanged += RenderMiniChart;
            RenderMiniChart();
        }
    }

    private void RenderMiniChart()
    {
        if (_subscribedVm is null)
            return;

        Plot plot = MiniFpsPlot.Plot;
        lock (plot.Sync)
            RebuildMiniChart(plot, _subscribedVm.Timeline);
        MiniFpsPlot.Refresh();
        if (!_userMoved && IsVisible)
            Dispatcher.UIThread.Post(PositionBottomRight, DispatcherPriority.Render);
    }

    private void RebuildMiniChart(Plot plot, LoadedSessionData? timeline)
    {
        plot.Clear();
        PlotThemeHelper.ApplyDarkTheme(plot);
        plot.Axes.Right.IsVisible = false;
        plot.Axes.Top.IsVisible = false;
        plot.Axes.Left.MinimumSize = 42;
        plot.Axes.Bottom.MinimumSize = 22;
        plot.Layout.Frameless(false);

        if (timeline is { HasFrameData: true } data)
        {
            var (_, xs, ys) = PlotThemeHelper.AddFiniteScatter(
                plot,
                data.FrameTimesSeconds,
                data.InstantFps,
                PlotThemeHelper.InstantFpsColor,
                string.Empty,
                plot.Axes.Left,
                1.4f,
                maxRenderPoints: 600);
            plot.HideLegend();
            plot.Font.Automatic();
            double maxX = xs.Length > 0 ? xs[^1] : 10.0;
            double maxY = 0;
            foreach (double y in ys)
                maxY = Math.Max(maxY, y);
            PlotThemeHelper.ApplyNonNegativeBounds(plot, maxX, maxY);
        }

    }

    public void PositionBottomRight()
    {
        Screen? screen = Screens.ScreenFromVisual(this) ?? Screens.Primary;
        if (screen is null)
            return;

        Avalonia.PixelRect work = screen.WorkingArea;
        double scale = RenderScaling > 0 ? RenderScaling : screen.Scaling;
        int margin = (int)Math.Round(18 * scale);

        double logicalWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        double logicalHeight = Bounds.Height > 0 ? Bounds.Height : 440;
        int pxWidth = (int)Math.Ceiling(logicalWidth * scale);
        int pxHeight = (int)Math.Ceiling(logicalHeight * scale);

        int x = Math.Max(work.X + margin, work.Right - pxWidth - margin);
        int y = Math.Max(work.Y + margin, work.Bottom - pxHeight - margin);
        Position = new PixelPoint(x, y);
    }

    protected override void OnClosed(EventArgs e)
    {
        _topmostTimer?.Dispose();
        _topmostTimer = null;
        if (_subscribedVm is not null)
        {
            _subscribedVm.TimelineChanged -= RenderMiniChart;
            _subscribedVm = null;
        }
        DataContext = null;
        lock (MiniFpsPlot.Plot.Sync)
            MiniFpsPlot.Plot.Dispose();
        base.OnClosed(e);
    }
}
