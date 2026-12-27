using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;

namespace XbotDeployer;

/// <summary>
/// 结构化悬浮提示信息，配合 App.xaml 中的全局 ToolTip 样式与动态主题 DataTemplate 渲染。
/// </summary>
public sealed class TooltipInfo
{
    public string Title { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string? Note { get; set; }
    public string? NoteTone { get; set; }

    public TooltipInfo() { }

    public TooltipInfo(string title, string description, string? note = null, string? noteTone = null)
    {
        Title = title;
        Description = description;
        Note = note;
        NoteTone = noteTone;
    }

    public override string ToString() => string.IsNullOrWhiteSpace(Note)
        ? $"{Title}\n{Description}"
        : $"{Title}\n{Description}\n{Note}";
}

public sealed class StringNotEmptyToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is string s && !string.IsNullOrWhiteSpace(s) ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => Binding.DoNothing;
}

internal static class UiTooltip
{
    private static bool _defaultsConfigured;

    public static void ConfigureGlobalDefaults()
    {
        if (_defaultsConfigured) return;
        _defaultsConfigured = true;
        try
        {
            ToolTipService.InitialShowDelayProperty.OverrideMetadata(
                typeof(FrameworkElement), new FrameworkPropertyMetadata(260));
            ToolTipService.BetweenShowDelayProperty.OverrideMetadata(
                typeof(FrameworkElement), new FrameworkPropertyMetadata(100));
            ToolTipService.ShowDurationProperty.OverrideMetadata(
                typeof(FrameworkElement), new FrameworkPropertyMetadata(20000));
        }
        catch (ArgumentException)
        {
            // Metadata already overridden.
        }
    }
}
