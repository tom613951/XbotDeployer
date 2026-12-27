using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace XbotDeployer.Controls;

internal abstract record MdBlock;
internal sealed record MdHeadingBlock(int Level, string Text) : MdBlock;
internal sealed record MdParagraphBlock(string Text) : MdBlock;
internal sealed record MdQuoteBlock(string Text) : MdBlock;
internal sealed record MdListBlock(bool Ordered, IReadOnlyList<string> Items) : MdBlock;
internal sealed record MdCodeBlock(string Language, string Code) : MdBlock;
internal sealed record MdDividerBlock : MdBlock;

internal enum MdInlineKind { Text, Bold, Italic, Code, Strike, Link }
internal sealed record MdInline(MdInlineKind Kind, string Text, string? Url = null);

/// <summary>
/// 轻量零依赖 WPF Fluent Markdown 渲染器（支持标题、列表、引用、代码块、分割线及行内粗体/斜体/代码/删除线/链接），
/// 全部配色采用 DynamicResource，支持浅色与深色系统主题实时自适应。
/// </summary>
internal static class MarkdownRenderer
{
    private static readonly Regex HeadingRegex = new(@"^(#{1,4})\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex OrderedItemRegex = new(@"^\d+\.\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex UnorderedItemRegex = new(@"^[-*•]\s+(.+)$", RegexOptions.Compiled);
    private static readonly Regex DividerRegex = new(@"^([-*_])\1{2,}$", RegexOptions.Compiled);
    private static readonly Regex WinPathRegex = new(@"(?<![`A-Za-z0-9_])([A-Za-z]:\\[^\s，。,;；)）\]】""'<>]+)", RegexOptions.Compiled);
    private static readonly Regex UuidRegex = new(@"(?<![`A-Za-z0-9-])([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?![`A-Za-z0-9-])", RegexOptions.Compiled);
    private static readonly Regex FileTokenRegex = new(@"(?<![`\\/A-Za-z0-9_.-])([A-Za-z0-9_.-]+\.(?:json|pth|py|pyc|exe|zip|bot|db3|db|log|xml|cfg|txt))(?![`A-Za-z0-9_.-])", RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex HexHashRegex = new(@"(?<![`A-Za-z0-9])([0-9a-fA-F]{16,64})(?![`A-Za-z0-9])", RegexOptions.Compiled);
    private static readonly Regex ExplicitMdRegex = new(@"(^|\n)(#{1,3}\s|[-*]\s|\d+\.\s|>\s|```)|\*\*[^*]+\*\*|`[^`]+`|\[[^\]]+\]\([^)]+\)", RegexOptions.Compiled);
    private static readonly Regex DecoratedBannerRegex = new(@"^-{2,}\s*(.+?)\s*-{2,}$", RegexOptions.Compiled);

    public static IReadOnlyList<MdBlock> ParseBlocks(string? markdown)
    {
        var blocks = new List<MdBlock>();
        if (string.IsNullOrWhiteSpace(markdown)) return blocks;

        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var i = 0;
        while (i < lines.Length)
        {
            var raw = lines[i];
            var trimmed = raw.Trim();

            if (trimmed.Length == 0)
            {
                i++;
                continue;
            }

            // Fenced code block ```lang
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                var lang = trimmed[3..].Trim();
                var sb = new StringBuilder();
                i++;
                while (i < lines.Length && !lines[i].Trim().StartsWith("```", StringComparison.Ordinal))
                {
                    if (sb.Length > 0) sb.Append('\n');
                    sb.Append(lines[i]);
                    i++;
                }
                if (i < lines.Length) i++; // consume closing ```
                blocks.Add(new MdCodeBlock(lang, sb.ToString()));
                continue;
            }

            // Horizontal rule
            if (DividerRegex.IsMatch(trimmed))
            {
                blocks.Add(new MdDividerBlock());
                i++;
                continue;
            }

            // Heading
            var hm = HeadingRegex.Match(trimmed);
            if (hm.Success)
            {
                blocks.Add(new MdHeadingBlock(hm.Groups[1].Value.Length, hm.Groups[2].Value.Trim()));
                i++;
                continue;
            }

            // Blockquote
            if (trimmed.StartsWith('>'))
            {
                var qLines = new List<string>();
                while (i < lines.Length && lines[i].Trim().StartsWith('>'))
                {
                    var q = lines[i].Trim()[1..].TrimStart();
                    qLines.Add(q);
                    i++;
                }
                blocks.Add(new MdQuoteBlock(string.Join("\n", qLines)));
                continue;
            }

            // Unordered list
            var um = UnorderedItemRegex.Match(trimmed);
            if (um.Success)
            {
                var items = new List<string>();
                while (i < lines.Length)
                {
                    var cur = lines[i].Trim();
                    var m = UnorderedItemRegex.Match(cur);
                    if (!m.Success) break;
                    items.Add(m.Groups[1].Value.Trim());
                    i++;
                }
                blocks.Add(new MdListBlock(false, items));
                continue;
            }

            // Ordered list
            var om = OrderedItemRegex.Match(trimmed);
            if (om.Success)
            {
                var items = new List<string>();
                while (i < lines.Length)
                {
                    var cur = lines[i].Trim();
                    var m = OrderedItemRegex.Match(cur);
                    if (!m.Success) break;
                    items.Add(m.Groups[1].Value.Trim());
                    i++;
                }
                blocks.Add(new MdListBlock(true, items));
                continue;
            }

            // Paragraph (merge consecutive plain lines)
            var pLines = new List<string>();
            while (i < lines.Length)
            {
                var cur = lines[i].Trim();
                if (cur.Length == 0
                    || cur.StartsWith("```", StringComparison.Ordinal)
                    || cur.StartsWith('>')
                    || DividerRegex.IsMatch(cur)
                    || HeadingRegex.IsMatch(cur)
                    || UnorderedItemRegex.IsMatch(cur)
                    || OrderedItemRegex.IsMatch(cur))
                {
                    break;
                }
                pLines.Add(cur);
                i++;
            }
            blocks.Add(new MdParagraphBlock(string.Join("\n", pLines)));
        }

        return blocks;
    }

    /// <summary>
    /// 解析行内 Markdown（`code`、**bold**、*italic*、~~strike~~、[text](url)），
    /// 刻意不把单词内下划线 _ 识别为斜体，防止 Python/影刀路径（如 shared_venv、xbot_robot）被误渲染。
    /// </summary>
    public static IReadOnlyList<MdInline> ParseInlines(string? text)
    {
        var result = new List<MdInline>();
        if (string.IsNullOrEmpty(text)) return result;

        var plain = new StringBuilder();
        void FlushPlain()
        {
            if (plain.Length > 0)
            {
                result.Add(new MdInline(MdInlineKind.Text, plain.ToString()));
                plain.Clear();
            }
        }

        var i = 0;
        var n = text.Length;
        while (i < n)
        {
            // Inline code: `...`
            if (text[i] == '`')
            {
                var end = text.IndexOf('`', i + 1);
                if (end > i + 1)
                {
                    FlushPlain();
                    result.Add(new MdInline(MdInlineKind.Code, text[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }
            }

            // Bold: **...**
            if (i + 1 < n && text[i] == '*' && text[i + 1] == '*')
            {
                var end = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushPlain();
                    result.Add(new MdInline(MdInlineKind.Bold, text[(i + 2)..end]));
                    i = end + 2;
                    continue;
                }
            }

            // Strikethrough: ~~...~~
            if (i + 1 < n && text[i] == '~' && text[i + 1] == '~')
            {
                var end = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (end > i + 2)
                {
                    FlushPlain();
                    result.Add(new MdInline(MdInlineKind.Strike, text[(i + 2)..end]));
                    i = end + 2;
                    continue;
                }
            }

            // Link: [label](url)
            if (text[i] == '[')
            {
                var closeBracket = text.IndexOf(']', i + 1);
                if (closeBracket > i + 1 && closeBracket + 1 < n && text[closeBracket + 1] == '(')
                {
                    var closeParen = text.IndexOf(')', closeBracket + 2);
                    if (closeParen > closeBracket + 2)
                    {
                        var label = text[(i + 1)..closeBracket];
                        var url = text[(closeBracket + 2)..closeParen].Trim();
                        FlushPlain();
                        result.Add(new MdInline(MdInlineKind.Link, label, url));
                        i = closeParen + 1;
                        continue;
                    }
                }
            }

            // Italic: *...* (must not start/end with whitespace and not be **)
            if (text[i] == '*' && i + 1 < n && text[i + 1] != '*' && !char.IsWhiteSpace(text[i + 1]))
            {
                var end = text.IndexOf('*', i + 1);
                if (end > i + 1 && !char.IsWhiteSpace(text[end - 1]))
                {
                    FlushPlain();
                    result.Add(new MdInline(MdInlineKind.Italic, text[(i + 1)..end]));
                    i = end + 1;
                    continue;
                }
            }

            plain.Append(text[i]);
            i++;
        }

        FlushPlain();
        return result;
    }


    /// <summary>
    /// 将单条日志规范为直接可读的行内 Markdown（保留换行、高亮路径/UUID/文件名/哈希，不生成二级展开树）。
    /// </summary>
    public static string FormatInlineLog(string rawMessage)
    {
        var clean = (rawMessage ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (clean.Length == 0) return "";

        var bm = DecoratedBannerRegex.Match(clean);
        if (bm.Success)
        {
            var title = HighlightInlineTokens(bm.Groups[1].Value.Trim());
            return $"**{title}**";
        }

        if (ExplicitMdRegex.IsMatch(clean))
        {
            return clean;
        }

        return HighlightInlineTokens(clean);
    }

    public static string HighlightInlineTokens(string text)
    {
        if (string.IsNullOrEmpty(text)) return text;
        var s = WinPathRegex.Replace(text, "`$1`");
        s = UuidRegex.Replace(s, "`$1`");
        s = FileTokenRegex.Replace(s, "`$1`");
        s = HexHashRegex.Replace(s, "`$1`");
        return s;
    }

    public static void PopulateInlines(InlineCollection inlines, string? text, bool compact = false)
    {
        inlines.Clear();
        foreach (var token in ParseInlines(text))
        {
            switch (token.Kind)
            {
                case MdInlineKind.Bold:
                {
                    var run = new Run(token.Text) { FontWeight = FontWeights.SemiBold };
                    run.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorPrimaryBrush");
                    inlines.Add(run);
                    break;
                }
                case MdInlineKind.Italic:
                {
                    var run = new Run(token.Text) { FontStyle = FontStyles.Italic };
                    run.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorSecondaryBrush");
                    inlines.Add(run);
                    break;
                }
                case MdInlineKind.Strike:
                {
                    var run = new Run(token.Text) { TextDecorations = TextDecorations.Strikethrough };
                    run.SetResourceReference(TextElement.ForegroundProperty, "TextFillColorTertiaryBrush");
                    inlines.Add(run);
                    break;
                }
                case MdInlineKind.Code:
                {
                    // 窄空格 + 主题底色 + 等宽字体，既有行内代码胶囊质感又能自然跨行折行
                    var span = new Span(new Run($"\u2009{token.Text}\u2009"))
                    {
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                        FontSize = compact ? 11.2 : 11.5
                    };
                    span.SetResourceReference(TextElement.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                    span.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                    inlines.Add(span);
                    break;
                }
                case MdInlineKind.Link:
                {
                    var link = new Hyperlink(new Run(token.Text))
                    {
                        ToolTip = token.Url,
                        TextDecorations = TextDecorations.Underline
                    };
                    link.SetResourceReference(TextElement.ForegroundProperty, "AccentTextFillColorPrimaryBrush");
                    var targetUrl = token.Url;
                    link.Click += (_, _) =>
                    {
                        if (!string.IsNullOrWhiteSpace(targetUrl) &&
                            (targetUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
                             targetUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)))
                        {
                            try { Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true }); } catch { }
                        }
                    };
                    inlines.Add(link);
                    break;
                }
                default:
                {
                    inlines.Add(new Run(token.Text));
                    break;
                }
            }
        }
    }

    public static UIElement BuildBlocksVisual(string? markdown)
    {
        var panel = new StackPanel { Orientation = Orientation.Vertical };
        var blocks = ParseBlocks(markdown);
        for (var idx = 0; idx < blocks.Count; idx++)
        {
            var block = blocks[idx];
            var topMargin = idx == 0 ? 0.0 : 6.0;

            switch (block)
            {
                case MdHeadingBlock h:
                {
                    var tb = new TextBlock
                    {
                        FontSize = h.Level switch { 1 => 15, 2 => 13.5, 3 => 12.5, _ => 12 },
                        FontWeight = FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 19,
                        Margin = new Thickness(0, idx == 0 ? 0 : 8, 0, 2)
                    };
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                    PopulateInlines(tb.Inlines, h.Text);
                    panel.Children.Add(tb);
                    break;
                }
                case MdParagraphBlock p:
                {
                    var tb = new TextBlock
                    {
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 19,
                        Margin = new Thickness(0, topMargin, 0, 0)
                    };
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                    PopulateInlines(tb.Inlines, p.Text);
                    panel.Children.Add(tb);
                    break;
                }
                case MdQuoteBlock q:
                {
                    var border = new Border
                    {
                        BorderThickness = new Thickness(3, 0, 0, 0),
                        CornerRadius = new CornerRadius(0, 6, 6, 0),
                        Padding = new Thickness(10, 6, 10, 6),
                        Margin = new Thickness(0, topMargin, 0, 0)
                    };
                    border.SetResourceReference(Border.BorderBrushProperty, "AccentFillColorDefaultBrush");
                    border.SetResourceReference(Border.BackgroundProperty, "SubtleFillColorSecondaryBrush");
                    var tb = new TextBlock
                    {
                        FontSize = 12,
                        TextWrapping = TextWrapping.Wrap,
                        LineHeight = 18
                    };
                    tb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
                    PopulateInlines(tb.Inlines, q.Text);
                    border.Child = tb;
                    panel.Children.Add(border);
                    break;
                }
                case MdListBlock list:
                {
                    var listPanel = new StackPanel { Margin = new Thickness(0, topMargin, 0, 0) };
                    for (var li = 0; li < list.Items.Count; li++)
                    {
                        var row = new Grid { Margin = new Thickness(0, li == 0 ? 0 : 3, 0, 0) };
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(list.Ordered ? 22 : 14) });
                        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                        if (list.Ordered)
                        {
                            var num = new TextBlock
                            {
                                Text = $"{li + 1}.",
                                FontSize = 11.5,
                                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                                VerticalAlignment = VerticalAlignment.Top,
                                Margin = new Thickness(0, 1, 4, 0)
                            };
                            num.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
                            Grid.SetColumn(num, 0);
                            row.Children.Add(num);
                        }
                        else
                        {
                            var dot = new Border
                            {
                                Width = 4.5,
                                Height = 4.5,
                                CornerRadius = new CornerRadius(2.25),
                                HorizontalAlignment = HorizontalAlignment.Left,
                                VerticalAlignment = VerticalAlignment.Top,
                                Margin = new Thickness(3, 7, 0, 0)
                            };
                            dot.SetResourceReference(Border.BackgroundProperty, "AccentFillColorDefaultBrush");
                            Grid.SetColumn(dot, 0);
                            row.Children.Add(dot);
                        }

                        var itemTb = new TextBlock
                        {
                            FontSize = 12,
                            TextWrapping = TextWrapping.Wrap,
                            LineHeight = 19
                        };
                        itemTb.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorPrimaryBrush");
                        PopulateInlines(itemTb.Inlines, list.Items[li]);
                        Grid.SetColumn(itemTb, 1);
                        row.Children.Add(itemTb);
                        listPanel.Children.Add(row);
                    }
                    panel.Children.Add(listPanel);
                    break;
                }
                case MdCodeBlock code:
                {
                    var card = new Border
                    {
                        CornerRadius = new CornerRadius(6),
                        BorderThickness = new Thickness(1),
                        Padding = new Thickness(10, 7, 10, 7),
                        Margin = new Thickness(0, topMargin, 0, 0)
                    };
                    card.SetResourceReference(Border.BackgroundProperty, "CardBackgroundFillColorSecondaryBrush");
                    card.SetResourceReference(Border.BorderBrushProperty, "CardStrokeColorDefaultBrush");

                    var inner = new StackPanel();
                    if (!string.IsNullOrWhiteSpace(code.Language))
                    {
                        var langTag = new TextBlock
                        {
                            Text = code.Language.ToUpperInvariant(),
                            FontSize = 9.5,
                            FontWeight = FontWeights.SemiBold,
                            Margin = new Thickness(0, 0, 0, 4)
                        };
                        langTag.SetResourceReference(TextBlock.ForegroundProperty, "TextFillColorTertiaryBrush");
                        inner.Children.Add(langTag);
                    }

                    var codeBox = new TextBox
                    {
                        Style = null,
                        Text = code.Code,
                        IsReadOnly = true,
                        BorderThickness = new Thickness(0),
                        Background = Brushes.Transparent,
                        Padding = new Thickness(0),
                        FontFamily = new FontFamily("Cascadia Mono, Consolas, Courier New"),
                        FontSize = 11.5,
                        TextWrapping = TextWrapping.Wrap,
                        IsTabStop = false
                    };
                    codeBox.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
                    // 滚轮事件透传给外层日志 ScrollViewer，避免光标落入代码块时卡住列表滚动
                    codeBox.PreviewMouseWheel += (s, e) =>
                    {
                        if (e.Handled) return;
                        e.Handled = true;
                        var parent = VisualTreeHelper.GetParent((DependencyObject)s) as UIElement;
                        parent?.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta)
                        {
                            RoutedEvent = UIElement.MouseWheelEvent,
                            Source = s
                        });
                    };
                    inner.Children.Add(codeBox);
                    card.Child = inner;
                    panel.Children.Add(card);
                    break;
                }
                case MdDividerBlock:
                {
                    var line = new Border
                    {
                        Height = 1,
                        Margin = new Thickness(0, topMargin + 2, 0, 2)
                    };
                    line.SetResourceReference(Border.BackgroundProperty, "DividerStrokeColorDefaultBrush");
                    panel.Children.Add(line);
                    break;
                }
            }
        }
        return panel;
    }
}

public static class MarkdownBehavior
{
    public static readonly DependencyProperty MarkdownProperty = DependencyProperty.RegisterAttached(
        "Markdown", typeof(string), typeof(MarkdownBehavior),
        new PropertyMetadata(null, OnMarkdownChanged));

    public static readonly DependencyProperty InlineMarkdownProperty = DependencyProperty.RegisterAttached(
        "InlineMarkdown", typeof(string), typeof(MarkdownBehavior),
        new PropertyMetadata(null, OnInlineMarkdownChanged));

    public static string? GetMarkdown(DependencyObject obj) => (string?)obj.GetValue(MarkdownProperty);
    public static void SetMarkdown(DependencyObject obj, string? value) => obj.SetValue(MarkdownProperty, value);

    public static string? GetInlineMarkdown(DependencyObject obj) => (string?)obj.GetValue(InlineMarkdownProperty);
    public static void SetInlineMarkdown(DependencyObject obj, string? value) => obj.SetValue(InlineMarkdownProperty, value);

    private static void OnMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ContentControl host)
        {
            host.Content = MarkdownRenderer.BuildBlocksVisual(e.NewValue as string);
        }
    }

    private static void OnInlineMarkdownChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextBlock tb)
        {
            MarkdownRenderer.PopulateInlines(tb.Inlines, e.NewValue as string, compact: true);
        }
    }
}
