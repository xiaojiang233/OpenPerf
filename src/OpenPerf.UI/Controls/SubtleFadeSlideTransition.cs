using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Media;
using Avalonia.Styling;

namespace OpenPerf.UI.Controls;

/// <summary>Smooth, leak-free cross-fade with a subtle vertical lift for page and tab transitions.</summary>
public sealed class SubtleFadeSlideTransition : IPageTransition
{
    public TimeSpan Duration { get; set; } = TimeSpan.FromMilliseconds(220);
    public double SlideOffset { get; set; } = 12;

    public async Task Start(Visual? from, Visual? to, bool forward, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return;

        var tasks = new List<Task>(2);

        if (from is not null)
        {
            var fadeOut = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(Math.Max(80, Duration.TotalMilliseconds * 0.5)),
                Easing = new QuadraticEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0d), Setters = { new Setter(Visual.OpacityProperty, 1d) } },
                    new KeyFrame { Cue = new Cue(1d), Setters = { new Setter(Visual.OpacityProperty, 0d) } }
                }
            };
            tasks.Add(fadeOut.RunAsync(from, cancellationToken));
        }

        if (to is not null)
        {
            double startY = forward ? SlideOffset : -SlideOffset;
            to.Opacity = 0;
            to.RenderTransform = new TranslateTransform(0, startY);

            var enter = new Animation
            {
                Duration = Duration,
                Easing = new CubicEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame
                    {
                        Cue = new Cue(0d),
                        Setters =
                        {
                            new Setter(Visual.OpacityProperty, 0d),
                            new Setter(TranslateTransform.YProperty, startY)
                        }
                    },
                    new KeyFrame
                    {
                        Cue = new Cue(1d),
                        Setters =
                        {
                            new Setter(Visual.OpacityProperty, 1d),
                            new Setter(TranslateTransform.YProperty, 0d)
                        }
                    }
                }
            };
            tasks.Add(enter.RunAsync(to, cancellationToken));
        }

        try
        {
            if (tasks.Count > 0)
                await Task.WhenAll(tasks);
        }
        finally
        {
            if (from is not null)
            {
                from.Opacity = 1d;
                from.RenderTransform = null;
            }
            if (to is not null)
            {
                to.Opacity = 1d;
                to.RenderTransform = null;
            }
        }
    }
}
