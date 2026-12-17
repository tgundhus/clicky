using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;

namespace Clicky;

public sealed class Mascot : FrameworkElement
{
    public enum Face { Idle, Listening, Speaking, Pointing }

    private static readonly Geometry Body = Shape(
        "M 9,3.6 C 4.4,1.5 2.7,3.1 3.6,8.2 L 8.1,33.6 C 9.8,43 17.2,47.1 25.4,42.6 " +
        "L 39.2,35 C 47.6,30.3 47,21.3 38.8,17.4 Z");
    private static readonly Geometry Shine = Shape(
        "M 7.3,13.3 Q 4.5,5.1 8.1,6.2 Q 12.5,7.7 17.3,11 L 10.2,9.1 Q 8,8.4 7.3,13.3");
    private static readonly Geometry Smile = Shape("M 19.9,29.6 C 21.2,32.8 25.9,32.8 27.1,29.6");
    private static readonly Geometry Happy = Shape("M 19.3,29 Q 23.5,30.2 27.7,29 C 27.4,36 19.6,36 19.3,29 Z");
    private static readonly Geometry Blink = Shape("M -3,0.7 Q 0,-1.8 3,0.7");
    private static readonly Brush Azure = Freeze(new LinearGradientBrush(
        new GradientStopCollection
        {
            new(Color.FromRgb(128, 228, 255), 0),
            new(Color.FromRgb(60, 161, 255), 0.35),
            new(Color.FromRgb(46, 119, 253), 0.68),
            new(Color.FromRgb(67, 69, 219), 1)
        }, new Point(0.38, 0), new Point(0.63, 1)));
    private static readonly Brush Ink = Freeze(new SolidColorBrush(Color.FromRgb(8, 24, 69)));
    private static readonly Brush Blush = Freeze(new SolidColorBrush(Color.FromRgb(255, 157, 190)));
    private static readonly Brush Reflection = Freeze(new SolidColorBrush(Color.FromArgb(175, 255, 255, 255)));
    private static readonly Pen Outline = Freeze(new Pen(Brushes.White, 2.35));
    private static readonly Pen Line = Freeze(new Pen(Ink, 2.3)
    {
        StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round
    });

    private readonly DispatcherTimer expressionTimer = new(DispatcherPriority.Background);
    private Face expression;
    private bool facingLeft = true, facingUp = true, blinking;
    private int syllable;

    public Mascot()
    {
        expressionTimer.Tick += (_, _) =>
        {
            if (expression == Face.Speaking) syllable = (syllable + 1) % 4;
            else blinking = !blinking;
            ScheduleExpression();
            InvalidateVisual();
        };
        IsVisibleChanged += (_, _) => ScheduleExpression();
    }

    public Face Expression
    {
        get => expression;
        set
        {
            if (value == expression) return;
            expression = value;
            blinking = false;
            syllable = 0;
            ScheduleExpression();
            InvalidateVisual();
        }
    }

    internal void Aim(bool left, bool up)
    {
        facingLeft = left;
        facingUp = up;
        InvalidateVisual();
    }

    // An idle face redraws only twice per blink. Hidden and reduced-motion faces stay still.
    private void ScheduleExpression()
    {
        expressionTimer.Stop();
        if (!IsVisible || !SystemParameters.ClientAreaAnimation)
        {
            blinking = false;
            return;
        }
        expressionTimer.Interval = TimeSpan.FromMilliseconds(expression == Face.Speaking ? 125 : blinking ? 110 : 4200);
        expressionTimer.Start();
    }

    protected override void OnRender(DrawingContext drawing)
    {
        double size = Math.Min(ActualWidth, ActualHeight);
        if (size <= 0) return;
        drawing.PushTransform(new TranslateTransform((ActualWidth - size) / 2, (ActualHeight - size) / 2));
        drawing.PushTransform(new ScaleTransform(size / 48, size / 48));
        int directionX = expression == Face.Pointing && !facingLeft ? -1 : 1;
        int directionY = expression == Face.Pointing && !facingUp ? -1 : 1;
        // Mirror the pointer but keep the face upright when a target is near a display edge.
        drawing.PushTransform(new ScaleTransform(directionX, directionY, 24, 24));
        drawing.DrawGeometry(Azure, Outline, Body);
        drawing.DrawGeometry(Reflection, null, Shine);
        drawing.Pop();
        drawing.PushTransform(new TranslateTransform(directionX == 1 ? 0 : 1, directionY == 1 ? 0 : -4));
        if (expression == Face.Listening) drawing.PushTransform(new RotateTransform(-9, 23.5, 24));
        drawing.DrawEllipse(Blush, null, new Point(12.9, 28.6), 2.6, 1.45);
        drawing.DrawEllipse(Blush, null, new Point(34.1, 28.6), 2.6, 1.45);
        DrawEye(drawing, 17, directionX, directionY);
        DrawEye(drawing, 30, directionX, directionY);
        switch (expression)
        {
            case Face.Speaking when syllable is 0 or 2:
                drawing.DrawGeometry(Ink, null, Happy);
                drawing.DrawEllipse(Blush, null, new Point(23.5, 33), 2, 1);
                break;
            case Face.Speaking when syllable == 1:
            case Face.Listening:
                drawing.DrawEllipse(Ink, null, new Point(23.5, 31), 2.1, 2.45);
                break;
            default:
                drawing.DrawGeometry(null, Line, Smile);
                break;
        }
        if (expression == Face.Listening) drawing.Pop();
        drawing.Pop();
        drawing.Pop();
        drawing.Pop();
    }

    private void DrawEye(DrawingContext drawing, double center, int directionX, int directionY)
    {
        double horizontal = center - (expression == Face.Pointing ? directionX : 0);
        double vertical = 22.5 - (expression == Face.Pointing ? directionY : 0);
        drawing.PushTransform(new TranslateTransform(horizontal, vertical));
        if (blinking) drawing.DrawGeometry(null, Line, Blink);
        else
        {
            drawing.DrawEllipse(Ink, null, new Point(), 3.7, expression == Face.Listening ? 5.7 : 4.95);
            drawing.DrawEllipse(Brushes.White, null, new Point(-1, -1.9), 1.48, 1.48);
            drawing.DrawEllipse(Reflection, null, new Point(1.35, 1.7), 0.8, 0.8);
        }
        drawing.Pop();
    }

    private static Geometry Shape(string path) => Freeze(Geometry.Parse(path));

    private static T Freeze<T>(T resource) where T : Freezable
    {
        resource.Freeze();
        return resource;
    }
}
