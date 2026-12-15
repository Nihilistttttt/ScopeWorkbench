using System;
using System.Collections.Generic;
using System.Linq;

namespace ScopeWorkbench.Analysis;

/// <summary>单个周期的峰值：峰值时刻（取段内最大样本的时刻）与峰值电压（段内前 N% 样本的均值）。</summary>
public sealed record CyclePeak(double PeakTime, double PeakVolts);

/// <summary>
/// 每周期峰值分析结果。<see cref="Success"/> = false 时 <see cref="Error"/> 说明原因，
/// 其余字段无意义（不抛异常，调用方只需判 Success）。
/// </summary>
public sealed record CyclePeakResult(
    bool Success,
    string? Error,
    double PeriodSec,
    double FrequencyHz,
    IReadOnlyList<CyclePeak> Peaks,
    double Mean,
    double Min,
    double Max,
    double Std);

/// <summary>
/// 每周期峰值分析：示波器自带的 MAX/Vtop 只取单个采样点，对峰值检波电路的输出（噪声敏感）不够准。
/// 这里按检测到的周期分段，每段取前 N% 样本求平均作为该周期的峰值，再给逐周期峰值与统计。
/// 纯静态、无 UI 依赖，便于独立工程离线验证。
/// </summary>
public static class CyclePeakAnalyzer
{
    /// <summary>施密特滞回阈值 = 0.2 × 幅度（幅度 = 去直流后 (max−min)/2）。</summary>
    private const double HysteresisRatio = 0.2;

    /// <summary>
    /// 对一段波形做每周期峰值分析。
    /// </summary>
    /// <param name="times">采样时刻（秒，单调递增；与 <paramref name="volts"/> 等长）。</param>
    /// <param name="volts">采样电压（V）。</param>
    /// <param name="topPercent">百分位：每周期取前 (100−topPercent)% 样本求平均；100 = 纯最大值。50~100 之外钳位。</param>
    /// <returns>结果；失败时 <see cref="CyclePeakResult.Success"/> = false 且带原因。</returns>
    public static CyclePeakResult Analyze(double[]? times, double[]? volts, double topPercent)
    {
        if (times is null || volts is null) return Fail("输入为空");
        if (times.Length != volts.Length) return Fail("时间/电压数组长度不一致");
        if (volts.Length < 10) return Fail("采样点不足（<10），无法做周期分析");
        // P1-2：时间轴必须严格单调且样本有限，否则周期/峰值没有物理意义。
        for (int i = 1; i < times.Length; i++)
        {
            if (!double.IsFinite(times[i]) || !double.IsFinite(times[i - 1]) || times[i] <= times[i - 1])
                return Fail("时间列非严格单调，无法分析周期");
        }
        for (int i = 0; i < volts.Length; i++)
            if (!double.IsFinite(volts[i])) return Fail("电压含非有限值（NaN/Inf），无法分析周期");
        topPercent = Math.Clamp(topPercent, 50, 100);
        int n = volts.Length;

        // 1) 去直流（减均值）——**只用于找周期**（滞回阈值不受直流偏置影响）；
        //    峰值取**原始电压**（含直流偏置）：用户要的是峰值检波电路输出的真实电压，
        //    且与验证基准（Python 对同一批 CSV 的实现）一致。
        double dc = 0;
        for (int i = 0; i < n; i++) dc += volts[i];
        dc /= n;
        var x = new double[n];
        double lo = double.MaxValue, hi = double.MinValue;
        for (int i = 0; i < n; i++)
        {
            x[i] = volts[i] - dc;
            if (x[i] < lo) lo = x[i];
            if (x[i] > hi) hi = x[i];
        }
        double amp = (hi - lo) / 2;
        if (amp <= 0) return Fail("无交流分量（数据为常数），无法找周期");
        double h = HysteresisRatio * amp;

        // 2) 施密特滞回找上升过零：low 状态下 x >= h → 回溯找最近一次升穿 0 的索引记为周期起点；
        //    high 状态下 x <= −h → 回 low。
        //    ⚠ 必须在 x 达到 +h 的那一刻就回溯：等进入 high 之后再判断 x[i−1] < 0，
        //    0 点早已越过（噪声大时会差好几个样本）——这是这类实现最常见的错误。
        var starts = new List<int>();
        bool high = false;
        for (int i = 0; i < n; i++)
        {
            if (!high)
            {
                if (x[i] >= h)
                {
                    // 回溯到最后一个 x<=0 的样本，过零点 = 其后一格（x[j]>0 且 x[j−1]<=0）
                    int j = i;
                    while (j > 0 && x[j - 1] > 0) j--;
                    if (j > 0) starts.Add(j);   // j==0：过零发生在数据起点之前，这段不完整，弃用
                    high = true;
                }
            }
            else if (x[i] <= -h)
            {
                high = false;
            }
        }

        // 3) 周期 = 相邻过零间隔经中位数过滤后的均值（剔除 0.5~2 倍中位数以外的离群间隔）
        if (starts.Count < 2) return Fail("未检测到稳定周期（过零点不足）");
        var intervals = new List<double>(starts.Count - 1);
        for (int i = 1; i < starts.Count; i++)
            intervals.Add(times[starts[i]] - times[starts[i - 1]]);
        var ordered = intervals.OrderBy(v => v).ToList();
        double median = ordered.Count % 2 == 1
            ? ordered[ordered.Count / 2]
            : (ordered[ordered.Count / 2 - 1] + ordered[ordered.Count / 2]) / 2;
        if (median <= 0) return Fail("过零间隔非正，无法估计周期");
        var kept = intervals.Where(v => v >= 0.5 * median && v <= 2 * median).ToList();
        if (kept.Count < 2) return Fail("未检测到稳定周期（点数/间隔过滤后不足）");
        double period = kept.Average();
        if (period <= 0) return Fail("周期非正");
        double freq = 1.0 / period;

        // 4) 按过零点分段：只统计**完整周期** [start_k, start_{k+1})；最后一段从最后一个过零点
        //    到数据末尾，没有下一个过零点可确认周期结束，属于不完整周期，不再计入峰值统计（P1-2）。
        var peaks = new List<CyclePeak>();
        double sum = 0, min = double.MaxValue, max = double.MinValue;
        for (int k = 0; k + 1 < starts.Count; k++)
        {
            int from = starts[k];
            int to = starts[k + 1];
            int len = to - from;
            if (len <= 0) continue;

            // 前 N% 样本数：100 → 0 个 → 钳到 1（= 纯最大值）；99 → 1%；至少 1 个
            int take = (int)Math.Floor(len * (100.0 - topPercent) / 100.0 + 1e-9);
            take = Math.Clamp(take, 1, len);

            int maxIdx = from;
            for (int i = from + 1; i < to; i++)
                if (volts[i] > volts[maxIdx]) maxIdx = i;

            // 段内按电压降序取前 take 个求平均（原始电压；n 小于 take 时全取）
            var top = new List<double>(take);
            var idx = Enumerable.Range(from, len).OrderByDescending(i => volts[i]).Take(take);
            top.AddRange(idx.Select(i => volts[i]));
            double peak = top.Average();
            peaks.Add(new CyclePeak(times[maxIdx], peak));

            sum += peak;
            if (peak < min) min = peak;
            if (peak > max) max = peak;
        }
        if (peaks.Count == 0) return Fail("未检测到稳定周期（分段为空）");

        double mean = sum / peaks.Count;
        double var = peaks.Sum(p => (p.PeakVolts - mean) * (p.PeakVolts - mean)) / peaks.Count; // 总体标准差
        double std = Math.Sqrt(var);

        return new CyclePeakResult(true, null, period, freq, peaks, mean, min, max, std);
    }

    private static CyclePeakResult Fail(string error) =>
        new(false, error, 0, 0, Array.Empty<CyclePeak>(), 0, 0, 0, 0);
}
