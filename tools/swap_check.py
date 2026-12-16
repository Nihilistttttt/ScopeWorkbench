"""换线核对脚本（ScopeWorkbench 测试后门 127.0.0.1:18765）。

用途：在示波器通道接线对调后（CH1<->CH2、CH3<->CH4），核对
  CH1/CH2 差分、CH3/CH4（UO 与 XI_SE 顶部）读数，分离“电路误差”与“示波器通道零点/增益差”。
前置：ScopeWorkbench 已运行、设备已连接、信号源 CH1 输出开启；DG 默认标称 1 Vpp 点。
接线（WIRING='swapped'）：
  CH1=XI_N, CH2=XI_P, CH3=UO, CH4=XI_SE
  （标准接线：CH1=XI_P, CH2=XI_N, CH3=XI_SE, CH4=UO，用 --wiring standard）
用法：
  D:\\InstallData\\ProgrammingTools\\Environment\\python\\python.exe swap_check.py [--wiring swapped]
输出：
  C:\\Users\\hp\\Documents\\ScopeWorkbench\\sweep\\swap_check_<时间戳>\
    SW_<f>_M_follow.bmp/.json   步1：改频点+跟随源后截图（竖直挡位/偏移由跟随源自动给）
    SW_<f>_M_fine.bmp/.json     步2：CH3/CH4 切到 20 mV/div、-500 mV 后截图
    SW_<f>_S1..S3.bmp/.csv/.json 步3：每个频点 3 帧波形（帧间隔 >= 10 个信号周期）
    summary.json / summary.csv / summary.md
所有步骤都经软件（后门）执行，不直接发 SCPI。
"""
import argparse, csv, glob, json, math, os, re, sys, time, urllib.request, urllib.error

HOOK = 'http://127.0.0.1:18775'  # placeholder overwritten below
HOOK = os.environ.get('SWB_HOOK', 'http://127.0.0.1:18765')
SAVEDIR = r'C:\Users\hp\Documents\ScopeWorkbench\sweep'
FREQS = [1000, 10000, 100000]
N_FRAMES = 3
GAP_PERIODS = 10
FINE_SCALE_V = 0.02     # 20 mV/div
FINE_OFFSET_V = -0.5    # Rigol :CHANn:OFFS 符号：屏幕中心电压 = -OFFS → +0.5 V
CLIP_KEEP_ABOVE_V = 0.405  # CH4(XI_SE 顶部截顶)参与拟合的最低电压（窗口 0.4~0.6 V）
RUN = time.strftime('%Y%m%d_%H%M%S')


def http(path, data=None, timeout=120):
    url = HOOK + path
    body = None
    hdr = {}
    if data is not None:
        body = json.dumps(data).encode('utf-8')
        hdr['Content-Type'] = 'application/json'
    req = urllib.request.Request(url, data=body, headers=hdr)
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r:
            return json.loads(r.read().decode('utf-8'))
    except urllib.error.HTTPError as e:
        raise RuntimeError('HTTP %d %s: %s' % (e.code, path, e.read().decode('utf-8', 'replace')[:300]))


def state():
    return http('/state')


def logs(since=0):
    return http('/logs?since=%d' % since)


def log(msg, fp=None):
    line = '[%s] %s' % (time.strftime('%H:%M:%S'), msg)
    print(line, flush=True)
    if fp:
        with open(fp, 'a', encoding='utf-8') as f:
            f.write(line + '\n')


def parse_csv(path):
    with open(path, newline='') as f:
        r = csv.reader(f)
        hdr = next(r)
        cols = {h: [] for h in hdr}
        for row in r:
            if len(row) != len(hdr):
                continue
            for h, x in zip(hdr, row):
                cols[h].append(float(x))
    return {k: list(v) for k, v in cols.items()}


def linfit_resid(t, y, idx, f):
    w = 2 * math.pi * f
    rows = []
    for i in idx:
        rows.append((math.sin(w * t[i]), math.cos(w * t[i]), 1.0, y[i]))
    n = len(rows)
    if n < 5:
        raise ValueError('too few points for fit: %d' % n)
    # normal equations 3x3 (pure python, avoid numpy dependency)
    a = [[0.0] * 3 for _ in range(3)]
    b = [0.0] * 3
    for s, c, one, v in rows:
        vec = (s, c, one)
        for i in range(3):
            for j in range(3):
                a[i][j] += vec[i] * vec[j]
            b[i] += vec[i] * v
    # gaussian elimination
    m = [a[i] + [b[i]] for i in range(3)]
    for col in range(3):
        piv = max(range(col, 3), key=lambda r: abs(m[r][col]))
        m[col], m[piv] = m[piv], m[col]
        if abs(m[col][col]) < 1e-18:
            raise ValueError('singular fit matrix')
        for r in range(col + 1, 3):
            k = m[r][col] / m[col][col]
            for j in range(col, 4):
                m[r][j] -= k * m[col][j]
    x = [0.0] * 3
    for i in (2, 1, 0):
        s = m[i][3] - sum(m[i][j] * x[j] for j in range(i + 1, 3))
        x[i] = s / m[i][i]
    cs, cc, off = x
    amp = math.hypot(cs, cc)
    resid = [v - (cs * s + cc * c + off) for s, c, one, v in rows]
    rms = math.sqrt(sum(e * e for e in resid) / n)
    return amp, off, off + amp, rms, n


def fit_full(t, y, f):
    idx = list(range(len(y)))
    return linfit_resid(t, y, idx, f)


def fit_unclipped(t, y, f, thr):
    idx = [i for i, v in enumerate(y) if v > thr]
    return linfit_resid(t, y, idx, f)


def sorted_top(y, frac):
    k = max(1, int(math.ceil(len(y) * frac)))
    return sum(sorted(y)[-k:]) / k


def parse_hw_dg(st):
    s = (st.get('gen') or {}).get('hwCh1') or ''
    m = re.search(r'Freq\s*=\s*([0-9.eE+-]+)', s)
    f = float(m.group(1)) if m else None
    m = re.search(r'Vpp\s*=\s*([0-9.eE+-]+)', s)
    vpp = float(m.group(1)) if m else None
    m = re.search(r'Offset\s*=\s*([0-9.eE+-]+)', s)
    off = float(m.group(1)) if m else None
    return f, vpp, off


def wait_apply(since, timeout=30):
    t0 = time.time()
    applied = tb = link = esp_reset = False
    while time.time() - t0 < timeout:
        for it in logs(since).get('lines', []):
            ln = it['line']
            if '信号源 CH1 已应用' in ln:
                applied = True
            if ('时基跟随' in ln) or ('时基设置为' in ln):
                tb = True
            if '[校准] 联动' in ln:
                link = True
            if '复位' in ln and '脉冲' in ln:
                esp_reset = True
        if applied and tb:
            break
        time.sleep(0.25)
    return applied, tb, link, esp_reset


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--wiring', default='swapped', choices=('swapped', 'standard'))
    ap.add_argument('--freqs', default=','.join(str(x) for x in FREQS))
    args = ap.parse_args()
    swapped = args.wiring == 'swapped'
    freqs = [float(x) for x in args.freqs.split(',') if x.strip()]
    subdir = 'swap_check_' + RUN
    outdir = os.path.join(SAVEDIR, subdir)
    os.makedirs(outdir, exist_ok=True)
    logfile = os.path.join(outdir, 'run.log')

    st = state()
    dv = st.get('devices', {})
    if not dv.get('scopeConnected') or not dv.get('dgOpen'):
        raise SystemExit('设备未连接：scope=%s dg=%s（先点自动连接）' % (dv.get('scopeConnected'), dv.get('dgOpen')))
    log('设备：scope=%s dg=%s esp=%s wiring=%s → %s' % (
        dv.get('scopeInfo'), (dv.get('dgInfo') or '')[:24], dv.get('espOnline'), args.wiring, outdir), logfile)

    # 勾选跟随源三件套，并把触发源切到会过零的通道（对调后 CH3=UO/CH4=XI_SE顶部 都不过零）
    for name in ('BatchFollow', 'FollowDgFreqCheck', 'EspFollowFreqCheck'):
        c = (state().get('controls', {}) or {}).get(name) or {}
        if not c.get('checked'):
            log('WARN %s 未勾选 → 勾上' % name, logfile)
            http('/set', {'target': name, 'value': True})
            time.sleep(0.3)
    trig_src = 'CH2' if swapped else 'CH3'
    http('/set', {'target': 'TrigSourceBox', 'value': trig_src})
    http('/set', {'target': 'TrigLevelBox', 'value': 0, 'unit': 'V'})
    http('/click', {'target': 'TrigApplyButton'})
    time.sleep(0.8)
    log('触发源设为 %s 0 V（对调后 CH3/CH4 为直流/截顶信号，不过零）' % trig_src, logfile)

    def save_shot(prefix):
        r = http('/save', {'prefix': prefix, 'directory': subdir, 'waveform': False}, timeout=120)
        if not r.get('ok'):
            raise RuntimeError('shot failed: %s' % r)
        return r

    def save_frame(prefix):
        r = http('/save', {'prefix': prefix, 'directory': subdir, 'waveform': True}, timeout=180)
        if not r.get('ok'):
            raise RuntimeError('save failed: %s' % r)
        d = r.get('directory') or outdir
        csvp = os.path.join(d, prefix + '.csv')
        if not os.path.exists(csvp):
            cands = sorted(glob.glob(os.path.join(d, prefix + '*.csv')), key=os.path.getmtime)
            if not cands:
                raise RuntimeError('csv not found: ' + csvp)
            csvp = cands[-1]
        return csvp

    def set_fine():
        r1 = http('/set', {'target': 'CH3.ScaleBox', 'value': FINE_SCALE_V, 'unit': 'mV'})
        r2 = http('/set', {'target': 'CH3.OffsetBox', 'value': FINE_OFFSET_V, 'unit': 'V'})
        r3 = http('/applych', {'ch': 3}, timeout=60)
        r4 = http('/set', {'target': 'CH4.ScaleBox', 'value': FINE_SCALE_V, 'unit': 'mV'})
        r5 = http('/set', {'target': 'CH4.OffsetBox', 'value': FINE_OFFSET_V, 'unit': 'V'})
        r6 = http('/applych', {'ch': 4}, timeout=60)
        oks = [bool(x.get('ok')) for x in (r1, r2, r3, r4, r5, r6)]
        return all(oks), oks

    frames_out = []
    for f in freqs:
        since = logs().get('last', 0)
        http('/set', {'target': 'GenFreqBox', 'value': float(f), 'unit': 'Hz'})
        t0 = time.time()
        while time.time() - t0 < 4:
            if any('[校准] 联动' in it['line'] for it in logs(since).get('lines', [])):
                break
            time.sleep(0.2)
        time.sleep(0.6)
        http('/click', {'target': 'GenApplyButton'})
        applied, tb, link, esp_reset = wait_apply(since)
        if not applied:
            log('%g Hz: WARN 应用未确认 applied=%s tb=%s' % (f, applied, tb), logfile)
        time.sleep(max(2.5, min(8.0, 3.0 / f)))
        st = state()
        hw_f, hw_vpp, hw_off = parse_hw_dg(st)
        tb_s = (st.get('controls', {}).get('TimebaseBox') or {}).get('value')
        shot1 = save_shot('SW_%06g_M_follow' % f)
        log('%g Hz: 步1 跟随源后截图 %s（DG %s Vpp/%s V，时基 %s）' % (
            f, os.path.basename(shot1.get('prefix', '')), hw_vpp, hw_off, ('%.4g s/div' % tb_s) if tb_s else '?'), logfile)

        ok, oks = set_fine()
        if not ok:
            log('%g Hz: WARN 细挡位设置异常 %s（如梦先看跟随源截图）' % (f, oks), logfile)
        time.sleep(1.5)
        shot2 = save_shot('SW_%06g_M_fine' % f)
        log('%g Hz: 步2 CH3/CH4=20 mV/div,-500 mV 后截图 %s' % (f, os.path.basename(shot2.get('prefix', ''))), logfile)

        prev_start = None
        gap_s = GAP_PERIODS / float(f)
        for k in range(N_FRAMES):
            if prev_start is not None:
                remain = gap_s - (time.time() - prev_start)
                if remain > 0.05:
                    time.sleep(remain)
            prefix = 'SW_%06g_S%d' % (f, k + 1)
            t_start = time.time()
            csvp = save_frame(prefix)
            save_s = time.time() - t_start
            prev_start = t_start
            d = parse_csv(csvp)
            t = d['time_s']
            ch1, ch2, ch3, ch4 = d['ch1_v'], d['ch2_v'], d['ch3_v'], d['ch4_v']
            if swapped:
                diff = [b - a for a, b in zip(ch1, ch2)]   # XI_P - XI_N = CH2 - CH1
                uo = ch3
                xi = ch4
                uo_desc, xi_desc = 'CH3', 'CH4'
                xi_fit = fit_unclipped(t, xi, f, CLIP_KEEP_ABOVE_V)
            else:
                diff = [a - b for a, b in zip(ch1, ch2)]
                uo = ch4
                xi = ch3
                uo_desc, xi_desc = 'CH4', 'CH3'
                xi_fit = fit_full(t, xi, f)
            diff_fit = fit_full(t, diff, f)
            xi_amp, xi_off, xi_peak, xi_rms, xi_n = xi_fit
            d_amp, d_off, d_peak, d_rms, d_n = diff_fit
            dg_peak = (hw_vpp / 2.0 + hw_off) if (hw_vpp is not None and hw_off is not None) else float('nan')
            dg_amp = (hw_vpp / 2.0) if hw_vpp is not None else float('nan')
            fr = {
                'freq': f, 'tag': 'S%d' % (k + 1), 'csv': csvp, 'save_s': save_s,
                'wiring': args.wiring, 'uo_ch': uo_desc, 'xi_ch': xi_desc,
                'dg_vpp': hw_vpp, 'dg_offset': hw_off,
                'uo_mean_mV': sum(uo) / len(uo) * 1000.0,
                'uo_ripple_mV': (max(uo) - min(uo)) * 1000.0,
                'uo_max_mV': max(uo) * 1000.0, 'uo_min_mV': min(uo) * 1000.0,
                'xi_amp_mV': xi_amp * 1000.0, 'xi_off_mV': xi_off * 1000.0,
                'xi_peak_mV': xi_peak * 1000.0, 'xi_max_mV': max(xi) * 1000.0,
                'xi_top1_mV': sorted_top(xi, 0.01) * 1000.0, 'xi_fit_rms_mV': xi_rms * 1000.0, 'xi_fit_n': xi_n,
                'diff_amp_mV': d_amp * 1000.0, 'diff_off_mV': d_off * 1000.0,
                'diff_peak_mV': d_peak * 1000.0, 'diff_max_mV': max(diff) * 1000.0,
                'diff_fit_rms_mV': d_rms * 1000.0,
                'dg_peak_mV': dg_peak * 1000.0, 'dg_amp_mV': dg_amp * 1000.0,
                # 误差口径（mV）：系统=UO 均值 − 差分正峰；S2=差分→SE；S3=SE→UO；S1=转接板 SE→差分
                'SYS_mV': (sum(uo) / len(uo) - d_peak) * 1000.0,
                'SYS_vs_max_mV': (sum(uo) / len(uo) - max(diff)) * 1000.0,
                'S2_mV': (xi_peak - d_peak) * 1000.0,
                'S2_dc_mV': (xi_off - d_off) * 1000.0,
                'S2_amp_mV': (xi_amp - d_amp) * 1000.0,
                'S2_gain': (xi_amp / d_amp) if d_amp else float('nan'),
                'S3_mV': (sum(uo) / len(uo) - xi_peak) * 1000.0,
                'S3_vs_max_mV': (sum(uo) / len(uo) - max(xi)) * 1000.0,
                'S1_mV': (d_peak - dg_peak) * 1000.0,
                'S1_dc_mV': ((d_off - hw_off) * 1000.0 if hw_off is not None else float('nan')),
                'S1_amp_mV': (d_amp - dg_amp) * 1000.0,
                'S1_gain': (d_amp / dg_amp) if dg_amp else float('nan'),
            }
            frames_out.append(fr)
            log('%8g Hz %s | UO[%s] %.4f mV rip %.2f | XI[%s] fitPk %.1f max %.1f (n=%d) | '
                'diff fitPk %.1f amp %.1f | S1 %.1f (g %.4f) | S2 %.1f (dc %.1f amp %.1f g %.4f) | '
                'S3 %.1f | SYS %.1f | %.1fs' % (
                    f, fr['tag'], uo_desc, fr['uo_mean_mV'], fr['uo_ripple_mV'],
                    xi_desc, fr['xi_peak_mV'], fr['xi_max_mV'], xi_n,
                    fr['diff_peak_mV'], fr['diff_amp_mV'],
                    fr['S1_mV'], fr['S1_gain'], fr['S2_mV'], fr['S2_dc_mV'], fr['S2_amp_mV'], fr['S2_gain'],
                    fr['S3_mV'], fr['SYS_mV'], save_s), logfile)

    # 汇总
    def agg(key, f):
        vals = [x[key] for x in frames_out if x['freq'] == f and x[key] == x[key]]
        return sum(vals) / len(vals) if vals else float('nan')

    lines = ['# 换线核对汇总 (wiring=%s, %s)' % (args.wiring, RUN), '',
             '接线：' + ('CH1=XI_N, CH2=XI_P, CH3=UO, CH4=XI_SE（顶部截顶拟合 n=%d）' % frames_out[0]['xi_fit_n'] if swapped
                        else 'CH1=XI_P, CH2=XI_N, CH3=XI_SE, CH4=UO'), '',
             '| 频率Hz | UO均mV | UO纹波mV | XI峰mV | 差分峰mV | S1板SE→差分 | S2差分→SE (dc/amp) | S3峰检 | 系统UO−差分 |',
             '|---|---|---|---|---|---|---|---|---|']
    for f in freqs:
        lines.append('| %g | %.2f | %.2f | %.1f | %.1f | %+.1f (g=%.4f) | %+.1f (%+.1f/%+.1f, g=%.4f) | %+.1f | %+.1f |' % (
            f, agg('uo_mean_mV', f), agg('uo_ripple_mV', f), agg('xi_peak_mV', f), agg('diff_peak_mV', f),
            agg('S1_mV', f), agg('S1_gain', f), agg('S2_mV', f), agg('S2_dc_mV', f), agg('S2_amp_mV', f),
            agg('S2_gain', f), agg('S3_mV', f), agg('SYS_mV', f)))
    md = '\n'.join(lines) + '\n'
    with open(os.path.join(outdir, 'summary.md'), 'w', encoding='utf-8') as fh:
        fh.write(md)
    with open(os.path.join(outdir, 'summary.json'), 'w', encoding='utf-8') as fh:
        json.dump(frames_out, fh, ensure_ascii=False, indent=1)
    cols = list(frames_out[0].keys())
    with open(os.path.join(outdir, 'summary.csv'), 'w', newline='', encoding='utf-8') as fh:
        w = csv.DictWriter(fh, fieldnames=cols)
        w.writeheader()
        w.writerows(frames_out)
    print(md)
    log('输出目录: ' + outdir, logfile)


if __name__ == '__main__':
    main()
