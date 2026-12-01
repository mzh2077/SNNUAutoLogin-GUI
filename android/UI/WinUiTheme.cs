using System;
using Android.Content;
using Android.Content.Res;
using Android.Graphics;

namespace SnnuAndroid.UI;

/// <summary>
/// Windows 11 / WinUI 3 (Fluent 2) 浅色与深色主题色板及排版尺寸，
/// 与桌面端 MainWindow.xaml 和 Services/ThemeColors.cs 保持同源。
/// </summary>
public sealed class WinUiTheme
{
    public bool IsDark { get; }
    public float Density { get; }

    public Color Backdrop { get; }
    public Color Card { get; }
    public Color CardSecondary { get; }
    public Color CardStroke { get; }
    public Color Divider { get; }
    public Color ControlFill { get; }
    public Color ControlFillPressed { get; }
    public Color ControlBorder { get; }
    public Color ControlBottomStroke { get; }
    public Color TextPrimary { get; }
    public Color TextSecondary { get; }
    public Color TextTertiary { get; }
    public Color Accent { get; }
    public Color AccentPressed { get; }
    public Color AccentText { get; }
    public Color AccentSoftFill { get; }
    public Color Success { get; }
    public Color SuccessSoftFill { get; }
    public Color Caution { get; }
    public Color CautionSoftFill { get; }
    public Color Critical { get; }
    public Color CriticalSoftFill { get; }
    public Color Neutral { get; }
    public Color BadgeFill { get; }
    public Color Ripple { get; }

    public WinUiTheme(Context context)
    {
        var config = context.Resources?.Configuration;
        IsDark = config is not null && (config.UiMode & UiMode.NightMask) == UiMode.NightYes;
        Density = context.Resources?.DisplayMetrics?.Density ?? 2.5f;

        if (IsDark)
        {
            Backdrop = Color.Rgb(0x20, 0x20, 0x20);
            Card = Color.Rgb(0x2B, 0x2B, 0x2B);
            CardSecondary = Color.Rgb(0x27, 0x27, 0x27);
            CardStroke = Color.Argb(0x16, 0xFF, 0xFF, 0xFF);
            Divider = Color.Argb(0x14, 0xFF, 0xFF, 0xFF);
            ControlFill = Color.Rgb(0x33, 0x33, 0x33);
            ControlFillPressed = Color.Rgb(0x3B, 0x3B, 0x3B);
            ControlBorder = Color.Argb(0x1E, 0xFF, 0xFF, 0xFF);
            ControlBottomStroke = Color.Argb(0x8A, 0xFF, 0xFF, 0xFF);
            TextPrimary = Color.Rgb(0xFF, 0xFF, 0xFF);
            TextSecondary = Color.Argb(0xC8, 0xFF, 0xFF, 0xFF);
            TextTertiary = Color.Argb(0x8A, 0xFF, 0xFF, 0xFF);
            Accent = Color.Rgb(0x60, 0xCD, 0xFF);
            AccentPressed = Color.Rgb(0x4C, 0xC2, 0xFF);
            AccentText = Color.Rgb(0x00, 0x00, 0x00);
            AccentSoftFill = Color.Argb(0x26, 0x60, 0xCD, 0xFF);
            Success = Color.Rgb(0x6C, 0xCB, 0x5F);
            SuccessSoftFill = Color.Rgb(0x24, 0x39, 0x22);
            Caution = Color.Rgb(0xFC, 0xE1, 0x00);
            CautionSoftFill = Color.Rgb(0x3D, 0x35, 0x1A);
            Critical = Color.Rgb(0xFF, 0x99, 0xA4);
            CriticalSoftFill = Color.Rgb(0x44, 0x27, 0x26);
            Neutral = Color.Rgb(0x8A, 0x8A, 0x8A);
            BadgeFill = Color.Argb(0x1C, 0xFF, 0xFF, 0xFF);
            Ripple = Color.Argb(0x24, 0xFF, 0xFF, 0xFF);
        }
        else
        {
            Backdrop = Color.Rgb(0xF3, 0xF3, 0xF3);
            Card = Color.Rgb(0xFF, 0xFF, 0xFF);
            CardSecondary = Color.Rgb(0xFB, 0xFB, 0xFB);
            CardStroke = Color.Argb(0x0F, 0x00, 0x00, 0x00);
            Divider = Color.Argb(0x0F, 0x00, 0x00, 0x00);
            ControlFill = Color.Rgb(0xFF, 0xFF, 0xFF);
            ControlFillPressed = Color.Rgb(0xF6, 0xF6, 0xF6);
            ControlBorder = Color.Argb(0x24, 0x00, 0x00, 0x00);
            ControlBottomStroke = Color.Argb(0x72, 0x00, 0x00, 0x00);
            TextPrimary = Color.Argb(0xE4, 0x00, 0x00, 0x00);
            TextSecondary = Color.Argb(0x9E, 0x00, 0x00, 0x00);
            TextTertiary = Color.Argb(0x72, 0x00, 0x00, 0x00);
            Accent = Color.Rgb(0x00, 0x5F, 0xB8);
            AccentPressed = Color.Rgb(0x00, 0x53, 0xA4);
            AccentText = Color.Rgb(0xFF, 0xFF, 0xFF);
            AccentSoftFill = Color.Argb(0x1A, 0x00, 0x5F, 0xB8);
            Success = Color.Rgb(0x0F, 0x7B, 0x0F);
            SuccessSoftFill = Color.Rgb(0xDF, 0xF6, 0xDD);
            Caution = Color.Rgb(0x9D, 0x5D, 0x00);
            CautionSoftFill = Color.Rgb(0xFF, 0xF4, 0xCE);
            Critical = Color.Rgb(0xC4, 0x2B, 0x1C);
            CriticalSoftFill = Color.Rgb(0xFD, 0xE7, 0xE9);
            Neutral = Color.Rgb(0x5C, 0x5C, 0x5C);
            BadgeFill = Color.Argb(0x12, 0x00, 0x00, 0x00);
            Ripple = Color.Argb(0x1A, 0x00, 0x00, 0x00);
        }
    }

    public int Dp(float value) => (int)Math.Round(value * Density);
    public float Dpf(float value) => value * Density;
}
