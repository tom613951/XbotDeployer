using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace XbotDeployer;

public enum DeleteAppMode
{
    Cancel = 0,
    CloudAndLocal = 1,
    LocalOnly = 2
}

/// <summary>
/// 统一 WinUI 3 Fluent 模态对话框。全部通过原生 ShowDialog() 嵌套消息循环弹出，
/// 杜绝 ShowDialogAsync().GetAwaiter().GetResult() 在 Closing 等事件中引发的 Dispatcher 死锁。
/// </summary>
internal static class Dialogs
{
    private enum DialogTone { Info, Warn, Error, Confirm }

    public static void Info(string message, string title = "提示") =>
        Show(message, title, DialogTone.Info);

    public static void Warn(string message, string title = "提示") =>
        Show(message, title, DialogTone.Warn);

    public static void Error(string message, string title = "错误") =>
        Show(message, title, DialogTone.Error);

    public static bool Confirm(string message, string title = "确认操作") =>
        Show(message, title, DialogTone.Confirm);

    private static Window? ResolveOwner()
    {
        var app = Application.Current;
        if (app is null) return null;
        var active = app.Windows.OfType<Window>().FirstOrDefault(w => w.IsActive && w.IsLoaded && w.IsVisible);
        if (active is not null) return active;
        var main = app.MainWindow;
        if (main is { IsLoaded: true, IsVisible: true }) return main;
        return app.Windows.OfType<Window>().LastOrDefault(w => w.IsLoaded && w.IsVisible);
    }

    private static FluentWindow CreateModalWindow(string title, double width)
    {
        var owner = ResolveOwner();
        var win = new FluentWindow
        {
            Title = title,
            Width = width,
            SizeToContent = SizeToContent.Height,
            MaxHeight = Math.Max(420, SystemParameters.WorkArea.Height * 0.8),
            WindowStartupLocation = owner is not null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            WindowBackdropType = WindowBackdropType.Mica,
            ExtendsContentIntoTitleBar = true,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false
        };
        try { SystemThemeWatcher.Watch(win); } catch { }
        if (owner is not null)
        {
            win.Owner = owner;
        }
        return win;
    }

    private static Grid WrapWithTitleBar(string title, UIElement content)
    {
        var outer = new Grid();
        outer.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        outer.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var titleBar = new TitleBar
        {
            Title = title,
            ShowMaximize = false,
            ShowMinimize = false
        };
        Grid.SetRow(titleBar, 0);
        Grid.SetRow(content, 1);
        outer.Children.Add(titleBar);
        outer.Children.Add(content);
        return outer;
    }

    private static bool Show(string message, string title, DialogTone tone)
    {
        var isConfirm = tone == DialogTone.Confirm;
        var win = CreateModalWindow(title, width: 440);

        var rootGrid = new Grid { Margin = new Thickness(22, 20, 22, 18) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // 标题行 + 语义图标
        var header = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
        var (symbol, brushKey) = tone switch
        {
            DialogTone.Error => (SymbolRegular.ErrorCircle24, "SystemFillColorCriticalBrush"),
            DialogTone.Warn => (SymbolRegular.Warning24, "SystemFillColorCautionBrush"),
            DialogTone.Confirm => (SymbolRegular.QuestionCircle24, "AccentTextFillColorPrimaryBrush"),
            _ => (SymbolRegular.Info24, "AccentTextFillColorPrimaryBrush")
        };
        var icon = new SymbolIcon(symbol) { FontSize = 20, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 9, 0) };
        icon.SetResourceReference(Control.ForegroundProperty, brushKey);
        var lblTitle = new Wpf.Ui.Controls.TextBlock
        {
            Text = title,
            FontSize = 15,
            FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        header.Children.Add(icon);
        header.Children.Add(lblTitle);
        Grid.SetRow(header, 0);
        rootGrid.Children.Add(header);

        // 可滚动、可选择复制的正文
        var scroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            MaxHeight = 280,
            Margin = new Thickness(0, 0, 0, 18)
        };
        var txtMsg = new System.Windows.Controls.TextBox
        {
            Text = message,
            IsReadOnly = true,
            BorderThickness = new Thickness(0),
            Background = System.Windows.Media.Brushes.Transparent,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 13,
            Padding = new Thickness(0),
            IsTabStop = false
        };
        txtMsg.SetResourceReference(Control.ForegroundProperty, "TextFillColorPrimaryBrush");
        scroll.Content = txtMsg;
        Grid.SetRow(scroll, 1);
        rootGrid.Children.Add(scroll);

        // 底部按钮栏
        var btnPanel = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Grid.SetRow(btnPanel, 2);

        if (isConfirm)
        {
            var btnCancel = new Wpf.Ui.Controls.Button
            {
                Content = "取消",
                MinWidth = 84,
                Margin = new Thickness(0, 0, 8, 0),
                IsCancel = true
            };
            btnCancel.Click += (_, _) => win.DialogResult = false;
            btnPanel.Children.Add(btnCancel);
        }

        var btnPrimary = new Wpf.Ui.Controls.Button
        {
            Content = isConfirm ? "确定" : "知道了",
            Appearance = tone == DialogTone.Error ? ControlAppearance.Danger : ControlAppearance.Primary,
            MinWidth = 88,
            IsDefault = true,
            IsCancel = !isConfirm
        };
        btnPrimary.Click += (_, _) => win.DialogResult = true;
        btnPanel.Children.Add(btnPrimary);
        rootGrid.Children.Add(btnPanel);

        win.Content = WrapWithTitleBar(title, rootGrid);
        win.Loaded += (_, _) =>
        {
            UiMotion.FadeIn(rootGrid, 150, 5);
            btnPrimary.Focus();
        };
        var dialogResult = win.ShowDialog() == true;
        return isConfirm && dialogResult;
    }

    public static DeleteAppMode ConfirmDeleteWithOptions(string appName)
    {
        var win = CreateModalWindow("删除应用确认", width: 500);

        var rootGrid = new Grid { Margin = new Thickness(24) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var headerPanel = new StackPanel { Margin = new Thickness(0, 0, 0, 16) };
        var lblTitle = new Wpf.Ui.Controls.TextBlock
        {
            Text = $"确定要删除应用【{appName}】吗？",
            FontSize = 15,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var lblSubtitle = new Wpf.Ui.Controls.TextBlock
        {
            Text = "请选择本次操作的执行方式：",
            FontSize = 12
        };
        lblSubtitle.SetResourceReference(Wpf.Ui.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        headerPanel.Children.Add(lblTitle);
        headerPanel.Children.Add(lblSubtitle);
        Grid.SetRow(headerPanel, 0);
        rootGrid.Children.Add(headerPanel);

        var optionsPanel = new StackPanel();

        var rbLocalOnly = new RadioButton
        {
            GroupName = "DeleteOption",
            IsChecked = true,
            Margin = new Thickness(0, 0, 0, 14)
        };
        var rb1Content = new StackPanel();
        rb1Content.Children.Add(new Wpf.Ui.Controls.TextBlock
        {
            Text = "仅清除本地缓存与文件 [默认推荐，防误删]",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        });
        var rb1Desc = new Wpf.Ui.Controls.TextBlock
        {
            Text = "仅删除本电脑上的本地代码目录以释放空间；保留影刀云端空间，可在影刀中随时重新下载。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        rb1Desc.SetResourceReference(Wpf.Ui.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        rb1Content.Children.Add(rb1Desc);
        rbLocalOnly.Content = rb1Content;
        optionsPanel.Children.Add(rbLocalOnly);

        var rbCloudAndLocal = new RadioButton
        {
            GroupName = "DeleteOption",
            IsChecked = false,
            Margin = new Thickness(0, 0, 0, 6)
        };
        var rb2Content = new StackPanel();
        var rb2Title = new Wpf.Ui.Controls.TextBlock
        {
            Text = "彻底删除（本地与影刀云端同步销毁）[高危操作]",
            FontWeight = FontWeights.SemiBold,
            FontSize = 13
        };
        rb2Title.SetResourceReference(Wpf.Ui.Controls.TextBlock.ForegroundProperty, "SystemFillColorCriticalBrush");
        rb2Content.Children.Add(rb2Title);
        var rb2Desc = new Wpf.Ui.Controls.TextBlock
        {
            Text = "彻底清理本地代码，并在确认当前影刀客户端登录账号一致时调用官方网关注销云端应用。",
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 0)
        };
        rb2Desc.SetResourceReference(Wpf.Ui.Controls.TextBlock.ForegroundProperty, "TextFillColorSecondaryBrush");
        rb2Content.Children.Add(rb2Desc);
        rbCloudAndLocal.Content = rb2Content;
        optionsPanel.Children.Add(rbCloudAndLocal);

        Grid.SetRow(optionsPanel, 1);
        rootGrid.Children.Add(optionsPanel);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        Grid.SetRow(btnPanel, 2);

        var btnCancel = new Wpf.Ui.Controls.Button
        {
            Content = "取消",
            Width = 90,
            Margin = new Thickness(0, 0, 10, 0),
            IsCancel = true
        };

        var btnConfirm = new Wpf.Ui.Controls.Button
        {
            Content = "确认删除",
            Appearance = ControlAppearance.Danger,
            Width = 100,
            IsDefault = true
        };

        var selectedMode = DeleteAppMode.Cancel;

        btnConfirm.Click += (_, _) =>
        {
            selectedMode = rbCloudAndLocal.IsChecked == true
                ? DeleteAppMode.CloudAndLocal
                : DeleteAppMode.LocalOnly;
            win.DialogResult = true;
        };

        btnCancel.Click += (_, _) =>
        {
            selectedMode = DeleteAppMode.Cancel;
            win.DialogResult = false;
        };

        btnPanel.Children.Add(btnCancel);
        btnPanel.Children.Add(btnConfirm);
        rootGrid.Children.Add(btnPanel);

        win.Content = WrapWithTitleBar("删除应用确认", rootGrid);
        win.Loaded += (_, _) => UiMotion.FadeIn(rootGrid, 180, 6);
        win.ShowDialog();

        return selectedMode;
    }

    public static string? Prompt(string promptText, string defaultText = "", string title = "重命名应用")
    {
        var win = CreateModalWindow(title, width: 420);

        var rootGrid = new Grid { Margin = new Thickness(20) };
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        rootGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var lblPrompt = new Wpf.Ui.Controls.TextBlock
        {
            Text = promptText,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 12)
        };
        Grid.SetRow(lblPrompt, 0);
        rootGrid.Children.Add(lblPrompt);

        var txtInput = new Wpf.Ui.Controls.TextBox
        {
            Text = defaultText,
            VerticalAlignment = VerticalAlignment.Center,
            ClearButtonEnabled = true
        };
        Grid.SetRow(txtInput, 1);
        rootGrid.Children.Add(txtInput);

        var btnPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };
        Grid.SetRow(btnPanel, 2);

        var btnCancel = new Wpf.Ui.Controls.Button
        {
            Content = "取消",
            Width = 84,
            Margin = new Thickness(0, 0, 8, 0),
            IsCancel = true
        };

        var btnOk = new Wpf.Ui.Controls.Button
        {
            Content = "确定",
            Appearance = ControlAppearance.Primary,
            Width = 84,
            IsDefault = true
        };

        string? result = null;

        btnOk.Click += (_, _) =>
        {
            result = txtInput.Text;
            win.DialogResult = true;
        };

        btnCancel.Click += (_, _) => win.DialogResult = false;

        txtInput.KeyDown += (_, ke) =>
        {
            if (ke.Key == Key.Enter)
            {
                result = txtInput.Text;
                win.DialogResult = true;
            }
            else if (ke.Key == Key.Escape)
            {
                win.DialogResult = false;
            }
        };

        btnPanel.Children.Add(btnCancel);
        btnPanel.Children.Add(btnOk);
        rootGrid.Children.Add(btnPanel);

        win.Content = WrapWithTitleBar(title, rootGrid);
        win.Loaded += (_, _) =>
        {
            UiMotion.FadeIn(rootGrid, 160, 5);
            txtInput.Focus();
            txtInput.SelectAll();
        };

        return win.ShowDialog() == true ? result : null;
    }
}
