using System.Globalization;
using System.Windows;
using System.Windows.Media;

namespace HyperBurnAMD;

/// <summary>
/// Lightweight vector subtitle renderer matching libass / FFmpeg burn styling:
/// crisp rounded outline stroke, drop shadow, or semi-transparent box behind text.
/// </summary>
public sealed class OutlinedSubtitleBlock : FrameworkElement
{
    public string Text { get; private set; } = "";
    public FontFamily FontFamily { get; private set; } = new("Arial");
    public double FontSize { get; private set; } = 22;
    public FontWeight FontWeight { get; private set; } = FontWeights.Bold;
    public FontStyle FontStyle { get; private set; } = FontStyles.Normal;
    public Brush Fill { get; private set; } = Brushes.White;
    public Color OutlineColor { get; private set; } = Colors.Black;
    public double OutlineThickness { get; private set; } = 2.0;
    public double ShadowOffset { get; private set; } = 0.8;
    public Color ShadowColor { get; private set; } = Color.FromArgb(140, 0, 0, 0);
    public bool ShowBox { get; private set; }
    public Color BoxColor { get; private set; } = Color.FromArgb(112, 0, 0, 0);
    public double BoxPaddingX { get; private set; } = 6;
    public double BoxPaddingY { get; private set; } = 3;
    public double MaxTextWidth { get; private set; } = 600;

    private FormattedText? _cachedText;
    private Geometry? _cachedGeo;

    public OutlinedSubtitleBlock()
    {
        IsHitTestVisible = false;
    }

    public void Apply(
        string text,
        FontFamily fontFamily,
        double fontSize,
        FontWeight fontWeight,
        FontStyle fontStyle,
        Color fillColor,
        Color outlineColor,
        double outlineThickness,
        double shadowOffset,
        Color shadowColor,
        bool showBox,
        Color boxColor,
        double boxPaddingX,
        double boxPaddingY,
        double maxTextWidth)
    {
        Text = text ?? "";
        FontFamily = fontFamily;
        FontSize = Math.Max(6, fontSize);
        FontWeight = fontWeight;
        FontStyle = fontStyle;
        Fill = new SolidColorBrush(fillColor);
        Fill.Freeze();
        OutlineColor = outlineColor;
        OutlineThickness = Math.Max(0, outlineThickness);
        ShadowOffset = Math.Max(0, shadowOffset);
        ShadowColor = shadowColor;
        ShowBox = showBox;
        BoxColor = boxColor;
        BoxPaddingX = Math.Max(0, boxPaddingX);
        BoxPaddingY = Math.Max(0, boxPaddingY);
        MaxTextWidth = Math.Max(40, maxTextWidth);

        _cachedText = null;
        _cachedGeo = null;
        InvalidateMeasure();
        InvalidateVisual();
    }

    private FormattedText BuildFormattedText()
    {
        double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var ft = new FormattedText(
            Text,
            CultureInfo.CurrentUICulture,
            FlowDirection.LeftToRight,
            new Typeface(FontFamily, FontStyle, FontWeight, FontStretches.Normal),
            FontSize,
            Fill,
            dpi)
        {
            TextAlignment = TextAlignment.Center,
            MaxTextWidth = MaxTextWidth,
            Trimming = TextTrimming.None
        };
        return ft;
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        if (string.IsNullOrEmpty(Text))
        {
            _cachedText = null;
            _cachedGeo = null;
            return new Size(0, 0);
        }

        double maxW = double.IsInfinity(availableSize.Width) || availableSize.Width <= 0
            ? MaxTextWidth
            : Math.Min(MaxTextWidth, Math.Max(40, availableSize.Width));

        double prevMax = MaxTextWidth;
        MaxTextWidth = maxW;
        _cachedText = BuildFormattedText();
        MaxTextWidth = prevMax;

        // With MaxTextWidth set, ft.WidthIncludingTrailingWhitespace can be narrower than MaxTextWidth
        // BuildGeometry bounds give the exact glyph bounds around centered lines
        _cachedGeo = _cachedText.BuildGeometry(new Point(0, 0));
        Rect bounds = _cachedGeo.Bounds;
        if (bounds.IsEmpty)
        {
            return new Size(0, 0);
        }

        double pad = ShowBox ? 0 : OutlineThickness + ShadowOffset;
        double extraX = ShowBox ? BoxPaddingX * 2 : pad * 2 + 2;
        double extraY = ShowBox ? BoxPaddingY * 2 : pad * 2 + 2;

        return new Size(
            Math.Ceiling(bounds.Width + extraX),
            Math.Ceiling(bounds.Height + extraY));
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (string.IsNullOrEmpty(Text) || _cachedText == null || _cachedGeo == null)
            return;

        Rect bounds = _cachedGeo.Bounds;
        if (bounds.IsEmpty) return;

        double padX = ShowBox ? BoxPaddingX : OutlineThickness + ShadowOffset + 1;
        double padY = ShowBox ? BoxPaddingY : OutlineThickness + ShadowOffset + 1;

        if (ShowBox)
        {
            var boxBrush = new SolidColorBrush(BoxColor);
            boxBrush.Freeze();
            var boxRect = new Rect(0, 0, bounds.Width + padX * 2, bounds.Height + padY * 2);
            dc.DrawRoundedRectangle(boxBrush, null, boxRect, 3, 3);
        }

        // Shift geometry so glyph bounds start at (padX, padY)
        double offsetX = padX - bounds.Left;
        double offsetY = padY - bounds.Top;

        dc.PushTransform(new TranslateTransform(offsetX, offsetY));
        try
        {
            if (ShadowOffset > 0.1 && !ShowBox)
            {
                dc.PushTransform(new TranslateTransform(ShadowOffset, ShadowOffset));
                var shadowBrush = new SolidColorBrush(ShadowColor);
                shadowBrush.Freeze();
                if (OutlineThickness > 0.1)
                {
                    var shadowPen = new Pen(shadowBrush, OutlineThickness * 2.0)
                    {
                        LineJoin = PenLineJoin.Round,
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round
                    };
                    shadowPen.Freeze();
                    dc.DrawGeometry(shadowBrush, shadowPen, _cachedGeo);
                }
                else
                {
                    dc.DrawGeometry(shadowBrush, null, _cachedGeo);
                }
                dc.Pop();
            }

            if (OutlineThickness > 0.1 && !ShowBox)
            {
                var outlineBrush = new SolidColorBrush(OutlineColor);
                outlineBrush.Freeze();
                var outlinePen = new Pen(outlineBrush, OutlineThickness * 2.0)
                {
                    LineJoin = PenLineJoin.Round,
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                outlinePen.Freeze();
                dc.DrawGeometry(null, outlinePen, _cachedGeo);
            }

            dc.DrawGeometry(Fill, null, _cachedGeo);
        }
        finally
        {
            dc.Pop();
        }
    }
}
