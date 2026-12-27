using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace XbotDeployer;

/// <summary>
/// 统一管理界面克制动效，自动遵循 Windows 系统「显示动画」辅助功能设置。
/// </summary>
internal static class UiMotion
{
    public const int FastMs = 150;
    public const int NormalMs = 220;
    public const int SlowMs = 300;

    private static readonly ConditionalWeakTable<DependencyObject, StrongBox<int>> ProgressGenerations = new();
    private static readonly ConditionalWeakTable<DependencyObject, StrongBox<int>> StaggerGenerations = new();
    private static readonly ConditionalWeakTable<DependencyObject, StrongBox<int>> FlashGenerations = new();
    private static readonly ConditionalWeakTable<Border, StrongBox<bool>> HoverAttached = new();

    public static bool Enabled => SystemParameters.ClientAreaAnimation;

    private static int NextGeneration(ConditionalWeakTable<DependencyObject, StrongBox<int>> table, DependencyObject key)
    {
        var box = table.GetOrCreateValue(key);
        return ++box.Value;
    }

    private static bool IsCurrentGeneration(ConditionalWeakTable<DependencyObject, StrongBox<int>> table, DependencyObject key, int gen)
    {
        return table.TryGetValue(key, out var box) && box.Value == gen;
    }

    public static void FadeIn(UIElement element, int durationMs = NormalMs, double offsetY = 0)
    {
        if (!Enabled) return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        element.Opacity = 1;
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation
        {
            From = 0,
            To = 1,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });

        if (offsetY == 0) return;

        var transform = EnsureTranslateTransform(element);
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

    public static void StaggerFadeIn(IEnumerable<UIElement> elements, int stepMs = 42, int durationMs = NormalMs, double offsetY = 10)
    {
        if (!Enabled) return;

        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var index = 0;
        foreach (var element in elements)
        {
            if (element.Visibility != Visibility.Visible) continue;

            var gen = NextGeneration(StaggerGenerations, element);
            var delay = TimeSpan.FromMilliseconds(index * stepMs);
            var duration = TimeSpan.FromMilliseconds(durationMs);

            // 先置为 0，消除延迟期间先闪显再跳 0 淡入的视觉闪烁
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.Opacity = 0;

            var opacityAnim = new DoubleAnimation
            {
                From = 0,
                To = 1,
                BeginTime = delay,
                Duration = duration,
                EasingFunction = ease,
                FillBehavior = FillBehavior.HoldEnd
            };
            opacityAnim.Completed += (_, _) =>
            {
                if (!IsCurrentGeneration(StaggerGenerations, element, gen)) return;
                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.Opacity = 1;
            };
            element.BeginAnimation(UIElement.OpacityProperty, opacityAnim);

            if (offsetY != 0)
            {
                var transform = EnsureTranslateTransform(element);
                transform.BeginAnimation(TranslateTransform.YProperty, null);
                transform.Y = offsetY;
                var moveAnim = new DoubleAnimation
                {
                    From = offsetY,
                    To = 0,
                    BeginTime = delay,
                    Duration = duration,
                    EasingFunction = ease,
                    FillBehavior = FillBehavior.HoldEnd
                };
                moveAnim.Completed += (_, _) =>
                {
                    if (!IsCurrentGeneration(StaggerGenerations, element, gen)) return;
                    transform.BeginAnimation(TranslateTransform.YProperty, null);
                    transform.Y = 0;
                };
                transform.BeginAnimation(TranslateTransform.YProperty, moveAnim);
            }

            index++;
        }
    }

    public static void SlideReveal(UIElement element, double offsetY = -6, int durationMs = 190)
    {
        FadeIn(element, durationMs, offsetY);
    }

    public static void ScalePop(FrameworkElement element, double fromScale = 0.9, int durationMs = 180)
    {
        if (!Enabled) return;

        element.RenderTransformOrigin = new Point(0.5, 0.5);
        var scale = EnsureScaleTransform(element);
        var ease = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.35 };
        var duration = TimeSpan.FromMilliseconds(durationMs);
        scale.ScaleX = 1;
        scale.ScaleY = 1;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation
        {
            From = fromScale,
            To = 1,
            Duration = duration,
            EasingFunction = ease,
            FillBehavior = FillBehavior.Stop
        });
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, new DoubleAnimation
        {
            From = fromScale,
            To = 1,
            Duration = duration,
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

    /// <summary>
    /// 平滑过渡进度条数值，带代际防护避免高频连续更新时旧动画 Completed 回调回退进度。
    /// </summary>
    public static void AnimateProgress(ProgressBar bar, double targetValue, int durationMs = 260)
    {
        var clamped = Math.Clamp(targetValue, bar.Minimum, bar.Maximum);
        var gen = NextGeneration(ProgressGenerations, bar);
        if (!Enabled || bar.IsIndeterminate)
        {
            bar.BeginAnimation(ProgressBar.ValueProperty, null);
            bar.Value = clamped;
            return;
        }

        if (Math.Abs(bar.Value - clamped) < 0.01)
        {
            bar.BeginAnimation(ProgressBar.ValueProperty, null);
            bar.Value = clamped;
            return;
        }

        var anim = new DoubleAnimation
        {
            To = clamped,
            Duration = TimeSpan.FromMilliseconds(durationMs),
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            FillBehavior = FillBehavior.HoldEnd
        };
        anim.Completed += (_, _) =>
        {
            if (!IsCurrentGeneration(ProgressGenerations, bar, gen)) return;
            bar.BeginAnimation(ProgressBar.ValueProperty, null);
            bar.Value = clamped;
        };
        bar.BeginAnimation(ProgressBar.ValueProperty, anim);
    }

    /// <summary>
    /// 操作完成时卡片边框柔和闪烁，完成后按代际防护准确还原主题资源绑定。
    /// </summary>
    public static void FlashBorder(Border border, Color glowColor, string restoreBrushResourceKey = "CardStrokeColorDefaultBrush", int durationMs = 640)
    {
        if (!Enabled) return;

        var gen = NextGeneration(FlashGenerations, border);
        var baseColor = (Application.Current?.TryFindResource(restoreBrushResourceKey) as SolidColorBrush)?.Color
                        ?? Color.FromArgb(40, 128, 128, 128);
        var animBrush = new SolidColorBrush(baseColor);
        border.BorderBrush = animBrush;

        var animation = new ColorAnimationUsingKeyFrames
        {
            Duration = TimeSpan.FromMilliseconds(durationMs)
        };
        animation.KeyFrames.Add(new EasingColorKeyFrame(
            glowColor,
            KeyTime.FromPercent(0.28),
            new CubicEase { EasingMode = EasingMode.EaseOut }));
        animation.KeyFrames.Add(new EasingColorKeyFrame(
            baseColor,
            KeyTime.FromPercent(1.0),
            new CubicEase { EasingMode = EasingMode.EaseInOut }));
        animation.Completed += (_, _) =>
        {
            if (!IsCurrentGeneration(FlashGenerations, border, gen)) return;
            animBrush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            border.SetResourceReference(Border.BorderBrushProperty, restoreBrushResourceKey);
        };
        animBrush.BeginAnimation(SolidColorBrush.ColorProperty, animation);
    }

    /// <summary>
    /// 为可交互摘要卡片挂载轻柔的 Fluent 悬停高亮（低透明主题色细边，杜绝浅色主题下的生硬黑框）。
    /// </summary>
    public static void AttachCardHover(Border card, string idleBrushKey = "CardStrokeColorDefaultBrush")
    {
        var marker = HoverAttached.GetOrCreateValue(card);
        if (marker.Value) return;
        marker.Value = true;

        card.MouseEnter += (_, _) =>
        {
            NextGeneration(FlashGenerations, card);
            if (Application.Current?.TryFindResource("AccentFillColorDefaultBrush") is SolidColorBrush accent)
            {
                var softHover = new SolidColorBrush(Color.FromArgb(0x40, accent.Color.R, accent.Color.G, accent.Color.B));
                softHover.Freeze();
                card.BorderBrush = softHover;
            }
            else
            {
                card.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeColorSecondaryBrush");
            }
        };
        card.MouseLeave += (_, _) =>
        {
            NextGeneration(FlashGenerations, card);
            card.SetResourceReference(Border.BorderBrushProperty, idleBrushKey);
        };
    }

    private static TranslateTransform EnsureTranslateTransform(UIElement element)
    {
        if (element.RenderTransform is TranslateTransform direct && !direct.IsFrozen)
            return direct;

        if (element.RenderTransform is TransformGroup group && !group.IsFrozen)
        {
            foreach (var child in group.Children)
            {
                if (child is TranslateTransform existing && !existing.IsFrozen)
                    return existing;
            }
            var added = new TranslateTransform();
            group.Children.Add(added);
            return added;
        }

        var created = new TranslateTransform();
        if (element.RenderTransform is null || element.RenderTransform == Transform.Identity)
        {
            element.RenderTransform = created;
        }
        else
        {
            var newGroup = new TransformGroup();
            newGroup.Children.Add(element.RenderTransform);
            newGroup.Children.Add(created);
            element.RenderTransform = newGroup;
        }
        return created;
    }

    private static ScaleTransform EnsureScaleTransform(UIElement element)
    {
        if (element.RenderTransform is ScaleTransform direct && !direct.IsFrozen)
            return direct;

        if (element.RenderTransform is TransformGroup group && !group.IsFrozen)
        {
            foreach (var child in group.Children)
            {
                if (child is ScaleTransform existing && !existing.IsFrozen)
                    return existing;
            }
            var added = new ScaleTransform(1, 1);
            group.Children.Add(added);
            return added;
        }

        var created = new ScaleTransform(1, 1);
        if (element.RenderTransform is null || element.RenderTransform == Transform.Identity)
        {
            element.RenderTransform = created;
        }
        else
        {
            var newGroup = new TransformGroup();
            newGroup.Children.Add(element.RenderTransform);
            newGroup.Children.Add(created);
            element.RenderTransform = newGroup;
        }
        return created;
    }
}
