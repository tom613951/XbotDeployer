using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace XbotDeployer;

/// <summary>
/// 短时、只动画 Opacity/Transform 的 Fluent 风格微动效；尊重 Windows 的“显示动画”系统设置。
/// </summary>
internal static class UiMotion
{
    public const int FastMs = 120;
    public const int NormalMs = 200;

    private static bool Enabled => SystemParameters.ClientAreaAnimation;

    public static void FadeIn(UIElement element, int durationMs = NormalMs, double offsetY = 0)
    {
        if (!Enabled) return;

        element.Opacity = 1;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });

        if (offsetY == 0) return;

        if (element.RenderTransform is not TranslateTransform transform || transform.IsFrozen)
        {
            transform = new TranslateTransform();
            element.RenderTransform = transform;
        }

        transform.Y = 0;
        transform.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation
        {
            From = offsetY,
            To = 0,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
    }

    public static void Pulse(UIElement element, int durationMs = FastMs)
    {
        if (!Enabled) return;

        element.Opacity = 1;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
        {
            From = 0.55,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.Stop
        });
    }
}
