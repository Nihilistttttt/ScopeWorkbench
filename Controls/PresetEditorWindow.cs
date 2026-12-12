using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 方案组编辑窗（纯代码构建，避免额外 XAML）。
/// 可编辑：名称、信号发生器、时基/触发、四通道；测量项支持逐行增删（≤10）。
/// </summary>
public sealed class PresetEditorWindow : Window
{
    private static readonly string[] SrcOptions = { "CH1", "CH2", "CH3", "CH4", "MATH1" };
    private static readonly string[] BwOptions = { "OFF", "20M", "100M", "200M" };

    private readonly PresetProfile _p;
    private readonly TextBox _name = new();
    private readonly CheckBox _hasDg = new()
    {
        Content = "应用信号发生器参数（仅设波形，不改输出开关）",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 6)
    };
    private readonly TextBox _dgFreq = new(), _dgPhase = new(), _dgVpp = new(), _dgOffset = new();
    private readonly TextBox _timebase = new();
    private readonly ComboBox _trigSrc = new(), _trigEdge = new();
    private readonly TextBox _trigLevel = new();
    private readonly CheckBox[] _chEn = new CheckBox[4];
    private readonly ComboBox[] _chBw = new ComboBox[4];
    private readonly TextBox[] _chScale = new TextBox[4];
    private readonly TextBox[] _chOffset = new TextBox[4];
    private readonly StackPanel _measurePanel = new();
    private readonly TextBlock _countText = new()
    {
        Margin = new Thickness(12, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
    };
    private readonly List<MeasureRow> _rows = new();

    public PresetProfile? Result { get; private set; }

    private sealed class MeasureRow
    {
        public Grid Root = null!;
        public ComboBox Item = null!;
        public ComboBox SrcA = null!;
        public ComboBox SrcB = null!;
    }

    public PresetEditorWindow(PresetProfile profile)
    {
        _p = profile.Clone();
        Title = "编辑方案组";
        Width = 780;
        Height = 820;
        MinWidth = 660;
        MinHeight = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF6, 0xF8, 0xFB));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        // B0（样式上移）守卫：本窗是纯代码构建。历史上它只吃到 App 级那个"无箭头 ComboBox"，
        // 其余控件（TextBox/Button/CheckBox/TextBlock/ComboBoxItem）都是 WPF 默认外观。
        // 这些样式上移到 App 级后会"顺带改版"本窗，故在构建 UI 之前先恢复旧口径。
        WindowStyleScope.PreserveLegacyLook(this);
        BuildUi();
        Populate();
        Loaded += (_, _) => UiHelpers.ApplyTo(this, UiSettings.Load());
    }

    private void BuildUi()
    {
        var root = new Grid { Margin = new Thickness(16) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(Lbl("方案名称", 0, 10));
        // 长文本（自由输入的名称）：不参与「按 5 字定量」，只给布局下限。
        _name.MinWidth = UiTokens.D("W_CommandInput", 240);
        UiHelpers.SetAutoWidth(_name, UiHelpers.AutoWidthMode.Off);
        _name.Height = 30;
        _name.VerticalContentAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(_name);
        Grid.SetRow(nameRow, 0);
        root.Children.Add(nameRow);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 8, 0, 0) };
        var sp = new StackPanel();

        // 信号发生器
        sp.Children.Add(Section("信号发生器"));
        sp.Children.Add(_hasDg);
        var dg1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        dg1.Children.Add(Lbl("频率 (Hz)", 0, 4)); dg1.Children.Add(Bx(_dgFreq));
        dg1.Children.Add(Lbl("相位 (°)", 14, 4)); dg1.Children.Add(Bx(_dgPhase));
        sp.Children.Add(dg1);
        var dg2 = new StackPanel { Orientation = Orientation.Horizontal };
        dg2.Children.Add(Lbl("Vpp (V)", 0, 4)); dg2.Children.Add(Bx(_dgVpp));
        dg2.Children.Add(Lbl("偏置 (V)", 14, 4)); dg2.Children.Add(Bx(_dgOffset));
        sp.Children.Add(dg2);

        // 时基与触发
        sp.Children.Add(Section("时基与触发"));
        var tb1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        tb1.Children.Add(Lbl("时基 (s/div)", 0, 4)); tb1.Children.Add(Bx(_timebase));
        sp.Children.Add(tb1);
        _trigSrc.ItemsSource = new List<string> { "CH1", "CH2", "CH3", "CH4" };
        _trigSrc.Height = 30;
        _trigEdge.ItemsSource = new List<string> { "POS", "NEG" };
        _trigEdge.Height = 30;
        var tr = new StackPanel { Orientation = Orientation.Horizontal };
        tr.Children.Add(Lbl("触发源", 0, 4)); tr.Children.Add(_trigSrc);
        tr.Children.Add(Lbl("边沿", 14, 4)); tr.Children.Add(_trigEdge);
        tr.Children.Add(Lbl("电平 (V)", 14, 4)); tr.Children.Add(Bx(_trigLevel));
        sp.Children.Add(tr);

        // 四通道
        sp.Children.Add(Section("四通道"));
        for (int ch = 0; ch < 4; ch++)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(new TextBlock { Text = "CH" + (ch + 1), Width = 42, VerticalAlignment = VerticalAlignment.Center, FontWeight = FontWeights.SemiBold });
            _chEn[ch] = new CheckBox { Content = "显示", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0) };
            row.Children.Add(_chEn[ch]);
            _chBw[ch] = new ComboBox { Height = 30, ItemsSource = new List<string>(BwOptions) };
            row.Children.Add(_chBw[ch]);
            row.Children.Add(Lbl("V/div", 14, 4)); _chScale[ch] = Bx(new TextBox()); row.Children.Add(_chScale[ch]);
            row.Children.Add(Lbl("偏移 (V)", 14, 4)); _chOffset[ch] = Bx(new TextBox()); row.Children.Add(_chOffset[ch]);
            sp.Children.Add(row);
        }

        // 测量项
        sp.Children.Add(Section("测量项（最多 10 项，一次全部打开到示波器）"));
        sp.Children.Add(_measurePanel);
        var addRow = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 8, 0, 0) };
        var addBtn = new Button { Content = "+ 添加测量项", Padding = new Thickness(10, 4, 10, 4) };
        addBtn.Click += (_, _) =>
        {
            if (_rows.Count >= 10)
            {
                MessageBox.Show(this, "最多 10 个测量项（示波器 ITEM1–ITEM10 上限，见手册 2-106）");
                return;
            }
            AddMeasureRow(null);
        };
        addRow.Children.Add(addBtn);
        addRow.Children.Add(_countText);
        sp.Children.Add(addRow);
        sp.Children.Add(new TextBlock
        {
            Text = "提示：延迟/相位类（RRDelay…FFPHase）为双信源，需分别选源A/源B；其余为单信源，只看源A。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x6B, 0x84)),
            Margin = new Thickness(0, 8, 0, 0),
            FontSize = 12
        });

        scroll.Content = sp;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var ok = new Button { Content = "确定", Width = 88, Height = 32, IsDefault = true };
        ok.Click += Ok_Click;
        var cancel = new Button { Content = "取消", Width = 88, Height = 32, Margin = new Thickness(10, 0, 0, 0), IsCancel = true };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        Grid.SetRow(btns, 2);
        root.Children.Add(btns);

        Content = root;
    }

    private void Populate()
    {
        _name.Text = _p.Name;
        _hasDg.IsChecked = _p.HasDg;
        _dgFreq.Text = Num(_p.DgFreq);
        _dgPhase.Text = Num(_p.DgPhase);
        _dgVpp.Text = Num(_p.DgVpp);
        _dgOffset.Text = Num(_p.DgOffset);
        _timebase.Text = Num(_p.Timebase);
        _trigLevel.Text = Num(_p.TrigLevel);
        SelectCombo(_trigSrc, _p.TrigSource);
        SelectCombo(_trigEdge, _p.TrigEdge);

        var chans = _p.NormalizedChannels();
        for (int ch = 0; ch < 4; ch++)
        {
            _chEn[ch].IsChecked = chans[ch].Enabled;
            SelectCombo(_chBw[ch], chans[ch].Bandwidth);
            _chScale[ch].Text = Num(chans[ch].Scale);
            _chOffset[ch].Text = Num(chans[ch].Offset);
        }

        foreach (var m in _p.Measures) AddMeasureRow(m);
        UpdateCount();
    }

    private void AddMeasureRow(MeasurePreset? m)
    {
        var labels = new List<string>();
        foreach (var e in MeasureCatalog.All) labels.Add(e.Label);

        var item = new ComboBox { Height = 30, ItemsSource = labels };
        int idx = 0;
        if (m != null)
        {
            for (int i = 0; i < MeasureCatalog.All.Count; i++)
            {
                if (string.Equals(MeasureCatalog.All[i].Token, m.Item, StringComparison.OrdinalIgnoreCase)) { idx = i; break; }
            }
        }
        item.SelectedIndex = idx;

        var srcA = new ComboBox { Height = 30, ItemsSource = new List<string>(SrcOptions) };
        var srcB = new ComboBox { Height = 30, ItemsSource = new List<string>(SrcOptions) };
        SelectCombo(srcA, DisplayOf(m?.Source, "CH1"));
        SelectCombo(srcB, DisplayOf(m?.SourceB, "CH2"));

        var row = new MeasureRow { Item = item, SrcA = srcA, SrcB = srcB, Root = new Grid { Margin = new Thickness(0, 0, 0, 6) } };
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(item);
        sp.Children.Add(Lbl("源A", 10, 4)); sp.Children.Add(srcA);
        sp.Children.Add(Lbl("源B", 10, 4)); sp.Children.Add(srcB);
        var del = new Button { Content = "删除", Padding = new Thickness(8, 2, 8, 2), Margin = new Thickness(10, 0, 0, 0) };
        del.Click += (_, _) => { _rows.Remove(row); _measurePanel.Children.Remove(row.Root); UpdateCount(); };
        sp.Children.Add(del);
        row.Root.Children.Add(sp);
        _measurePanel.Children.Add(row.Root);
        _rows.Add(row);
        UpdateCount();
    }

    private void UpdateCount() => _countText.Text = $"{_rows.Count} / 10 项";

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        var name = _name.Text.Trim();
        if (name.Length == 0)
        {
            MessageBox.Show(this, "请填写方案名称");
            return;
        }
        if (_rows.Count > 10)
        {
            MessageBox.Show(this, "测量项最多 10 个");
            return;
        }

        var p = new PresetProfile
        {
            Name = name,
            Timebase = D(_timebase, _p.Timebase),
            AcqMode = _p.AcqMode,
            MemoryDepth = _p.MemoryDepth,
            TrigSource = ComboStr(_trigSrc, _p.TrigSource),
            TrigEdge = ComboStr(_trigEdge, _p.TrigEdge),
            TrigLevel = D(_trigLevel, _p.TrigLevel),
            HasDg = _hasDg.IsChecked == true,
            DgFreq = D(_dgFreq, _p.DgFreq),
            DgPhase = D(_dgPhase, _p.DgPhase),
            DgVpp = D(_dgVpp, _p.DgVpp),
            DgOffset = D(_dgOffset, _p.DgOffset),
            // 编辑窗暂不提供数学通道编辑，但必须原样带回去，否则「新建/编辑」会把 MATH 行抹掉。
            MathRows = _p.MathRows ?? new List<MathPreset>()
        };

        var baseChans = _p.NormalizedChannels();
        for (int ch = 0; ch < 4; ch++)
        {
            p.Channels.Add(new ChannelPreset
            {
                Enabled = _chEn[ch].IsChecked == true,
                Bandwidth = ComboStr(_chBw[ch], "100M"),
                Scale = D(_chScale[ch], 0.2),
                Offset = D(_chOffset[ch], 0),
                // 编辑窗不改耦合/探头/反相，沿用原方案值。
                Coupling = baseChans[ch].Coupling,
                Probe = baseChans[ch].Probe,
                Invert = baseChans[ch].Invert
            });
        }

        foreach (var r in _rows)
        {
            var token = MeasureCatalog.All[r.Item.SelectedIndex].Token;
            p.Measures.Add(new MeasurePreset
            {
                Item = token,
                Source = TokenOf(Str(r.SrcA)),
                SourceB = MeasureCatalog.IsDual(token) ? TokenOf(Str(r.SrcB)) : ""
            });
        }

        Result = p;
        DialogResult = true;
    }

    // ---------- helpers ----------
    private static TextBlock Lbl(string text, double left, double right) => new()
    {
        Text = text,
        Margin = new Thickness(left, 0, right, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Color.FromRgb(0x47, 0x55, 0x69))
    };

    private static TextBlock Section(string text) => new()
    {
        Text = text,
        FontWeight = FontWeights.SemiBold,
        FontSize = 14,
        Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
        Margin = new Thickness(0, 14, 0, 6)
    };

    /// <summary>输入框统一高度 30、文字垂直居中；宽度由 UiHelpers 按文字实测（B1：不再传硬编码宽度）。</summary>
    private static TextBox Bx(TextBox tb)
    {
        tb.Height = 30;
        tb.VerticalContentAlignment = VerticalAlignment.Center;
        return tb;
    }

    private static string Num(double v) => v.ToString("G", CultureInfo.InvariantCulture);

    private static double D(TextBox box, double fallback) =>
        double.TryParse(box.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static string Str(ComboBox c) => c.SelectedItem?.ToString() ?? "";

    private static string ComboStr(ComboBox c, string fallback)
    {
        var s = Str(c);
        return s.Length == 0 ? fallback : s;
    }

    private static void SelectCombo(ComboBox c, string value)
    {
        foreach (var it in c.Items)
        {
            var s = it?.ToString();
            if (string.Equals(s, value, StringComparison.OrdinalIgnoreCase)) { c.SelectedItem = it; return; }
        }
        if (c.SelectedIndex < 0 && c.Items.Count > 0) c.SelectedIndex = 0;
    }

    private static string DisplayOf(string? src, string fallback)
    {
        var s = (src ?? "").Trim();
        if (s.Length == 0) return fallback;
        if (s.StartsWith("MATH", StringComparison.OrdinalIgnoreCase)) return "MATH1";
        foreach (var c in s) if (c >= '1' && c <= '4') return "CH" + c;
        return fallback;
    }

    private static string TokenOf(string disp)
    {
        var s = (disp ?? "").Trim();
        if (s.StartsWith("MATH", StringComparison.OrdinalIgnoreCase)) return "MATH1";
        foreach (var c in s) if (c >= '1' && c <= '4') return "CHAN" + c;
        return "CHAN1";
    }
}