using System.Windows;
using System.Windows.Media;

namespace RemoteDesktopWin;

/// <summary>
/// Three bars, like a signal meter, for how well the device being viewed is
/// answering (<see cref="LinkQuality"/>). How many are lit and their colour
/// both change, so it does not rely on colour alone: three green, two amber,
/// one red, and none with a stroke through them when there is no link at all.
/// Grey while the first answer is awaited. Drawn for a dark backing: both
/// viewers put it on one, over the picture.
/// </summary>
internal sealed class LinkBars : FrameworkElement
{
    private static readonly Brush GoodBrush = Frozen(0xFF81C995);
    private static readonly Brush SlowBrush = Frozen(0xFFFDD663);
    private static readonly Brush PoorBrush = Frozen(0xFFF28B82);
    private static readonly Brush GreyBrush = Frozen(0xFF9AA0A6);
    private static readonly Brush UnlitBrush = Frozen(0x47FFFFFF);
    private static readonly Pen Stroke = FrozenPen();

    private LinkLevel _level = LinkLevel.Checking;

    public LinkBars()
    {
        SnapsToDevicePixels = true;
        IsHitTestVisible = false;
    }

    public LinkLevel Level
    {
        get => _level;
        set
        {
            if (_level == value) return;
            _level = value;
            InvalidateVisual();
        }
    }

    /// <summary>The side of the square the bars are drawn in.</summary>
    public double Side { get; init; } = 16;

    protected override Size MeasureOverride(Size availableSize) => new(Side, Side);

    protected override void OnRender(DrawingContext dc)
    {
        double side = Side, gap = side * 0.12, barW = (side - 2 * gap) / 3, radius = barW * 0.25;
        int lit = LinkQuality.Bars(_level);
        var color = _level switch
        {
            LinkLevel.Good => GoodBrush,
            LinkLevel.Slow => SlowBrush,
            LinkLevel.Poor or LinkLevel.NoReply => PoorBrush,
            _ => GreyBrush,
        };
        for (int i = 0; i < 3; i++)
        {
            double h = side * (0.4 + 0.3 * i);
            dc.DrawRoundedRectangle(i < lit ? color : UnlitBrush, null,
                new Rect(i * (barW + gap), side - h, barW, h), radius, radius);
        }
        // No link: a stroke through the bars.
        if (lit == 0) dc.DrawLine(Stroke, new Point(0, side * 0.15), new Point(side, side * 0.95));
    }

    private static Brush Frozen(uint argb)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)(argb >> 24), (byte)(argb >> 16), (byte)(argb >> 8), (byte)argb));
        brush.Freeze();
        return brush;
    }

    private static Pen FrozenPen()
    {
        var pen = new Pen(GreyBrush, 1.5) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }
}
