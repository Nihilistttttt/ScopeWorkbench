using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>「界面参数微调」页：实时调整下拉框宽度/字号/对齐、输入框字号/对齐等，并即时预览、关闭即保存。</summary>
public sealed class UiSettingsWindow : Window
{
    private UiSettings _s;
    private readonly Action<UiSettings> _onChanged;
    private StackPanel _panel = null!;

    public UiSettingsWindow(UiSettings current, Action<UiSettings> onChanged)
    {
        _s = current.Clone();
        _onChanged = onChanged;
        Title = "界面参数微调";
        Width = 640;
        Height = 820;
        MinWidth = 540;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFB));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        // B0（样式上移）守卫：同 PresetEditorWindow——本窗历史上只吃到 App 级"无箭头 ComboBox"，
        // 其余控件（Button/TextBlock）是 WPF 默认外观，这里恢复到旧口径。
        WindowStyleScope.PreserveLegacyLook(this);
        Build();
    }

    private void Build()
    {
        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new TextBlock
        {
            Text = "界面参数微调（改动实时预览，关闭即保存）",
            FontWeight = FontWeights.SemiBold,
            FontSize = 14,
            Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A))
        };
        Grid.SetRow(head, 0);
        root.Children.Add(head);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 0) };
        _panel = new StackPanel();
        scroll.Content = _panel;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var reset = new Button { Content = "恢复默认", MinWidth = 88, Height = 32 };
        reset.Click += (_, _) =>
        {
            _s = new UiSettings();
            _onChanged(_s.Clone());
            _panel.Children.Clear();
            BuildSections();
        };
        var close = new Button { Content = "关闭", MinWidth = 88, Height = 32, Margin = new Thickness(10, 0, 0, 0), IsDefault = true };
        close.Click += (_, _) => Close();
        btns.Children.Add(reset);
        btns.Children.Add(close);
        Grid.SetRow(btns, 2);
        root.Children.Add(btns);

        Content = root;
        BuildSections();
    }

    private void BuildSections()
    {
        _panel.Children.Add(Section("下拉框（ComboBox）"));
        _panel.Children.Add(Choice("宽度模式",
            new[] { "按最长选项", "固定统一宽度", "关闭(不自动)" },
            new[] { "Longest", "Fixed", "Off" },
            _s.ComboWidthMode, v => _s.ComboWidthMode = v));
        _panel.Children.Add(SliderRow("额外内边距 (px)", 0, 60, 1, _s.ComboExtraPadding, v => _s.ComboExtraPadding = v));
        _panel.Children.Add(SliderRow("最小宽度 (px)", 40, 300, 2, _s.ComboMinWidth, v => _s.ComboMinWidth = v));
        _panel.Children.Add(SliderRow("最大宽度 (px，0=不限)", 0, 600, 5, _s.ComboMaxWidth, v => _s.ComboMaxWidth = v));
        _panel.Children.Add(SliderRow("固定宽度 (px，固定模式用)", 60, 600, 5, _s.ComboFixedWidth, v => _s.ComboFixedWidth = v));
        _panel.Children.Add(Choice("文字对齐",
            new[] { "居中", "左对齐", "右对齐" },
            new[] { "Center", "Left", "Right" },
            _s.ComboTextAlign, v => _s.ComboTextAlign = v));
        _panel.Children.Add(SliderRow("字号 (px)", 10, 20, 0.5, _s.ComboFontSize, v => _s.ComboFontSize = v));
        _panel.Children.Add(SliderRow("控件高度 (px)", 24, 48, 1, _s.ComboHeight, v => _s.ComboHeight = v));

        _panel.Children.Add(Section("输入框（TextBox / 数字框）"));
        _panel.Children.Add(Choice("文字对齐",
            new[] { "居中", "左对齐", "右对齐" },
            new[] { "Center", "Left", "Right" },
            _s.InputTextAlign, v => _s.InputTextAlign = v));
        _panel.Children.Add(SliderRow("字号 (px)", 10, 20, 0.5, _s.InputFontSize, v => _s.InputFontSize = v));

        _panel.Children.Add(new TextBlock
        {
            Text = "提示：宽度模式选“按最长选项”时，可通过“额外内边距/最小/最大”收紧或放宽；若仍嫌宽，切“固定统一宽度”并设固定值。改完点“关闭”自动保存。",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x6B, 0x84)),
            Margin = new Thickness(0, 12, 0, 0)
        });
    }

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 13.5,
        Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
        Margin = new Thickness(0, 14, 0, 6)
    };

    private static TextBlock Lbl(string t) => new()
    {
        Text = t,
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69)),
        FontSize = 12.5
    };

    private Grid SliderRow(string label, double min, double max, double step, double value, Action<double> setField)
    {
        var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(60) });

        var lb = Lbl(label);
        Grid.SetColumn(lb, 0);
        row.Children.Add(lb);

        var sl = new Slider
        {
            Minimum = min, Maximum = max, Value = value, TickFrequency = step,
            IsSnapToTickEnabled = step > 0, VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(sl, 1);
        row.Children.Add(sl);

        var val = new TextBlock
        {
            Text = Math.Round(value, 2).ToString("G"),
            VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right,
            FontSize = 12.5
        };
        Grid.SetColumn(val, 2);
        row.Children.Add(val);

        sl.ValueChanged += (_, _) =>
        {
            double v = Math.Round(sl.Value, 2);
            setField(v);
            val.Text = v.ToString("G");
            _onChanged(_s.Clone());
        };
        return row;
    }

    private Grid Choice(string label, string[] displays, string[] values, string current, Action<string> setField)
    {
        var row = new Grid { Margin = new Thickness(0, 6, 0, 6) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(210) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var lb = Lbl(label);
        Grid.SetColumn(lb, 0);
        row.Children.Add(lb);

        var cb = new ComboBox { Height = 32, HorizontalAlignment = HorizontalAlignment.Left, MinWidth = 160 };
        foreach (var d in displays) cb.Items.Add(new ComboBoxItem { Content = d });
        int idx = Array.IndexOf(values, current);
        cb.SelectedIndex = idx >= 0 ? idx : 0;
        Grid.SetColumn(cb, 1);
        row.Children.Add(cb);

        cb.SelectionChanged += (_, _) =>
        {
            if (cb.SelectedIndex < 0) return;
            setField(values[cb.SelectedIndex]);
            _onChanged(_s.Clone());
        };
        return row;
    }
}