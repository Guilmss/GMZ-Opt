using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace GMZOpt.Views.Controls;

public partial class CircularGaugeControl : UserControl
{
    private const double CenterX = 62.0;
    private const double CenterY = 60.0;
    private const double Radius = 46.0;
    private const double StartAngleDeg = 135.0;
    private const double MaxSweepDeg = 270.0;

    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(
            nameof(Title),
            typeof(string),
            typeof(CircularGaugeControl),
            new PropertyMetadata("CPU"));

    public static readonly DependencyProperty PercentageProperty =
        DependencyProperty.Register(
            nameof(Percentage),
            typeof(double),
            typeof(CircularGaugeControl),
            new PropertyMetadata(0.0, OnPercentageChanged));

    public static readonly DependencyProperty DisplayValueProperty =
        DependencyProperty.Register(
            nameof(DisplayValue),
            typeof(string),
            typeof(CircularGaugeControl),
            new PropertyMetadata("0%"));

    public static readonly DependencyProperty SubtitleProperty =
        DependencyProperty.Register(
            nameof(Subtitle),
            typeof(string),
            typeof(CircularGaugeControl),
            new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty ArcBrushProperty =
        DependencyProperty.Register(
            nameof(ArcBrush),
            typeof(Brush),
            typeof(CircularGaugeControl),
            new PropertyMetadata(new SolidColorBrush(Color.FromRgb(0x9D, 0x4E, 0xDD))));

    public CircularGaugeControl()
    {
        InitializeComponent();
        TrackArcPath.Data = BuildArcGeometry(StartAngleDeg, MaxSweepDeg);
        UpdateValueArc();
    }

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    public double Percentage
    {
        get => (double)GetValue(PercentageProperty);
        set => SetValue(PercentageProperty, value);
    }

    public string DisplayValue
    {
        get => (string)GetValue(DisplayValueProperty);
        set => SetValue(DisplayValueProperty, value);
    }

    public string Subtitle
    {
        get => (string)GetValue(SubtitleProperty);
        set => SetValue(SubtitleProperty, value);
    }

    public Brush ArcBrush
    {
        get => (Brush)GetValue(ArcBrushProperty);
        set => SetValue(ArcBrushProperty, value);
    }

    private static void OnPercentageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is CircularGaugeControl control)
        {
            control.UpdateValueArc();
        }
    }

    private void UpdateValueArc()
    {
        double clamped = Math.Clamp(double.IsNaN(Percentage) ? 0.0 : Percentage, 0.0, 100.0);
        double sweep = MaxSweepDeg * (clamped / 100.0);

        if (sweep < 1.0)
        {
            ValueArcPath.Visibility = Visibility.Collapsed;
            return;
        }

        ValueArcPath.Visibility = Visibility.Visible;
        ValueArcPath.Data = BuildArcGeometry(StartAngleDeg, sweep);
    }

    private static Geometry BuildArcGeometry(double startAngleDeg, double sweepAngleDeg)
    {
        Point startPoint = PolarToCartesian(startAngleDeg);
        Point endPoint = PolarToCartesian(startAngleDeg + sweepAngleDeg);
        bool isLargeArc = sweepAngleDeg > 180.0;

        var segment = new ArcSegment(
            point: endPoint,
            size: new Size(Radius, Radius),
            rotationAngle: 0,
            isLargeArc: isLargeArc,
            sweepDirection: SweepDirection.Clockwise,
            isStroked: true);

        var figure = new PathFigure(
            start: startPoint,
            segments: new PathSegment[] { segment },
            closed: false);

        var geometry = new PathGeometry(new[] { figure });
        geometry.Freeze();
        return geometry;
    }

    private static Point PolarToCartesian(double angleDeg)
    {
        double rad = angleDeg * (Math.PI / 180.0);
        double x = CenterX + (Radius * Math.Cos(rad));
        double y = CenterY + (Radius * Math.Sin(rad));
        return new Point(x, y);
    }
}

