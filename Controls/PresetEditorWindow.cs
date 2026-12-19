using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 方案组编辑窗（纯代码构建，避免额外 XAML）。
/// 可编辑：名称、信号发生器、电源、时基/触发、四通道；测量项支持逐行增删（≤10）；
/// 可勾选「设为默认」——开软件后自动应用这套方案（2026-12-14 用户要求）。
///
/// 2026-12-14 美化改版：分区改为「白底圆角卡片 + 左侧色条」（信号发生器绿 / 时基触发蓝 /
/// 通道紫 / 电源橙 / 测量青），标题行加主副标题，确定键改主按钮蓝底白字。
/// 仍然遵守 B0 守卫（PreserveLegacyLook），只在窗内自绘，不碰 App 级样式。
/// </summary>
public sealed class PresetEditorWindow : Window
{
    private static readonly string[] SrcOptions = { "CH1", "CH2", "CH3", "CH4", "MATH1" };
    private static readonly string[] BwOptions = { "OFF", "20M", "100M", "200M" };
    private static readonly string[] TrackOptions = { "分开", "串联", "并联" };

    private readonly PresetProfile _p;
    private readonly bool _wasDefault;
    private readonly TextBox _name = new();
    private readonly CheckBox _isDefault = new()
    {
        Content = "★ 设为默认（开软件后自动应用）",
        VerticalAlignment = VerticalAlignment.Center,
        Foreground = new SolidColorBrush(Color.FromRgb(0xD9, 0x77, 0x06)),
        FontWeight = FontWeights.SemiBold,
        Margin = new Thickness(16, 0, 0, 0)
    };
    private readonly CheckBox _hasDg = new()
    {
        Content = "应用信号发生器参数（仅设波形，不改输出开关）",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 6)
    };
    private readonly TextBox _dgFreq = new(), _dgPhase = new(), _dgVpp = new(), _dgOffset = new();
    private readonly CheckBox _hasPower = new()
    {
        Content = "应用电源参数（仅设模式与电压/电流，不改输出开关）",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(0, 0, 0, 6)
    };
    private readonly ComboBox _powerTrack = new() { Height = 30 };
    private readonly TextBox _pv1 = new(), _pi1 = new(), _pv2 = new(), _pi2 = new();
    private readonly TextBox _timebase = new();
    private readonly CheckBox _tbFollow = new()
    {
        Content = "时基跟随源（时基 = 周期数 / 频率）",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(14, 0, 0, 0)
    };
    private readonly ComboBox _trigSrc = new(), _trigEdge = new();
    private readonly TextBox _trigLevel = new();
    // [12-19 M4] 单次触发源行（SINGLE / 自动捕获复位专用）——方案组「两种触发源」的编辑入口。
    private readonly ComboBox _singleSrc = new(), _singleEdge = new();
    private readonly TextBox _singleLevel = new();
    private readonly CheckBox _singleFollow = new()
    {
        Content = "跟随源（电平 = 信号源 Vpp / 4）",
        VerticalAlignment = VerticalAlignment.Center,
        Margin = new Thickness(14, 0, 0, 0)
    };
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

    /// <summary>用户是否把这套方案勾选为「默认方案」（确定时 MainWindow 写入 AppSettings）。</summary>
    public bool IsDefaultSelected => _isDefault.IsChecked == true;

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
        _wasDefault = string.Equals(
            AppSettings.Load().DefaultPreset, _p.Name, StringComparison.Ordinal);
        Title = "编辑方案组";
        Width = 840;
        Height = 980;
        MinWidth = 700;
        MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Background = new SolidColorBrush(Color.FromRgb(0xF1, 0xF5, 0xF9));
        FontFamily = new FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        // B0（样式上移）守卫：本窗是纯代码构建。历史上它只吃到 App 级那个"无箭头 ComboBox"，
        // 其余控件（TextBox/Button/CheckBox/TextBlock/ComboBoxItem）都是 WPF 默认外观。
        // 这些样式上移到 App 级后会"顺带改版"本窗，故在构建 UI 之前先恢复旧口径。
        // 【2026-12-14 渲染排查结论】编辑窗/界面参数微调窗白屏的真凶是**系统级 WPF 硬件加速
        // 渲染路径损坏**（最小 WPF 模板窗同样白屏；加 HKCU Avalon.Graphics DisableHWAcceleration=1
        // 走软件渲染后立即恢复）。PreserveLegacyLook 与本窗代码均无责任，调用保持原样。
        WindowStyleScope.PreserveLegacyLook(this);
        WindowStyleScope.ApplyAppIcon(this);
        BuildUi();
        Populate();
        Loaded += (_, _) => UiHelpers.ApplyTo(this, UiSettings.Load());
    }

    // ---------- 色板（各分区卡片的主题色） ----------
    private static Color Green => Color.FromRgb(0x10, 0xB9, 0x81);
    private static Color Blue => Color.FromRgb(0x3B, 0x82, 0xF6);
    private static Color Purple => Color.FromRgb(0x8B, 0x5C, 0xF6);
    private static Color Amber => Color.FromRgb(0xF5, 0x9E, 0x0B);
    private static Color Cyan => Color.FromRgb(0x06, 0xB6, 0xD4);

    private void BuildUi()
    {
        var root = new Grid { Margin = new Thickness(18) };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        // ---- 头部：主标题 + 副标题 + 名称 + 默认勾选 ----
        var header = new StackPanel();
        header.Children.Add(new TextBlock
        {
            Text = "方案组编辑",
            FontSize = 20,
            FontWeight = FontWeights.Bold,
            Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A))
        });
        header.Children.Add(new TextBlock
        {
            Text = "通道 / 数学通道 / 时基触发 / 信号发生器 / 电源 / 测量项，一次保存一键恢复",
            FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromRgb(0x64, 0x74, 0x8B)),
            Margin = new Thickness(0, 2, 0, 10)
        });
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        nameRow.Children.Add(Lbl("方案名称", 0, 10));
        // 长文本（自由输入的名称）：不参与「按 5 字定量」，只给布局下限。
        _name.MinWidth = UiTokens.D("W_CommandInput", 240);
        UiHelpers.SetAutoWidth(_name, UiHelpers.AutoWidthMode.Off);
        _name.Height = 30;
        _name.VerticalContentAlignment = VerticalAlignment.Center;
        nameRow.Children.Add(_name);
        nameRow.Children.Add(_isDefault);
        header.Children.Add(nameRow);
        Grid.SetRow(header, 0);
        root.Children.Add(header);

        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 10, 0, 0) };
        var sp = new StackPanel();

        // ---- 信号发生器（绿） ----
        var dgCard = SectionCard.Create("信号发生器", Green);
        dgCard.Body.Children.Add(_hasDg);
        var dg1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        dg1.Children.Add(Lbl("频率 (Hz)", 0, 4)); dg1.Children.Add(Bx(_dgFreq));
        dg1.Children.Add(Lbl("相位 (°)", 14, 4)); dg1.Children.Add(Bx(_dgPhase));
        dgCard.Body.Children.Add(dg1);
        var dg2 = new StackPanel { Orientation = Orientation.Horizontal };
        dg2.Children.Add(Lbl("Vpp (V)", 0, 4)); dg2.Children.Add(Bx(_dgVpp));
        dg2.Children.Add(Lbl("偏置 (V)", 14, 4)); dg2.Children.Add(Bx(_dgOffset));
        dgCard.Body.Children.Add(dg2);
        sp.Children.Add(dgCard.Root);

        // ---- 电源（橙；2026-12-14 用户要求纳入方案组） ----
        var pwCard = SectionCard.Create("电源（SPD3303X-E）", Amber);
        pwCard.Body.Children.Add(_hasPower);
        var pw1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        pw1.Children.Add(Lbl("模式", 0, 4)); _powerTrack.ItemsSource = new List<string>(TrackOptions); pw1.Children.Add(_powerTrack);
        pw1.Children.Add(Lbl("CH1 电压 (V)", 14, 4)); pw1.Children.Add(Bx(_pv1));
        pw1.Children.Add(Lbl("电流 (A)", 8, 4)); pw1.Children.Add(Bx(_pi1));
        pwCard.Body.Children.Add(pw1);
        var pw2 = new StackPanel { Orientation = Orientation.Horizontal };
        pw2.Children.Add(Lbl("CH2 电压 (V)", 0, 4)); pw2.Children.Add(Bx(_pv2));
        pw2.Children.Add(Lbl("电流 (A)", 8, 4)); pw2.Children.Add(Bx(_pi2));
        pw2.Children.Add(Lbl("（串联/并联下两路联动，仅 CH1 生效）", 14, 0));
        pwCard.Body.Children.Add(pw2);
        sp.Children.Add(pwCard.Root);

        // ---- 时基与触发（蓝） ----
        var tbCard = SectionCard.Create("时基与触发", Blue);
        var tb1 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 6) };
        tb1.Children.Add(Lbl("时基 (s/div)", 0, 4)); tb1.Children.Add(Bx(_timebase));
        tb1.Children.Add(_tbFollow);
        tbCard.Body.Children.Add(tb1);
        _trigSrc.ItemsSource = new List<string> { "CH1", "CH2", "CH3", "CH4" };
        _trigSrc.Height = 30;
        _trigEdge.ItemsSource = new List<string> { "POS", "NEG" };
        _trigEdge.Height = 30;
        var tr = new StackPanel { Orientation = Orientation.Horizontal };
        tr.Children.Add(Lbl("触发源", 0, 4)); tr.Children.Add(_trigSrc);
        tr.Children.Add(Lbl("边沿", 14, 4)); tr.Children.Add(_trigEdge);
        tr.Children.Add(Lbl("电平 (V)", 14, 4)); tr.Children.Add(Bx(_trigLevel));
        tbCard.Body.Children.Add(tr);
        // [12-19 M4] 单次触发源（第二种触发源）：与常规触发源并列保存/应用，自动捕获复位用它布防。
        _singleSrc.ItemsSource = new List<string> { "CH1", "CH2", "CH3", "CH4" };
        _singleSrc.Height = 30;
        _singleEdge.ItemsSource = new List<string> { "POS", "NEG" };
        _singleEdge.Height = 30;
        var tr2 = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 6, 0, 0) };
        tr2.Children.Add(Lbl("单次源", 0, 4)); tr2.Children.Add(_singleSrc);
        tr2.Children.Add(Lbl("边沿", 14, 4)); tr2.Children.Add(_singleEdge);
        tr2.Children.Add(Lbl("电平 (V)", 14, 4)); tr2.Children.Add(Bx(_singleLevel));
        tr2.Children.Add(_singleFollow);
        tbCard.Body.Children.Add(tr2);
        tbCard.Body.Children.Add(new TextBlock
        {
            Text = "单次源用于 SINGLE / 自动捕获复位：电平应位于保持线（≈Vpp/4）上，NEG 捕获复位下降沿；勾选跟随源后电平自动 = Vpp/4。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x6B, 0x84)),
            Margin = new Thickness(0, 6, 0, 0),
            FontSize = 12
        });
        sp.Children.Add(tbCard.Root);

        // ---- 四通道（紫） ----
        var chCard = SectionCard.Create("四通道", Purple);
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
            chCard.Body.Children.Add(row);
        }
        sp.Children.Add(chCard.Root);

        // ---- 测量项（青） ----
        var msCard = SectionCard.Create("测量项（最多 10 项，一次全部打开到示波器）", Cyan);
        msCard.Body.Children.Add(_measurePanel);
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
        msCard.Body.Children.Add(addRow);
        msCard.Body.Children.Add(new TextBlock
        {
            Text = "提示：延迟/相位类（RRDelay…FFPHase）为双信源，需分别选源A/源B；其余为单信源，只看源A。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = new SolidColorBrush(Color.FromRgb(0x5A, 0x6B, 0x84)),
            Margin = new Thickness(0, 8, 0, 0),
            FontSize = 12
        });
        sp.Children.Add(msCard.Root);

        scroll.Content = sp;
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);

        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var ok = new Button
        {
            Content = "确定",
            Width = 96,
            Height = 34,
            IsDefault = true,
            Background = new SolidColorBrush(Color.FromRgb(0x25, 0x63, 0xEB)),
            Foreground = new SolidColorBrush(Colors.White),
            FontWeight = FontWeights.SemiBold,
            BorderThickness = new Thickness(0)
        };
        ok.Click += Ok_Click;
        var cancel = new Button { Content = "取消", Width = 88, Height = 34, Margin = new Thickness(10, 0, 0, 0), IsCancel = true };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);
        Grid.SetRow(btns, 2);
        root.Children.Add(btns);

        Content = root;
    }

    /// <summary>
    /// 分区卡片：白底圆角 Border + 左侧主题色条 + 标题。内容纵向堆叠进 <see cref="Body"/>。
    /// </summary>
    private sealed class SectionCard
    {
        public Border Root = null!;
        public StackPanel Body = null!;

        public static SectionCard Create(string title, Color accent)
        {
            var body = new StackPanel();
            var titleBar = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 8) };
            titleBar.Children.Add(new Border
            {
                Background = new SolidColorBrush(accent),
                CornerRadius = new CornerRadius(2),
                Width = 4,
                Height = 16,
                Margin = new Thickness(0, 0, 8, 0),
                VerticalAlignment = VerticalAlignment.Center
            });
            titleBar.Children.Add(new TextBlock
            {
                Text = title,
                FontWeight = FontWeights.SemiBold,
                FontSize = 14,
                Foreground = new SolidColorBrush(Color.FromRgb(0x0F, 0x17, 0x2A)),
                VerticalAlignment = VerticalAlignment.Center
            });
            body.Children.Add(titleBar);
            var inner = new StackPanel();   // 实际内容区（标题之后）
            body.Children.Add(inner);

            var card = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0xE2, 0xE8, 0xF0)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 12),
                Child = body
            };
            return new SectionCard { Root = card, Body = inner };
        }
    }

    private void Populate()
    {
        _name.Text = _p.Name;
        _isDefault.IsChecked = _wasDefault;
        _hasDg.IsChecked = _p.HasDg;
        _dgFreq.Text = Num(_p.DgFreq);
        _dgPhase.Text = Num(_p.DgPhase);
        _dgVpp.Text = Num(_p.DgVpp);
        _dgOffset.Text = Num(_p.DgOffset);

        _hasPower.IsChecked = _p.HasPower;
        SelectCombo(_powerTrack, TrackOptions[Math.Clamp(_p.PowerTrack, 0, 2)]);
        _pv1.Text = Num(_p.PowerV1);
        _pi1.Text = Num(_p.PowerI1);
        _pv2.Text = Num(_p.PowerV2);
        _pi2.Text = Num(_p.PowerI2);

        _timebase.Text = Num(_p.Timebase);
        _tbFollow.IsChecked = _p.TimebaseFollow;
        _trigLevel.Text = Num(_p.TrigLevel);
        SelectCombo(_trigSrc, _p.TrigSource);
        SelectCombo(_trigEdge, _p.TrigEdge);
        // [12-19 M4] 单次触发源回填（旧 presets.json 无这些字段时用默认值 CH4/NEG/0.25/不跟随）。
        _singleLevel.Text = Num(_p.TrigSingleLevel);
        SelectCombo(_singleSrc, _p.TrigSingleSource);
        SelectCombo(_singleEdge, _p.TrigSingleEdge);
        _singleFollow.IsChecked = _p.TrigSingleFollow;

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
            TimebaseFollow = _tbFollow.IsChecked == true,
            TrigSource = ComboStr(_trigSrc, _p.TrigSource),
            TrigEdge = ComboStr(_trigEdge, _p.TrigEdge),
            TrigLevel = D(_trigLevel, _p.TrigLevel),
            // [12-19 M4] 两种触发源一起带回（单次源空值回退到原方案值）。
            TrigSingleSource = ComboStr(_singleSrc, _p.TrigSingleSource),
            TrigSingleEdge = ComboStr(_singleEdge, _p.TrigSingleEdge),
            TrigSingleLevel = D(_singleLevel, _p.TrigSingleLevel),
            TrigSingleFollow = _singleFollow.IsChecked == true,
            HasDg = _hasDg.IsChecked == true,
            DgFreq = D(_dgFreq, _p.DgFreq),
            DgPhase = D(_dgPhase, _p.DgPhase),
            DgVpp = D(_dgVpp, _p.DgVpp),
            DgOffset = D(_dgOffset, _p.DgOffset),
            HasPower = _hasPower.IsChecked == true,
            PowerTrack = Math.Clamp(Array.FindIndex(TrackOptions, s => string.Equals(s, Str(_powerTrack), StringComparison.Ordinal)), 0, 2),
            PowerV1 = D(_pv1, _p.PowerV1),
            PowerI1 = D(_pi1, _p.PowerI1),
            PowerV2 = D(_pv2, _p.PowerV2),
            PowerI2 = D(_pi2, _p.PowerI2),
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
