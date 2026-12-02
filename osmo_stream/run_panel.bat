@echo off
setlocal
cd /d "%~dp0"
py -3.12 osmo_panel.py %*
if "%~1"=="" pause
