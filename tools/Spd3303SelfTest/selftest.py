# -*- coding: utf-8 -*-
"""按手册标准语法复测：OUTP CH1,ON / MEAS:POWEr? 等变体"""
import sys, time
sys.stdout.reconfigure(encoding='utf-8')
from spd_client import Spd

HOST = '169.254.102.100'

with Spd(HOST) as d:
    print('[按手册语法开启输出]')
    d.write('OUTP CH1,ON')
    time.sleep(1.0)
    print('   MEAS:VOLT? CH1 ->', d.ask('MEAS:VOLT? CH1').decode().strip())
    print('   MEAS:CURR? CH1 ->', d.ask('MEAS:CURR? CH1').decode().strip())
    print('   MEAS:POWEr? CH1 ->', repr(d.ask('MEAS:POWEr? CH1').decode().strip()))

    print('[输出状态查询变体]')
    for q in ['OUTP? CH1', 'OUTPut? CH1', 'OUTP:STAT? CH1', 'SYST:OUTP?']:
        try:
            print(f'   {q:14s} -> {d.ask(q).decode(errors="replace").strip()!r}')
            time.sleep(0.3)
        except Exception as e:
            print(f'   {q:14s} -> 异常 {e}')

    print('[恢复]')
    d.write('OUTP CH1,OFF')
    time.sleep(0.5)
    print('   MEAS:VOLT? CH1 ->', d.ask('MEAS:VOLT? CH1').decode().strip())

    print('[错误队列]')
    print('   SYST:ERR? ->', d.ask('SYST:ERR?').decode().strip())
print('完成。')
