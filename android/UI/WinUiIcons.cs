using Android.Graphics;
using Android.Graphics.Drawables;

namespace SnnuAndroid.UI;

public enum FluentIconKind
{
    Home,
    Settings,
    Advanced,
    About,
    Check,
    Warning,
    Error,
    Wifi,
    Refresh,
    More,
    Eye,
    EyeOff,
    ChevronDown,
    ChevronUp,
    Copy,
    Delete,
    Add,
    Shield,
    User,
    Key,
    Globe,
    Link,
    Terminal
}

/// <summary>
/// 矢量绘制的 Microsoft Fluent System Icons 风格线性图标，无需额外字体包，在任意 DPI 下保持清晰。
/// </summary>
public sealed class FluentIconDrawable : Drawable
{
    private readonly FluentIconKind _kind;
    private readonly int _sizePx;
    private readonly Paint _stroke;
    private readonly Paint _fill;
    private readonly RectF _rect = new();

    public FluentIconDrawable(FluentIconKind kind, Color color, int sizePx)
    {
        _kind = kind;
        _sizePx = sizePx;
        _stroke = new Paint(PaintFlags.AntiAlias)
        {
            Color = color,
            StrokeWidth = sizePx * 0.085f,
            StrokeCap = Paint.Cap.Round,
            StrokeJoin = Paint.Join.Round
        };
        _stroke.SetStyle(Paint.Style.Stroke);

        _fill = new Paint(PaintFlags.AntiAlias)
        {
            Color = color
        };
        _fill.SetStyle(Paint.Style.Fill);
    }

    public override int IntrinsicWidth => _sizePx;
    public override int IntrinsicHeight => _sizePx;

    public void SetTintColor(Color color)
    {
        _stroke.Color = color;
        _fill.Color = color;
        InvalidateSelf();
    }

    public override void Draw(Canvas canvas)
    {
        var b = Bounds;
        float w = b.Width() > 0 ? b.Width() : _sizePx;
        float h = b.Height() > 0 ? b.Height() : _sizePx;
        float s = System.Math.Min(w, h);
        float ox = b.Left + (w - s) / 2f;
        float oy = b.Top + (h - s) / 2f;

        float X(float u) => ox + u * s;
        float Y(float v) => oy + v * s;

        _stroke.StrokeWidth = System.Math.Max(1.5f, s * 0.082f);

        switch (_kind)
        {
            case FluentIconKind.Home:
            {
                using var p = new Path();
                p.MoveTo(X(0.14f), Y(0.47f));
                p.LineTo(X(0.50f), Y(0.15f));
                p.LineTo(X(0.86f), Y(0.47f));
                canvas.DrawPath(p, _stroke);

                using var body = new Path();
                body.MoveTo(X(0.24f), Y(0.42f));
                body.LineTo(X(0.24f), Y(0.84f));
                body.LineTo(X(0.76f), Y(0.84f));
                body.LineTo(X(0.76f), Y(0.42f));
                canvas.DrawPath(body, _stroke);

                canvas.DrawLine(X(0.42f), Y(0.84f), X(0.42f), Y(0.58f), _stroke);
                canvas.DrawLine(X(0.42f), Y(0.58f), X(0.58f), Y(0.58f), _stroke);
                canvas.DrawLine(X(0.58f), Y(0.58f), X(0.58f), Y(0.84f), _stroke);
                break;
            }
            case FluentIconKind.Settings:
            {
                canvas.DrawCircle(X(0.5f), Y(0.5f), s * 0.16f, _stroke);
                canvas.DrawCircle(X(0.5f), Y(0.5f), s * 0.31f, _stroke);
                for (int i = 0; i < 8; i++)
                {
                    double a = i * System.Math.PI / 4.0;
                    float cos = (float)System.Math.Cos(a);
                    float sin = (float)System.Math.Sin(a);
                    canvas.DrawLine(
                        X(0.5f + cos * 0.31f), Y(0.5f + sin * 0.31f),
                        X(0.5f + cos * 0.40f), Y(0.5f + sin * 0.40f), _stroke);
                }
                break;
            }
            case FluentIconKind.Advanced:
            {
                canvas.DrawLine(X(0.16f), Y(0.28f), X(0.84f), Y(0.28f), _stroke);
                canvas.DrawLine(X(0.16f), Y(0.50f), X(0.84f), Y(0.50f), _stroke);
                canvas.DrawLine(X(0.16f), Y(0.72f), X(0.84f), Y(0.72f), _stroke);
                canvas.DrawCircle(X(0.35f), Y(0.28f), s * 0.08f, _fill);
                canvas.DrawCircle(X(0.65f), Y(0.50f), s * 0.08f, _fill);
                canvas.DrawCircle(X(0.42f), Y(0.72f), s * 0.08f, _fill);
                break;
            }
            case FluentIconKind.About:
            {
                canvas.DrawCircle(X(0.5f), Y(0.5f), s * 0.36f, _stroke);
                canvas.DrawCircle(X(0.5f), Y(0.34f), s * 0.045f, _fill);
                canvas.DrawLine(X(0.5f), Y(0.46f), X(0.5f), Y(0.69f), _stroke);
                break;
            }
            case FluentIconKind.Check:
            {
                using var p = new Path();
                p.MoveTo(X(0.20f), Y(0.52f));
                p.LineTo(X(0.42f), Y(0.74f));
                p.LineTo(X(0.82f), Y(0.28f));
                canvas.DrawPath(p, _stroke);
                break;
            }
            case FluentIconKind.Warning:
            {
                using var p = new Path();
                p.MoveTo(X(0.50f), Y(0.16f));
                p.LineTo(X(0.86f), Y(0.80f));
                p.LineTo(X(0.14f), Y(0.80f));
                p.Close();
                canvas.DrawPath(p, _stroke);
                canvas.DrawLine(X(0.50f), Y(0.40f), X(0.50f), Y(0.59f), _stroke);
                canvas.DrawCircle(X(0.50f), Y(0.70f), s * 0.042f, _fill);
                break;
            }
            case FluentIconKind.Error:
            {
                canvas.DrawCircle(X(0.5f), Y(0.5f), s * 0.36f, _stroke);
                canvas.DrawLine(X(0.36f), Y(0.36f), X(0.64f), Y(0.64f), _stroke);
                canvas.DrawLine(X(0.64f), Y(0.36f), X(0.36f), Y(0.64f), _stroke);
                break;
            }
            case FluentIconKind.Wifi:
            {
                _rect.Set(X(0.12f), Y(0.26f), X(0.88f), Y(1.02f));
                canvas.DrawArc(_rect, -135, 90, false, _stroke);
                _rect.Set(X(0.26f), Y(0.42f), X(0.74f), Y(0.90f));
                canvas.DrawArc(_rect, -135, 90, false, _stroke);
                canvas.DrawCircle(X(0.50f), Y(0.74f), s * 0.06f, _fill);
                break;
            }
            case FluentIconKind.Refresh:
            {
                _rect.Set(X(0.20f), Y(0.20f), X(0.80f), Y(0.80f));
                canvas.DrawArc(_rect, -45, 290, false, _stroke);
                using var arrow = new Path();
                arrow.MoveTo(X(0.74f), Y(0.18f));
                arrow.LineTo(X(0.82f), Y(0.34f));
                arrow.LineTo(X(0.64f), Y(0.34f));
                canvas.DrawPath(arrow, _stroke);
                break;
            }
            case FluentIconKind.More:
            {
                canvas.DrawCircle(X(0.24f), Y(0.50f), s * 0.065f, _fill);
                canvas.DrawCircle(X(0.50f), Y(0.50f), s * 0.065f, _fill);
                canvas.DrawCircle(X(0.76f), Y(0.50f), s * 0.065f, _fill);
                break;
            }
            case FluentIconKind.Eye:
            {
                using var p = new Path();
                p.MoveTo(X(0.12f), Y(0.50f));
                p.QuadTo(X(0.50f), Y(0.18f), X(0.88f), Y(0.50f));
                p.QuadTo(X(0.50f), Y(0.82f), X(0.12f), Y(0.50f));
                canvas.DrawPath(p, _stroke);
                canvas.DrawCircle(X(0.50f), Y(0.50f), s * 0.11f, _stroke);
                break;
            }
            case FluentIconKind.EyeOff:
            {
                using var p = new Path();
                p.MoveTo(X(0.12f), Y(0.50f));
                p.QuadTo(X(0.50f), Y(0.18f), X(0.88f), Y(0.50f));
                p.QuadTo(X(0.50f), Y(0.82f), X(0.12f), Y(0.50f));
                canvas.DrawPath(p, _stroke);
                canvas.DrawLine(X(0.18f), Y(0.20f), X(0.82f), Y(0.80f), _stroke);
                break;
            }
            case FluentIconKind.ChevronDown:
            {
                using var p = new Path();
                p.MoveTo(X(0.24f), Y(0.38f));
                p.LineTo(X(0.50f), Y(0.64f));
                p.LineTo(X(0.76f), Y(0.38f));
                canvas.DrawPath(p, _stroke);
                break;
            }
            case FluentIconKind.ChevronUp:
            {
                using var p = new Path();
                p.MoveTo(X(0.24f), Y(0.62f));
                p.LineTo(X(0.50f), Y(0.36f));
                p.LineTo(X(0.76f), Y(0.62f));
                canvas.DrawPath(p, _stroke);
                break;
            }
            case FluentIconKind.Copy:
            {
                _rect.Set(X(0.34f), Y(0.30f), X(0.80f), Y(0.82f));
                canvas.DrawRoundRect(_rect, s * 0.08f, s * 0.08f, _stroke);
                using var p = new Path();
                p.MoveTo(X(0.66f), Y(0.20f));
                p.LineTo(X(0.22f), Y(0.20f));
                p.LineTo(X(0.22f), Y(0.68f));
                canvas.DrawPath(p, _stroke);
                break;
            }
            case FluentIconKind.Delete:
            {
                canvas.DrawLine(X(0.20f), Y(0.28f), X(0.80f), Y(0.28f), _stroke);
                canvas.DrawLine(X(0.38f), Y(0.18f), X(0.62f), Y(0.18f), _stroke);
                _rect.Set(X(0.27f), Y(0.28f), X(0.73f), Y(0.82f));
                canvas.DrawRoundRect(_rect, s * 0.06f, s * 0.06f, _stroke);
                canvas.DrawLine(X(0.42f), Y(0.42f), X(0.42f), Y(0.68f), _stroke);
                canvas.DrawLine(X(0.58f), Y(0.42f), X(0.58f), Y(0.68f), _stroke);
                break;
            }
            case FluentIconKind.Add:
            {
                canvas.DrawLine(X(0.50f), Y(0.22f), X(0.50f), Y(0.78f), _stroke);
                canvas.DrawLine(X(0.22f), Y(0.50f), X(0.78f), Y(0.50f), _stroke);
                break;
            }
            case FluentIconKind.Shield:
            {
                using var p = new Path();
                p.MoveTo(X(0.50f), Y(0.15f));
                p.LineTo(X(0.82f), Y(0.28f));
                p.LineTo(X(0.82f), Y(0.52f));
                p.QuadTo(X(0.82f), Y(0.76f), X(0.50f), Y(0.86f));
                p.QuadTo(X(0.18f), Y(0.76f), X(0.18f), Y(0.52f));
                p.LineTo(X(0.18f), Y(0.28f));
                p.Close();
                canvas.DrawPath(p, _stroke);
                break;
            }
            case FluentIconKind.User:
            {
                canvas.DrawCircle(X(0.50f), Y(0.33f), s * 0.14f, _stroke);
                using var p = new Path();
                p.MoveTo(X(0.22f), Y(0.80f));
                p.QuadTo(X(0.22f), Y(0.58f), X(0.50f), Y(0.58f));
                p.QuadTo(X(0.78f), Y(0.58f), X(0.78f), Y(0.80f));
                canvas.DrawPath(p, _stroke);
                break;
            }
            case FluentIconKind.Key:
            {
                canvas.DrawCircle(X(0.34f), Y(0.50f), s * 0.16f, _stroke);
                canvas.DrawLine(X(0.50f), Y(0.50f), X(0.84f), Y(0.50f), _stroke);
                canvas.DrawLine(X(0.70f), Y(0.50f), X(0.70f), Y(0.64f), _stroke);
                canvas.DrawLine(X(0.82f), Y(0.50f), X(0.82f), Y(0.62f), _stroke);
                break;
            }
            case FluentIconKind.Globe:
            {
                canvas.DrawCircle(X(0.50f), Y(0.50f), s * 0.35f, _stroke);
                canvas.DrawLine(X(0.15f), Y(0.50f), X(0.85f), Y(0.50f), _stroke);
                _rect.Set(X(0.33f), Y(0.15f), X(0.67f), Y(0.85f));
                canvas.DrawOval(_rect, _stroke);
                break;
            }
            case FluentIconKind.Link:
            {
                _rect.Set(X(0.14f), Y(0.36f), X(0.54f), Y(0.64f));
                canvas.DrawRoundRect(_rect, s * 0.14f, s * 0.14f, _stroke);
                _rect.Set(X(0.46f), Y(0.36f), X(0.86f), Y(0.64f));
                canvas.DrawRoundRect(_rect, s * 0.14f, s * 0.14f, _stroke);
                break;
            }
            case FluentIconKind.Terminal:
            {
                _rect.Set(X(0.14f), Y(0.20f), X(0.86f), Y(0.80f));
                canvas.DrawRoundRect(_rect, s * 0.08f, s * 0.08f, _stroke);
                using var p = new Path();
                p.MoveTo(X(0.28f), Y(0.40f));
                p.LineTo(X(0.42f), Y(0.52f));
                p.LineTo(X(0.28f), Y(0.64f));
                canvas.DrawPath(p, _stroke);
                canvas.DrawLine(X(0.50f), Y(0.64f), X(0.72f), Y(0.64f), _stroke);
                break;
            }
        }
    }

    public override void SetAlpha(int alpha)
    {
        _stroke.Alpha = alpha;
        _fill.Alpha = alpha;
        InvalidateSelf();
    }

    public override void SetColorFilter(ColorFilter? colorFilter)
    {
        _stroke.SetColorFilter(colorFilter);
        _fill.SetColorFilter(colorFilter);
        InvalidateSelf();
    }

#pragma warning disable CS0672, CS0618, CA1422
    public override int Opacity => (int)Format.Translucent;
#pragma warning restore CS0672, CS0618, CA1422

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stroke.Dispose();
            _fill.Dispose();
            _rect.Dispose();
        }
        base.Dispose(disposing);
    }
}
