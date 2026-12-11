using Avalonia;
using Avalonia.Controls;
using ScottPlot;
using ScottPlot.Avalonia;
using ScottPlot.Plottables;

namespace OpenPerf.UI.Services;

/// <summary>Shared ScottPlot dark-theme configuration, finite scatter plotting, and synchronized crosshair utilities.</summary>
public static class PlotThemeHelper
{
    public static readonly Color BgFigure = Color.FromHex("#161618");
    public static readonly Color BgData = Color.FromHex("#1E1E22");
    public static readonly Color GridMajor = Color.FromHex("#2A2A32");
    public static readonly Color GridMinor = Color.FromHex("#222228");
    public static readonly Color BorderFrame = Color.FromHex("#2C2C34");
    public static readonly Color AxisText = Color.FromHex("#9CA1B0");
    public static readonly Color TitleText = Color.FromHex("#F0F1F5");
    public static readonly Color LegendBg = Color.FromHex("#D818181C");
    public static readonly Color LegendFont = Color.FromHex("#E2E4EB");
    public static readonly Color FrameTimeColor = Color.FromHex("#3B82F6");
    public static readonly Color InstantFpsColor = Color.FromHex("#22D3EE");
    public static readonly Color GpuPowerColor = Color.FromHex("#F59E0B");
    public static readonly Color CpuPowerColor = Color.FromHex("#A78BFA");
    public static readonly Color BatteryPowerColor = Color.FromHex("#10B981");
    public static readonly Color CumulativeEnergyColor = Color.FromHex("#FB7185");
    public static readonly Color CrosshairColor = Color.FromHex("#94A3B8");

    public static AxisLimits ApplyNonNegativeBounds(
        Plot plot,
        double dataMaxX,
        double dataMaxY,
        bool capAtHundred = false)
    {
        double xMax = double.IsFinite(dataMaxX) && dataMaxX > 0 ? dataMaxX : 10.0;
        double yTop = capAtHundred
            ? 105.0
            : (double.IsFinite(dataMaxY) && dataMaxY > 0 ? Math.Max(10.0, dataMaxY * 1.08) : 100.0);
        double boundaryTop = capAtHundred ? 105.0 : Math.Max(yTop, yTop * 1.15);

        var initialLimits = new AxisLimits(0, xMax * 1.01, 0, yTop);
        var maxBoundary = new AxisLimits(0, xMax * 1.02, 0, boundaryTop);

        plot.Axes.Rules.Clear();
        plot.Axes.Rules.Add(new ScottPlot.AxisRules.MaximumBoundary(plot.Axes.Bottom, plot.Axes.Left, maxBoundary));
        plot.Axes.Rules.Add(new ScottPlot.AxisRules.MinimumSpan(plot.Axes.Bottom, plot.Axes.Left, Math.Min(0.5, xMax * 0.05), 1.0));
        plot.Axes.SetLimits(initialLimits);
        return initialLimits;
    }

    public static void ConfigureChrome(AvaPlot avaPlot)
    {
        avaPlot.UserInputProcessor.DoubleLeftClickBenchmark(false);
        ApplyDarkTheme(avaPlot.Plot);
    }

    public static void ApplyDarkTheme(Plot plot)
    {
        plot.FigureBackground.Color = BgFigure;
        plot.DataBackground.Color = BgData;

        plot.Grid.MajorLineColor = GridMajor;
        plot.Grid.MinorLineColor = GridMinor;
        plot.Grid.MajorLineWidth = 1;

        plot.Axes.Color(AxisText);
        plot.Axes.FrameColor(BorderFrame);
        plot.Axes.Left.MinimumSize = 68;
        plot.Axes.Right.MinimumSize = 68;

        plot.Legend.BackgroundColor = LegendBg;
        plot.Legend.OutlineColor = BorderFrame;
        plot.Legend.FontColor = LegendFont;
        plot.Legend.ShadowColor = Colors.Transparent;
        plot.Legend.Alignment = Alignment.UpperRight;
    }

    public static (Scatter Scatter, double[] Xs, double[] Ys) AddFiniteScatter(
        Plot plot,
        double[] xs,
        double[] ys,
        Color color,
        string legendText,
        IYAxis yAxis,
        float lineWidth = 1.6f,
        int maxRenderPoints = 6000)
    {
        int count = Math.Min(xs.Length, ys.Length);
        double[] finalX = xs, finalY = ys;
        int finite = 0;
        if (xs.Length == ys.Length && count <= maxRenderPoints)
        {
            while (finite < count && double.IsFinite(xs[finite]) && double.IsFinite(ys[finite]))
                finite++;
        }
        if (finite != count || xs.Length != ys.Length)
        {
            var cleanX = new List<double>(Math.Min(count, maxRenderPoints));
            var cleanY = new List<double>(Math.Min(count, maxRenderPoints));
            for (int i = 0; i < count; i++)
            {
                if (double.IsFinite(xs[i]) && double.IsFinite(ys[i]))
                {
                    cleanX.Add(xs[i]);
                    cleanY.Add(ys[i]);
                }
            }
            (finalX, finalY) = cleanX.Count > maxRenderPoints && maxRenderPoints >= 4
                ? DownsampleMinMax(cleanX, cleanY, maxRenderPoints / 2)
                : (cleanX.ToArray(), cleanY.ToArray());
        }

        Scatter scatter = plot.Add.Scatter(finalX, finalY, color);
        scatter.MarkerSize = 0;
        scatter.LineWidth = lineWidth;
        scatter.LegendText = legendText;
        scatter.Axes.YAxis = yAxis;
        return (scatter, finalX, finalY);
    }

    private static (double[] Xs, double[] Ys) DownsampleMinMax(List<double> xs, List<double> ys, int bucketCount)
    {
        int n = xs.Count;
        double minX = xs[0];
        double maxX = xs[n - 1];
        double span = maxX - minX;
        var outX = new List<double>(bucketCount * 2);
        var outY = new List<double>(bucketCount * 2);

        if (span <= 0)
        {
            int step = Math.Max(1, n / (bucketCount * 2));
            for (int i = 0; i < n; i += step)
            {
                outX.Add(xs[i]);
                outY.Add(ys[i]);
            }
            return (outX.ToArray(), outY.ToArray());
        }

        int bucketStart = 0;
        for (int b = 0; b < bucketCount && bucketStart < n; b++)
        {
            double bucketEnd = b == bucketCount - 1 ? double.PositiveInfinity : minX + span * (b + 1) / bucketCount;
            int minIdx = bucketStart;
            int maxIdx = bucketStart;
            int i = bucketStart;
            while (i < n && xs[i] <= bucketEnd)
            {
                if (ys[i] < ys[minIdx]) minIdx = i;
                if (ys[i] > ys[maxIdx]) maxIdx = i;
                i++;
            }

            if (i > bucketStart)
            {
                if (minIdx == maxIdx)
                {
                    outX.Add(xs[minIdx]);
                    outY.Add(ys[minIdx]);
                }
                else if (minIdx < maxIdx)
                {
                    outX.Add(xs[minIdx]);
                    outY.Add(ys[minIdx]);
                    outX.Add(xs[maxIdx]);
                    outY.Add(ys[maxIdx]);
                }
                else
                {
                    outX.Add(xs[maxIdx]);
                    outY.Add(ys[maxIdx]);
                    outX.Add(xs[minIdx]);
                    outY.Add(ys[minIdx]);
                }
            }
            bucketStart = i;
        }

        return (outX.ToArray(), outY.ToArray());
    }

    public static Crosshair AddSyncedCrosshair(Plot plot)
    {
        Crosshair ch = plot.Add.Crosshair(0, 0);
        ch.IsVisible = false;
        ch.LineColor = CrosshairColor;
        ch.LineWidth = 1;
        ch.LinePattern = LinePattern.Dotted;
        ch.HorizontalLine.IsVisible = false;
        return ch;
    }

    public static double GetPlotXCoordinate(AvaPlot avaPlot, Point pointerPosition)
    {
        float scale = avaPlot.DisplayScale > 0
            ? avaPlot.DisplayScale
            : (float)(TopLevel.GetTopLevel(avaPlot)?.RenderScaling ?? 1.0);
        Coordinates coords = avaPlot.Plot.GetCoordinates(
            new Pixel((float)pointerPosition.X * scale, (float)pointerPosition.Y * scale));
        return coords.X;
    }

    public static int FindNearestIndex(double[] sortedSeconds, double target)
    {
        if (sortedSeconds.Length == 0)
            return -1;

        int idx = Array.BinarySearch(sortedSeconds, target);
        if (idx >= 0)
            return idx;

        int next = ~idx;
        if (next == 0)
            return 0;
        if (next >= sortedSeconds.Length)
            return sortedSeconds.Length - 1;

        return Math.Abs(sortedSeconds[next] - target) < Math.Abs(target - sortedSeconds[next - 1])
            ? next
            : next - 1;
    }
}
