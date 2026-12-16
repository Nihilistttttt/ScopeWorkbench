@echo off
chcp 65001 >nul
title ScopeWorkbench 换线核对
echo 本脚本假定：示波器接线已对调（CH1<->CH2、CH3<->CH4）；软件已运行且设备已连接。
echo 将先按跟随源设挡位/时基（每步截图），再切 CH3/CH4 到 20mV/div、-500mV，每频点存 3 帧。
echo 输出目录：C:\Users\hp\Documents\ScopeWorkbench\sweep\swap_check_<时间戳>
echo.
"D:\InstallData\ProgrammingTools\Environment\python\python.exe" "%~dp0swap_check.py" --wiring swapped %*
echo.
echo 完成。按任意键关闭……
pause >nul
