using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace LeoAccess.Controller.Controls;

public enum AudioStateIconKind
{
    Microphone = 0,
    Speaker = 1
}

/// <summary>
/// Compact vector microphone/speaker icon. The same geometry is used for ON and OFF;
/// OFF only adds the diagonal slash, so shape, size and position never change.
/// </summary>
public sealed class AudioStateIcon : Control
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(
        nameof(Kind), typeof(AudioStateIconKind), typeof(AudioStateIcon),
        new FrameworkPropertyMetadata(AudioStateIconKind.Microphone, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty IsOnProperty = DependencyProperty.Register(
        nameof(IsOn), typeof(bool), typeof(AudioStateIcon),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    static AudioStateIcon()
    {
        ForegroundProperty.OverrideMetadata(
            typeof(AudioStateIcon),
            new FrameworkPropertyMetadata(SystemColors.ControlTextBrush, FrameworkPropertyMetadataOptions.AffectsRender));
    }

    public AudioStateIcon()
    {
        Width = 18;
        Height = 18;
        IsHitTestVisible = false;
        Focusable = false;
        SnapsToDevicePixels = true;
        UseLayoutRounding = true;
    }

    public AudioStateIconKind Kind
    {
        get => (AudioStateIconKind)GetValue(KindProperty);
        set => SetValue(KindProperty, value);
    }

    public bool IsOn
    {
        get => (bool)GetValue(IsOnProperty);
        set => SetValue(IsOnProperty, value);
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var brush = Foreground ?? SystemColors.ControlTextBrush;
        var pen = new Pen(brush, 1.6)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };

        var scale = Math.Min(RenderSize.Width, RenderSize.Height) / 24.0;
        if (scale <= 0 || double.IsNaN(scale))
            return;

        dc.PushTransform(new ScaleTransform(scale, scale));
        if (Kind == AudioStateIconKind.Microphone)
            DrawMicrophone(dc, pen);
        else
            DrawSpeaker(dc, pen, IsOn);

        if (!IsOn)
            dc.DrawLine(pen, new Point(3.5, 3.5), new Point(20.5, 20.5));
        dc.Pop();
    }

    private static void DrawMicrophone(DrawingContext dc, Pen pen)
    {
        dc.DrawRoundedRectangle(null, pen, new Rect(9, 2.8, 6, 10.4), 3, 3);
        dc.DrawLine(pen, new Point(12, 13.2), new Point(12, 17.6));
        dc.DrawLine(pen, new Point(8, 18), new Point(16, 18));
        dc.DrawLine(pen, new Point(8.6, 15.4), new Point(8.6, 16.6));
        dc.DrawLine(pen, new Point(15.4, 15.4), new Point(15.4, 16.6));
    }

    private static void DrawSpeaker(DrawingContext dc, Pen pen, bool on)
    {
        var body = new StreamGeometry();
        using (var ctx = body.Open())
        {
            ctx.BeginFigure(new Point(3.5, 9), isFilled: false, isClosed: true);
            ctx.LineTo(new Point(7.4, 9), isStroked: true, isSmoothJoin: true);
            ctx.LineTo(new Point(12.2, 4.8), isStroked: true, isSmoothJoin: true);
            ctx.LineTo(new Point(12.2, 19.2), isStroked: true, isSmoothJoin: true);
            ctx.LineTo(new Point(7.4, 15), isStroked: true, isSmoothJoin: true);
            ctx.LineTo(new Point(3.5, 15), isStroked: true, isSmoothJoin: true);
        }
        body.Freeze();
        dc.DrawGeometry(null, pen, body);

        if (!on)
            return;

        var inner = new StreamGeometry();
        using (var ctx = inner.Open())
        {
            ctx.BeginFigure(new Point(15.2, 9.3), isFilled: false, isClosed: false);
            ctx.ArcTo(new Point(15.2, 14.7), new Size(3, 3), 0, false, SweepDirection.Clockwise, true, true);
        }
        inner.Freeze();
        dc.DrawGeometry(null, pen, inner);

        var outer = new StreamGeometry();
        using (var ctx = outer.Open())
        {
            ctx.BeginFigure(new Point(18.1, 6.2), isFilled: false, isClosed: false);
            ctx.ArcTo(new Point(18.1, 17.8), new Size(7, 7), 0, false, SweepDirection.Clockwise, true, true);
        }
        outer.Freeze();
        dc.DrawGeometry(null, pen, outer);
    }
}
