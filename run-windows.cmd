@echo off
setlocal
cd /d "%~dp0"
if not exist "dist\AgentRoom-Windows\RoomManager.exe" goto build
if not exist "dist\AgentRoom-Windows\room.exe" goto build
goto launch
:build
call "%~dp0build-windows.cmd"
if errorlevel 1 (
    pause
    exit /b 1
)
:launch
start "" "%~dp0dist\AgentRoom-Windows\RoomManager.exe"
