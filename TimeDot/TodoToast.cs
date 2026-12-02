using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace TimeDot;

/// <summary>待办到期提醒:右下角纸感弹窗。不抢焦点、12 秒后自动淡出;
/// 点"查看待办"唤出待办面板。独立窗口承载——主窗是随球走的异形窗,
/// 几何钉在球心附近,没法在屏幕角落常驻;本窗纯 WPF 无 WebView,
/// 可直接用 AllowsTransparency(主窗那套 WindowChrome 玻璃方案是为 HwndHost 让路)。</summary>
public sealed class TodoToast : Window
{
    private readonly DispatcherTimer _life = new() { Interval = TimeSpan.FromSeconds(12) };
    private bool _closing;

    public string TodoId { get; }
    /// <summary>窗口真正关闭后触发:主窗据此重排剩余弹窗的堆叠位置。</summary>
    public event Action<TodoToast>? Removed;
    /// <summary>点"查看待办":主窗唤出球并展开待办面板。</summary>
    public event Action<TodoToast>? ViewRequested;

    public TodoToast(string todoId, string text, string dueInfo, bool overdue)
    {
        TodoId = todoId;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        Width = 320;
        SizeToContent = SizeToContent.Height;
        WindowStartupLocation = WindowStartupLocation.Manual;
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        Opacity = 0;

        var accent = Color.FromRgb(0xC0, 0x45, 0x22);   // 朱砂
        var danger = Color.FromRgb(0xAD, 0x2B, 0x2B);   // 逾期红
        var barColor = overdue ? danger : accent;
        var ink = Color.FromRgb(0x26, 0x23, 0x1E);
        var sub = Color.FromRgb(0x6B, 0x65, 0x5A);
        var faint = Color.FromRgb(0x98, 0x91, 0x7F);

        // 纸卡 + 左侧色条(逾期红/临近朱砂)
        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(0xF5, 0xF7, 0xF5, 0xEF)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x4D, 0xC0, 0x45, 0x22)),
            BorderThickness = new Thickness(1),
            Margin = new Thickness(10), // 投影留白
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            { Color = Colors.Black, BlurRadius = 22, ShadowDepth = 6, Opacity = 0.28, Direction = 270 },
        };
        var root = new Grid();
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var bar = new Border
        {
            Width = 3.5,
            CornerRadius = new CornerRadius(2),
            Background = new SolidColorBrush(barColor),
            Margin = new Thickness(9, 12, 0, 12),
        };
        Grid.SetColumn(bar, 0);
        root.Children.Add(bar);

        var body = new StackPanel { Margin = new Thickness(11, 10, 12, 10) };
        Grid.SetColumn(body, 1);
        root.Children.Add(body);

        // 头部:铃铛 + 标题 + 关闭×
        var head = new Grid();
        var headLeft = new StackPanel { Orientation = Orientation.Horizontal };
        headLeft.Children.Add(new TextBlock
        {
            Text = "\uE7ED",
            FontFamily = new FontFamily("Segoe MDL2 Assets"),
            FontSize = 11,
            Foreground = new SolidColorBrush(barColor),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 6, 0),
        });
        headLeft.Children.Add(new TextBlock
        {
            Text = overdue ? "待办已逾期" : "待办即将到期",
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(barColor),
            VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(headLeft);
        var closeBtn = MakeChip("\uE711", "关闭", faint, Color.FromArgb(0x0A, 0, 0, 0));
        closeBtn.HorizontalAlignment = HorizontalAlignment.Right;
        closeBtn.Click += (_, _) => Dismiss();
        head.Children.Add(closeBtn);
        body.Children.Add(head);

        body.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = new SolidColorBrush(ink),
            TextWrapping = TextWrapping.Wrap,
            MaxHeight = 56,
            TextTrimming = TextTrimming.CharacterEllipsis,
            Margin = new Thickness(0, 6, 0, 0),
        });
        body.Children.Add(new TextBlock
        {
            Text = dueInfo,
            FontSize = 10.5,
            Foreground = new SolidColorBrush(overdue ? danger : sub),
            Margin = new Thickness(0, 3, 0, 0),
        });

        // 底部操作:查看待办(强调) / 知道了(弱化)
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 9, 0, 0),
        };
        var viewBtn = MakeChip("查看待办", "展开待办面板", Colors.White, accent);
        viewBtn.FontWeight = FontWeights.SemiBold;
        viewBtn.Click += (_, _) => { ViewRequested?.Invoke(this); Dismiss(); };
        var okBtn = MakeChip("知道了", "关闭提醒", sub, Color.FromArgb(0x0F, 0, 0, 0));
        okBtn.Margin = new Thickness(6, 0, 0, 0);
        okBtn.Click += (_, _) => Dismiss();
        actions.Children.Add(viewBtn);
        actions.Children.Add(okBtn);
        body.Children.Add(actions);

        card.Child = root;
        Content = card;

        // 入场:淡入 + 轻微上浮;生命周期定时器只在显示期间走
        _life.Tick += (_, _) => Dismiss();
        Loaded += (_, _) =>
        {
            var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
            BeginAnimation(OpacityProperty, fade);
            _life.Start();
        };
        Closed += (_, _) => { _life.Stop(); Removed?.Invoke(this); };
    }

    /// <summary>小按钮:圆角芯片(图标或文字),模板代码生成免 XAML。</summary>
    private static Button MakeChip(string content, string tip, Color fg, Color bg)
    {
        var isIcon = content.Length == 1 && content[0] >= '\uE000';
        var factory = new FrameworkElementFactory(typeof(Border));
        factory.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        factory.SetValue(Border.BackgroundProperty, new SolidColorBrush(bg));
        factory.SetValue(Border.PaddingProperty, new Thickness(isIcon ? 5 : 10, 3, isIcon ? 5 : 10, 3));
        var txt = new FrameworkElementFactory(typeof(TextBlock));
        txt.SetValue(TextBlock.TextProperty, content);
        txt.SetValue(TextBlock.FontFamilyProperty, isIcon ? new FontFamily("Segoe MDL2 Assets") : new FontFamily("Segoe UI, Microsoft YaHei UI"));
        txt.SetValue(TextBlock.FontSizeProperty, isIcon ? 9.0 : 11.0);
        txt.SetValue(TextBlock.ForegroundProperty, new SolidColorBrush(fg));
        txt.SetValue(TextBlock.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        txt.SetValue(TextBlock.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.AppendChild(txt);
        return new Button
        {
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
            ToolTip = tip,
            Template = new ControlTemplate(typeof(Button)) { VisualTree = factory },
        };
    }

    /// <summary>淡出后关闭(幂等:自动到期与手动关闭可能竞态)。</summary>
    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _life.Stop();
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(140))
        { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseIn } };
        fade.Completed += (_, _) => Close();
        BeginAnimation(OpacityProperty, fade);
    }
}