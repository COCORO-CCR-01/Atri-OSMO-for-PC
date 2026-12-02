@echo off
setlocal
cd /d "%~dp0"
py -3.12 osmo_view.py %*
if "%~1"=="" pause
