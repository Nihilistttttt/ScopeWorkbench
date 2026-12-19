using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using ScopeWorkbench.Services;

namespace ScopeWorkbench.Controls;

/// <summary>
/// 信号发生器完整功能页（对应 DG4000 编程手册的命令系统）。
/// 与主窗口共用同一个 DgController 连接，关闭窗口不 Dispose 连接。
/// </summary>
public partial class SignalGeneratorWindow : Window
{
    private readonly DgController _dg;
    private int _ch = 1;
    private bool _uiSyncing;

    public SignalGeneratorWindow(DgController dg)
    {
        InitializeComponent();
        WindowStyleScope.ApplyAppIcon(this);
        _dg = dg;

        // B2：与主窗口同一套钳位（这个窗口也是直连 DG 的入口，必须一起挡住）。
        //   Vpp   : [0.001, 4.0]  偏置 : ±(5 − Vpp/2)，随幅度动态收窄
        // 注意：幅度用了 V/mV 两档，切单位时 NumberUnitBox 自己会立刻重跑一次钳位。
        AmpBox.Minimum = 0.001;
        AmpBox.Maximum = DgController.MaxVpp;
        ApplyOffsetRange(D(AmpBox, 1));
        AmpBox.TextChanged += (_, _) => ApplyOffsetRange(D(AmpBox, 1));
        AmpBox.UnitChanged += (_, _) => ApplyOffsetRange(D(AmpBox, 1));

        UpdateTopStatus();
        // [12-19 复核] 耦合区：「启用通道耦合」总开关 = 三项全开/全关的快捷勾选；单项勾选联动总开关。
        CouplingCheck.Checked += (_, _) => SetCoupleItems(true);
        CouplingCheck.Unchecked += (_, _) => SetCoupleItems(false);
        CoupleFreqCheck.Checked += (_, _) => SyncCoupleMaster();
        CoupleFreqCheck.Unchecked += (_, _) => SyncCoupleMaster();
        CoupleAmpCheck.Checked += (_, _) => SyncCoupleMaster();
        CoupleAmpCheck.Unchecked += (_, _) => SyncCoupleMaster();
        CouplePhaseCheck.Checked += (_, _) => SyncCoupleMaster();
        CouplePhaseCheck.Unchecked += (_, _) => SyncCoupleMaster();
        Loaded += (_, _) =>
        {
            ApplyModLabels();
            // 打开即回读一次，避免界面默认值与仪器实际状态不一致。
            ReadBasic_Click(this, new RoutedEventArgs());
            ReadOutput_Click(this, new RoutedEventArgs());
            ReadCouplingIntoUi();
            UiHelpers.ApplyTo(this, UiSettings.Load());
        };
    }

    // ---------- 通道耦合（[12-19 复核] DG4102 真机逐条验证） ----------

    /// <summary>总开关联动三项单项勾选（_uiSyncing 防止互相触发递归）。</summary>
    private void SetCoupleItems(bool on)
    {
        if (_uiSyncing) return;
        _uiSyncing = true;
        try
        {
            CoupleFreqCheck.IsChecked = on;
            CoupleAmpCheck.IsChecked = on;
            CouplePhaseCheck.IsChecked = on;
        }
        finally { _uiSyncing = false; }
    }

    /// <summary>三项全勾时总开关也勾上，否则取消（三项全不勾时总开关也取消）。</summary>
    private void SyncCoupleMaster()
    {
        if (_uiSyncing) return;
        _uiSyncing = true;
        try
        {
            CouplingCheck.IsChecked = CoupleFreqCheck.IsChecked == true
                                      && CoupleAmpCheck.IsChecked == true
                                      && CouplePhaseCheck.IsChecked == true;
        }
        finally { _uiSyncing = false; }
    }

    /// <summary>把回读的耦合开关状态写进界面（总开关 = 三项全 ON）。</summary>
    private void ApplyCouplingUi(bool freqOn, bool amplOn, bool phasOn)
    {
        _uiSyncing = true;
        try
        {
            CoupleFreqCheck.IsChecked = freqOn;
            CoupleAmpCheck.IsChecked = amplOn;
            CouplePhaseCheck.IsChecked = phasOn;
            CouplingCheck.IsChecked = freqOn && amplOn && phasOn;
        }
        finally { _uiSyncing = false; }
    }

    /// <summary>从设备回读耦合开关（:COUP?）；失败只写提示，不弹框。</summary>
    private void ReadCouplingIntoUi()
    {
        try
        {
            string raw = Q(":COUP?").Trim();
            if (DgCommandBuilder.TryParseCouplingSummary(raw, out bool f, out bool p, out bool a))
            {
                ApplyCouplingUi(f, a, p);
                ChanMsg.Text = $"耦合已读回: {raw}";
            }
            else
            {
                ChanMsg.Text = "耦合状态回读无法解析: " + raw;
            }
        }
        catch (Exception ex)
        {
            ChanMsg.Text = "耦合读回失败: " + ex.Message;
        }
    }

    // ---------- 基础设施 ----------

    private string P => $":SOUR{_ch}";
    private string O => $":OUTP{_ch}";

    private readonly List<string> _sent = new();
    // P1-4：一次「应用/设置」的多条命令先入队，由 Safe 在操作结束时整组事务下发，
    // 避免逐条 Write 之间被主窗口读取/状态采样/远程命令插进来。
    private readonly List<string> _pending = new();

    private void W(string cmd)
    {
        _sent.Add(cmd);
        _pending.Add(cmd);
    }

    private void FlushPending()
    {
        if (_pending.Count == 0) return;
        var batch = _pending.ToArray();
        _pending.Clear();
        _dg.WriteSequence(batch);
    }

    private string Q(string cmd) => _dg.Query(cmd);

    private static string Inv(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);

    private static double D(TextBox tb, double fallback = 0) =>
        double.TryParse(tb.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static double D(NumberUnitBox box, double fallback = 0)
    {
        var v = box.BaseValue();
        return double.IsNaN(v) ? fallback : v;
    }

    /// <summary>
    /// B2：偏置允许范围 = ±(5 − Vpp/2)。幅度变大 → 上限自动收窄，越界值会被 NumberUnitBox 夹住并标红。
    /// </summary>
    /// <param name="vpp">当前幅度（基准单位 V）。</param>
    private void ApplyOffsetRange(double vpp)
    {
        double v = double.IsNaN(vpp) ? 1.0 : Math.Clamp(vpp, 0.001, DgController.MaxVpp);
        double limit = Math.Max(0.001, 5.0 - v / 2.0);
        OffsetBox.Minimum = -limit;
        OffsetBox.Maximum = limit;
    }

    private static string ComboText(ComboBox box) =>
        (box?.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? box?.Text ?? "";

    /// <summary>ComboBox 显示形如 "SINusoid  正弦"，取第一个词作为 SCPI 关键字。</summary>
    private static string Key(ComboBox box)
    {
        var t = ComboText(box).Trim();
        var i = t.IndexOfAny(new[] { ' ', '\t' });
        return (i > 0 ? t[..i] : t).Trim();
    }

    private void UpdateTopStatus()
    {
        // XAML 解析顺序决定：ChannelBox 的 SelectedIndex 会早于 TopStatus 创建而触发事件。
        if (TopStatus == null) return;
        var idn = _dg?.Idn ?? "";
        TopStatus.Text = string.IsNullOrWhiteSpace(idn)
            ? "信号发生器未连接"
            : $"{idn}   当前编辑 CH{_ch}";
    }

    /// <summary>下发后回读错误队列，并把实际发出的命令显示出来（排查取值问题用）。</summary>
    private bool CheckError(TextBlock msg, string what)
    {
        try
        {
            var trace = string.Join(" ; ", _sent);
            _sent.Clear();
            var err = Q(":SYST:ERR?").Trim();
            if (err.StartsWith("0") || err.StartsWith("+0"))
            {
                msg.Text = $"{what} 已下发";
                BottomMsg.Text = $"{what} → {trace}";
                return true;
            }
            msg.Text = "错误: " + err;
            BottomMsg.Text = $"SCPI 错误: {err}（命令: {trace}）";
            return false;
        }
        catch (Exception ex)
        {
            _sent.Clear();
            _pending.Clear();
            msg.Text = "失败: " + ex.Message;
            BottomMsg.Text = ex.Message;
            return false;
        }
    }

    private void Safe(TextBlock msg, string what, Action body)
    {
        try
        {
            body();
            FlushPending();
            CheckError(msg, what);
        }
        catch (Exception ex)
        {
            _pending.Clear();
            msg.Text = "失败: " + ex.Message;
            BottomMsg.Text = ex.Message;
        }
    }

    private void ChannelBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ChannelBox?.SelectedIndex >= 0) _ch = ChannelBox.SelectedIndex + 1;
        UpdateTopStatus();
    }

    /// <summary>一次性把各分页的主要参数从设备回读。</summary>
    private void ReadAll_Click(object sender, RoutedEventArgs e)
    {
        var ok = 0;
        var fail = new List<string>();
        foreach (var (name, act) in new (string, Action)[]
                 {
                     ("基本波形", () => ReadBasic_Click(this, new RoutedEventArgs())),
                     ("输出", () => ReadOutput_Click(this, new RoutedEventArgs())),
                     ("脉冲参数", () => ReadPulse_Click(this, new RoutedEventArgs())),
                     ("扫描", () => ReadSweep_Click(this, new RoutedEventArgs())),
                     ("脉冲串", () => ReadBurst_Click(this, new RoutedEventArgs())),
                     ("调制", () => ReadMod_Click(this, new RoutedEventArgs())),
                     ("谐波", () => ReadHarm_Click(this, new RoutedEventArgs())),
                 })
        {
            try { act(); ok++; }
            catch (Exception ex) { fail.Add($"{name}:{ex.Message}"); }
        }
        BottomMsg.Text = fail.Count == 0
            ? $"CH{_ch} 全部参数已读回（{ok} 组）"
            : $"已读回 {ok} 组，失败：{string.Join("；", fail)}";
        UpdateTopStatus();
    }

    // ---------- 基本波形 ----------

    private void ApplyBasic_Click(object sender, RoutedEventArgs e)
    {
        Safe(BasicMsg, "基本波形", () =>
        {
            var wave = Key(WaveBox);
            var freq = D(FreqBox, 1000);
            var amp = D(AmpBox, 5);
            var offs = D(OffsetBox, 0);
            var phase = D(PhaseTb, 0);
            var vUnit = Key(VoltUnitBox);

            W($"{P}:FUNC {wave}");
            W($"{P}:FREQ {Inv(freq)}");
            W($"{P}:VOLT:UNIT {vUnit}");
            W($"{P}:VOLT {Inv(amp)}");
            W($"{P}:VOLT:OFFS {Inv(offs)}");
            W($"{P}:PHAS {Inv(phase)}");

            if (wave.StartsWith("SQU", StringComparison.OrdinalIgnoreCase))
                W($"{P}:FUNC:SQU:DCYC {Inv(D(SquareDutyTb, 50))}");
            if (wave.StartsWith("RAMP", StringComparison.OrdinalIgnoreCase))
                W($"{P}:FUNC:RAMP:SYMM {Inv(D(RampSymTb, 50))}");
        });
    }

    private void ReadBasic_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var wave = Q($"{P}:FUNC?").Trim();
            var freq = ParseNum(Q($"{P}:FREQ?"));
            var amp = ParseNum(Q($"{P}:VOLT?"));
            var offs = ParseNum(Q($"{P}:VOLT:OFFS?"));
            var phase = ParseNum(Q($"{P}:PHAS?"));
            var vUnit = Q($"{P}:VOLT:UNIT?").Trim();

            SelectByKey(WaveBox, wave);
            FreqBox.SetBaseValue(freq, silent: true, preferredUnit: "Hz");
            AmpBox.SetBaseValue(amp, silent: true, preferredUnit: "V");
            OffsetBox.SetBaseValue(offs, silent: true, preferredUnit: "V");
            SelectByKey(VoltUnitBox, vUnit);
            PhaseTb.Text = phase.ToString("G6", CultureInfo.InvariantCulture);
            BasicMsg.Text = $"已读回：{wave} {freq:G6} Hz / {amp:G6} {vUnit} / 偏置 {offs:G6} V";
            BottomMsg.Text = BasicMsg.Text;
        }
        catch (Exception ex) { BasicMsg.Text = "读回失败: " + ex.Message; }
    }

    private void ApplyPulse_Click(object sender, RoutedEventArgs e)
    {
        Safe(PulseMsg, "脉冲参数", () =>
        {
            W($"{P}:FUNC PULSe");
            var hold = Key(PulseHoldBox);
            W($"{P}:PULS:HOLD {hold}");
            // 脉宽与占空比在仪器内部联动（后者覆盖前者），只下发用户当前锁定的那一个。
            if (hold.StartsWith("WIDT", StringComparison.OrdinalIgnoreCase))
                W($"{P}:PULS:WIDT {Inv(D(PulseWidthBox, 500e-6))}");
            else
                W($"{P}:PULS:DCYC {Inv(D(PulseDutyTb, 50))}");
            W($"{P}:PULS:TRAN:LEAD {Inv(D(PulseLeadTb, 1e-9))}");
            W($"{P}:PULS:TRAN:TRA {Inv(D(PulseTrailTb, 1e-9))}");
            W($"{P}:PULS:DEL {Inv(D(PulseDelayTb, 0))}");
        });
    }

    private void ReadPulse_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            PulseWidthBox.SetBaseValue(ParseNum(Q($"{P}:PULS:WIDT?")), silent: true, preferredUnit: "s");
            PulseDutyTb.Text = ParseNum(Q($"{P}:PULS:DCYC?")).ToString("G6", CultureInfo.InvariantCulture);
            PulseLeadTb.Text = ParseNum(Q($"{P}:PULS:TRAN:LEAD?")).ToString("G6", CultureInfo.InvariantCulture);
            PulseTrailTb.Text = ParseNum(Q($"{P}:PULS:TRAN:TRA?")).ToString("G6", CultureInfo.InvariantCulture);
            SelectByKey(PulseHoldBox, Q($"{P}:PULS:HOLD?").Trim());
            PulseMsg.Text = "脉冲参数已读回";
        }
        catch (Exception ex) { PulseMsg.Text = "读回失败: " + ex.Message; }
    }

    // ---------- 输出 ----------

    private void OutputToggle_Toggled(object sender, RoutedEventArgs e)
    {
        if (_uiSyncing) return;
        var on = OutputToggle.IsChecked == true;
        try
        {
            W($"{O}:STAT " + (on ? "ON" : "OFF"));
            UpdateOutputUi(on);
            var err = Q(":SYST:ERR?").Trim();
            OutputMsg.Text = err.StartsWith("0") ? $"输出已{(on ? "开启" : "关闭")}" : "错误: " + err;
        }
        catch (Exception ex)
        {
            _uiSyncing = true;
            try { OutputToggle.IsChecked = !on; } finally { _uiSyncing = false; }
            OutputMsg.Text = "切换失败: " + ex.Message;
        }
    }

    private void UpdateOutputUi(bool on)
    {
        _uiSyncing = true;
        try { OutputToggle.IsChecked = on; } finally { _uiSyncing = false; }
        OutputToggle.Content = on ? "输出 ON" : "输出 OFF";
        OutputStateText.Text = on ? $"{O} = ON" : $"{O} = OFF";
    }

    private void ImpedanceBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ImpedanceTb == null) return;
        ImpedanceTb.IsEnabled = ImpedanceBox.SelectedIndex == 2;
    }

    private void ApplyOutput_Click(object sender, RoutedEventArgs e)
    {
        Safe(OutputMsg, "输出设置", () =>
        {
            var idx = ImpedanceBox.SelectedIndex;
            W(idx switch
            {
                1 => $"{O}:IMP INFinity",
                2 => $"{O}:IMP {Inv(D(ImpedanceTb, 50))}",
                _ => $"{O}:IMP 50"
            });
            W($"{O}:POL {Key(PolarityBox)}");
            W($"{O}:SYNC " + (SyncCheck.IsChecked == true ? "ON" : "OFF"));
            W($"{O}:SYNC:POL {Key(SyncPolarityBox)}");
            W($"{O}:NOIS " + (NoiseCheck.IsChecked == true ? "ON" : "OFF"));
            W($"{O}:NOIS:SCAL {Inv(D(NoiseScaleTb, 10))}");
        });
    }

    private void ReadOutput_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var on = Q($"{O}:STAT?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            UpdateOutputUi(on);
            var imp = Q($"{O}:IMP?").Trim();
            if (imp.StartsWith("INF", StringComparison.OrdinalIgnoreCase))
                ImpedanceBox.SelectedIndex = 1;
            else if (double.TryParse(imp, NumberStyles.Float, CultureInfo.InvariantCulture, out var ohm) && Math.Abs(ohm - 50) < 0.01)
                ImpedanceBox.SelectedIndex = 0;
            else { ImpedanceBox.SelectedIndex = 2; ImpedanceTb.Text = imp; }
            SelectByKey(PolarityBox, Q($"{O}:POL?").Trim());
            SyncCheck.IsChecked = Q($"{O}:SYNC?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            SelectByKey(SyncPolarityBox, Q($"{O}:SYNC:POL?").Trim());
            NoiseCheck.IsChecked = Q($"{O}:NOIS?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            NoiseScaleTb.Text = ParseNum(Q($"{O}:NOIS:SCAL?")).ToString("G6", CultureInfo.InvariantCulture);
            OutputMsg.Text = $"已读回：{O} {(on ? "ON" : "OFF")} / 阻抗 {imp}";
        }
        catch (Exception ex) { OutputMsg.Text = "读回失败: " + ex.Message; }
    }

    // ---------- 扫描 ----------

    private void ApplySweep_Click(object sender, RoutedEventArgs e)
    {
        Safe(SweepMsg, "扫描设置", () =>
        {
            W($"{P}:FREQ:STAR {Inv(D(SweepStartBox, 100))}");
            W($"{P}:FREQ:STOP {Inv(D(SweepStopBox, 10000))}");
            W($"{P}:SWE:SPAC {Key(SweepSpacingBox)}");
            W($"{P}:SWE:TIME {Inv(D(SweepTimeTb, 1))}");
            W($"{P}:SWE:STEP {Inv(D(SweepStepTb, 10))}");
            W($"{P}:SWE:TRIG:SOUR {Key(SweepTrigSourceBox)}");
            W($"{P}:SWE:TRIG:SLOP {Key(SweepTrigSlopeBox)}");
            W($"{P}:SWE:TRIG:TRIGOut " + (SweepTrigOutCheck.IsChecked == true ? "ON" : "OFF"));
            W($"{P}:SWE:STAT " + (SweepEnableCheck.IsChecked == true ? "ON" : "OFF"));
        });
    }

    private void ReadSweep_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SweepStartBox.SetBaseValue(ParseNum(Q($"{P}:FREQ:STAR?")), silent: true, preferredUnit: "Hz");
            SweepStopBox.SetBaseValue(ParseNum(Q($"{P}:FREQ:STOP?")), silent: true, preferredUnit: "Hz");
            SelectByKey(SweepSpacingBox, Q($"{P}:SWE:SPAC?").Trim());
            SweepTimeTb.Text = ParseNum(Q($"{P}:SWE:TIME?")).ToString("G6", CultureInfo.InvariantCulture);
            SelectByKey(SweepTrigSourceBox, Q($"{P}:SWE:TRIG:SOUR?").Trim());
            SelectByKey(SweepTrigSlopeBox, Q($"{P}:SWE:TRIG:SLOP?").Trim());
            SweepEnableCheck.IsChecked = Q($"{P}:SWE:STAT?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            SweepMsg.Text = "扫描设置已读回";
        }
        catch (Exception ex) { SweepMsg.Text = "读回失败: " + ex.Message; }
    }

    private void SweepManualTrigger_Click(object sender, RoutedEventArgs e)
    {
        Safe(SweepMsg, "手动触发扫描", () => W($"{P}:SWE:TRIG"));
    }

    // ---------- 脉冲串 ----------

    private void ApplyBurst_Click(object sender, RoutedEventArgs e)
    {
        Safe(BurstMsg, "脉冲串设置", () =>
        {
            W($"{P}:BURS:MODE {Key(BurstModeBox)}");
            W($"{P}:BURS:NCYC {Inv(D(BurstCyclesTb, 1))}");
            W($"{P}:BURS:INT:PER {Inv(D(BurstPeriodTb, 0.01))}");
            W($"{P}:BURS:PHAS {Inv(D(BurstPhaseTb, 0))}");
            W($"{P}:BURS:TDEL {Inv(D(BurstDelayTb, 0))}");
            W($"{P}:BURS:TRIG:SOUR {Key(BurstTrigSourceBox)}");
            W($"{P}:BURS:TRIG:SLOP {Key(BurstTrigSlopeBox)}");
            W($"{P}:BURS:GATE:POL {Key(BurstGatePolarityBox)}");
            W($"{P}:BURS:TRIG:TRIGOut " + (BurstTrigOutCheck.IsChecked == true ? "ON" : "OFF"));
            W($"{P}:BURS:STAT " + (BurstEnableCheck.IsChecked == true ? "ON" : "OFF"));
        });
    }

    private void ReadBurst_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SelectByKey(BurstModeBox, Q($"{P}:BURS:MODE?").Trim());
            BurstCyclesTb.Text = ParseNum(Q($"{P}:BURS:NCYC?")).ToString("G6", CultureInfo.InvariantCulture);
            BurstPeriodTb.Text = ParseNum(Q($"{P}:BURS:INT:PER?")).ToString("G6", CultureInfo.InvariantCulture);
            BurstPhaseTb.Text = ParseNum(Q($"{P}:BURS:PHAS?")).ToString("G6", CultureInfo.InvariantCulture);
            SelectByKey(BurstTrigSourceBox, Q($"{P}:BURS:TRIG:SOUR?").Trim());
            SelectByKey(BurstGatePolarityBox, Q($"{P}:BURS:GATE:POL?").Trim());
            BurstEnableCheck.IsChecked = Q($"{P}:BURS:STAT?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            BurstMsg.Text = "脉冲串设置已读回";
        }
        catch (Exception ex) { BurstMsg.Text = "读回失败: " + ex.Message; }
    }

    private void BurstManualTrigger_Click(object sender, RoutedEventArgs e)
    {
        Safe(BurstMsg, "手动触发脉冲串", () => W($"{P}:BURS:TRIG"));
    }

    // ---------- 调制 ----------

    private void ApplyModLabels()
    {
        // ModTypeBox 的 SelectedIndex 在 XAML 中先于这几个标签创建，事件会提前触发。
        if (ModDepthLabel == null || ModAux1Label == null || ModAux2Label == null) return;
        var type = Key(ModTypeBox).ToUpperInvariant();
        (ModDepthLabel.Text, ModAux1Label.Text, ModAux2Label.Text) = type switch
        {
            "AM" => ("调制深度%", "内调制频率(备用)", "—"),
            "FM" => ("频偏 Hz", "—", "—"),
            "PM" => ("相偏 °", "—", "—"),
            "PWM" => ("占空比偏差%", "—", "—"),
            "ASK" => ("幅度(1=满幅)", "跳变速率 /s", "—"),
            "FSK" => ("跳变频率 Hz", "跳变速率 /s", "—"),
            "PSK" => ("相位跳变 °", "跳变速率 /s", "—"),
            "BPSK" => ("码速率 /s", "—", "—"),
            "QPSK" => ("码速率 /s", "—", "—"),
            "3FSK" => ("第3频率 Hz", "跳变速率 /s", "—"),
            "4FSK" => ("第4频率 Hz", "跳变速率 /s", "—"),
            "OSK" => ("振荡时间 s", "跳变速率 /s", "—"),
            _ => ("调制参数", "参数1", "参数2")
        };
    }

    private void ModTypeBox_SelectionChanged(object sender, SelectionChangedEventArgs e) => ApplyModLabels();

    private void ApplyMod_Click(object sender, RoutedEventArgs e)
    {
        Safe(ModMsg, "调制设置", () =>
        {
            var type = Key(ModTypeBox);
            W($"{P}:MOD:TYPE {type}");
            var depth = D(ModDepthTb, 0);
            var aux1 = D(ModAux1Tb, 0);
            var aux2 = D(ModAux2Tb, 0);
            switch (type.ToUpperInvariant())
            {
                case "AM":
                    W($"{P}:MOD:AM:DEPT {Inv(depth)}");
                    W($"{P}:MOD:AM:INT:FREQ {Inv(D(ModFreqTb, 1000))}");
                    W($"{P}:MOD:AM:INT:FUNC {Key(ModWaveBox)}");
                    break;
                case "FM":
                    W($"{P}:MOD:FM:DEV {Inv(depth)}");
                    W($"{P}:MOD:FM:INT:FREQ {Inv(D(ModFreqTb, 1000))}");
                    W($"{P}:MOD:FM:INT:FUNC {Key(ModWaveBox)}");
                    break;
                case "PM":
                    W($"{P}:MOD:PM:DEV {Inv(depth)}");
                    W($"{P}:MOD:PM:INT:FREQ {Inv(D(ModFreqTb, 1000))}");
                    W($"{P}:MOD:PM:INT:FUNC {Key(ModWaveBox)}");
                    break;
                case "PWM":
                    W($"{P}:MOD:PWM:DEV:DCYC {Inv(depth)}");
                    W($"{P}:MOD:PWM:INT:FREQ {Inv(D(ModFreqTb, 1000))}");
                    W($"{P}:MOD:PWM:INT:FUNC {Key(ModWaveBox)}");
                    break;
                case "ASK":
                    W($"{P}:MOD:ASK:AMPL {Inv(depth)}");
                    W($"{P}:MOD:ASK:INT:RATE {Inv(aux2)}");
                    break;
                case "FSK":
                    W($"{P}:MOD:FSK {Inv(depth)}");
                    W($"{P}:MOD:FSK:INT:RATE {Inv(aux2)}");
                    break;
                case "PSK":
                    W($"{P}:MOD:PSK:PHAS {Inv(depth)}");
                    W($"{P}:MOD:PSK:INT:RATE {Inv(aux2)}");
                    break;
                case "3FSK":
                    W($"{P}:MOD:3FSK {Inv(depth)}");
                    W($"{P}:MOD:3FSK:INT:RATE {Inv(aux2)}");
                    break;
                case "4FSK":
                    W($"{P}:MOD:4FSK {Inv(depth)}");
                    W($"{P}:MOD:4FSK:INT:RATE {Inv(aux2)}");
                    break;
                case "BPSK":
                    W($"{P}:MOD:BPSK:INT:RATE {Inv(depth)}");
                    break;
                case "QPSK":
                    W($"{P}:MOD:QPSK:INT:RATE {Inv(depth)}");
                    break;
                case "OSK":
                    W($"{P}:MOD:OSK:TIME {Inv(depth)}");
                    W($"{P}:MOD:OSK:INT:RATE {Inv(aux2)}");
                    break;
            }
            W($"{P}:MOD:SOUR {Key(ModSourceBox)}");
            W($"{P}:MOD " + (ModEnableCheck.IsChecked == true ? "ON" : "OFF"));
        });
    }

    private void ReadMod_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var type = Q($"{P}:MOD:TYPE?").Trim();
            SelectByKey(ModTypeBox, type);
            ApplyModLabels();
            ModDepthTb.Text = ParseNum(Q($"{P}:MOD:AM:DEPT?")).ToString("G6", CultureInfo.InvariantCulture);
            ModFreqTb.Text = ParseNum(Q($"{P}:MOD:AM:INT:FREQ?")).ToString("G6", CultureInfo.InvariantCulture);
            SelectByKey(ModSourceBox, Q($"{P}:MOD:SOUR?").Trim());
            ModEnableCheck.IsChecked = Q($"{P}:MOD?").Trim().Equals("ON", StringComparison.OrdinalIgnoreCase);
            ModMsg.Text = $"调制已读回（当前 {type}）";
        }
        catch (Exception ex) { ModMsg.Text = "读回失败: " + ex.Message; }
    }

    // ---------- 谐波 ----------

    private void ApplyHarm_Click(object sender, RoutedEventArgs e)
    {
        Safe(HarmMsg, "谐波设置", () =>
        {
            // 谐波没有独立开关：启用 = 波形切到 HARMonic，关闭 = 恢复正弦。
            W($"{P}:FUNC " + (HarmEnableCheck.IsChecked == true ? "HARMonic" : "SINusoid"));
            W($"{P}:HARM:ORD {Inv(D(HarmOrderTb, 3))}");
            W($"{P}:HARM:TYPE {Key(HarmTypeBox)}");
        });
    }

    private void ReadHarm_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            HarmOrderTb.Text = ParseNum(Q($"{P}:HARM:ORD?")).ToString("G6", CultureInfo.InvariantCulture);
            SelectByKey(HarmTypeBox, Q($"{P}:HARM:TYPE?").Trim());
            HarmEnableCheck.IsChecked = Q($"{P}:FUNC?").Trim().StartsWith("HARM", StringComparison.OrdinalIgnoreCase);
            HarmMsg.Text = "谐波设置已读回";
        }
        catch (Exception ex) { HarmMsg.Text = "读回失败: " + ex.Message; }
    }

    // ---------- 通道复制 / 耦合 / 计数器 ----------

    private void CopyCh1To2_Click(object sender, RoutedEventArgs e)
    {
        Safe(ChanMsg, "通道复制 CH1→CH2", () => W(":SYST:CSCopy CH1,CH2"));
    }

    private void CopyCh2To1_Click(object sender, RoutedEventArgs e)
    {
        Safe(ChanMsg, "通道复制 CH2→CH1", () => W(":SYST:CSCopy CH2,CH1"));
    }

    private void ApplyChannel_Click(object sender, RoutedEventArgs e)
    {
        Safe(ChanMsg, "耦合设置", () =>
        {
            // [12-19 复核] 真机命令口径：
            //  1) :COUP ON|OFF 是「三项一起开/关」的总开关，必须在单项之前发，不能放最后（放最后会把三项单项选择全部覆盖 → 以前勾单项等于摆设）；
            //  2) 基准通道只能在三项耦合全关时改，且缩写 :CHAN 在 DG4102 固件报 -113，必须写 :COUPling:CHANnel:BASE；
            //  3) 耦合是设备级状态：三项单独生效，不需要总开关为 ON（总开关只是快捷方式）。
            bool master = CouplingCheck.IsChecked == true;
            if (master) SetCoupleItems(true);
            W(":COUP " + (master ? "ON" : "OFF"));
            if (!master)
                W(DgCommandBuilder.BuildCouplingBaseCommand(CouplingBaseBox.SelectedIndex == 1 ? 2 : 1));
            W(":COUP:FREQ " + (CoupleFreqCheck.IsChecked == true ? "ON" : "OFF"));
            W(":COUP:AMPL " + (CoupleAmpCheck.IsChecked == true ? "ON" : "OFF"));
            W(":COUP:PHAS " + (CouplePhaseCheck.IsChecked == true ? "ON" : "OFF"));
            W(":COUN " + (CounterCheck.IsChecked == true ? "ON" : "OFF"));
            W(":COUN:GATE " + Inv(D(CounterGateTb, 1)));
            W(":COUN:SENS " + Inv(D(CounterSensTb, 50)));
        });
        // 下发后以实机回读为准刷新耦合开关（避免界面与实际不一致）
        try
        {
            string raw = Q(":COUP?").Trim();
            if (DgCommandBuilder.TryParseCouplingSummary(raw, out bool f, out bool p, out bool a))
                ApplyCouplingUi(f, a, p);
        }
        catch { /* 回读失败保留原提示 */ }
    }

    private void ReadCounter_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var r = Q(":COUN:MEAS?").Trim();
            ChanMsg.Text = "频率计: " + r;
            BottomMsg.Text = "频率计 (频率,周期,占空比,正脉宽,负脉宽): " + r;
        }
        catch (Exception ex) { ChanMsg.Text = "读取失败: " + ex.Message; }
    }

    // ---------- 系统 ----------

    private void QueryVersion_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            SysInfoText.Text = $"*IDN?: {Q("*IDN?").Trim()}    SCPI 版本: {Q(":SYST:VERS?").Trim()}";
        }
        catch (Exception ex) { SysInfoText.Text = "查询失败: " + ex.Message; }
    }

    private void ReadError_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var list = new List<string>();
            for (int i = 0; i < 8; i++)
            {
                var err = Q(":SYST:ERR?").Trim();
                list.Add(err);
                if (err.StartsWith("0") || err.StartsWith("+0")) break;
            }
            SysInfoText.Text = "错误队列: " + string.Join(" | ", list);
            BottomMsg.Text = SysInfoText.Text;
        }
        catch (Exception ex) { SysInfoText.Text = "读取失败: " + ex.Message; }
    }

    private void ResetDevice_Click(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "*RST 会把仪器恢复到出厂默认设置，继续？", "确认",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;
        Safe(SysInfoText, "*RST", () => W("*RST"));
    }

    private void Beep_Click(object sender, RoutedEventArgs e) => Safe(SysInfoText, "蜂鸣", () => W(":SYST:BEEP"));

    private void SaveState_Click(object sender, RoutedEventArgs e)
    {
        var slot = (int)Math.Round(D(SaveStateTb, 1));
        Safe(SysInfoText, $"*SAV {slot}", () => W($"*SAV {slot}"));
    }

    private void RecallState_Click(object sender, RoutedEventArgs e)
    {
        var slot = (int)Math.Round(D(SaveStateTb, 1));
        Safe(SysInfoText, $"*RCL {slot}", () => W($"*RCL {slot}"));
    }

    private void StoreFile_Click(object sender, RoutedEventArgs e)
    {
        var path = StorePathTb.Text.Trim();
        if (path.Length == 0) { SysInfoText.Text = "请填写存储路径"; return; }
        Safe(SysInfoText, "存储状态文件", () => W($":MMEM:STOR {path}"));
    }

    private void ListDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            DirText.Text = Q(":MMEM:CAT?").Trim();
            BottomMsg.Text = DirText.Text;
        }
        catch (Exception ex) { DirText.Text = "列目录失败: " + ex.Message; }
    }

    // ---------- SCPI 直通 ----------

    private async void SendScpi_Click(object sender, RoutedEventArgs e) => await SendScpiAsync();

    private async void ScpiBox_KeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        await SendScpiAsync();
    }

    private async Task SendScpiAsync()
    {
        var cmd = (ScpiBox?.Text ?? "").Trim();
        if (cmd.Length == 0) return;
        try
        {
            if (cmd.EndsWith("?", StringComparison.Ordinal))
            {
                var r = await Task.Run(() => Q(cmd));
                BottomMsg.Text = $"{cmd} → {r}";
            }
            else
            {
                await Task.Run(() => W(cmd));
                var err = await Task.Run(() => Q(":SYST:ERR?"));
                BottomMsg.Text = $"{cmd} 已下发（{err.Trim()}）";
            }
        }
        catch (Exception ex) { BottomMsg.Text = "失败: " + ex.Message; }
    }

    // ---------- 工具 ----------

    private static double ParseNum(string s) =>
        double.TryParse(s.Trim().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0;

    /// <summary>把 SCPI 返回的关键字（如 SQU、LIN、NORM）匹配回 ComboBox 的某一项。</summary>
    private static void SelectByKey(ComboBox box, string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        var k = key.Trim().ToUpperInvariant();
        for (int i = 0; i < box.Items.Count; i++)
        {
            if (box.Items[i] is not ComboBoxItem item) continue;
            var text = (item.Content?.ToString() ?? "").ToUpperInvariant();
            if (text.StartsWith(k) || text.Contains(" " + k))
            {
                box.SelectedIndex = i;
                return;
            }
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
