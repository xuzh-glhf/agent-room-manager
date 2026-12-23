@echo off
setlocal
cd /d "%~dp0"
powershell.exe -NoProfile -ExecutionPolicy RemoteSigned -File "%~dp0Windows\Build.ps1" -Output .build\tests -Tests
if errorlevel 1 exit /b 1
".build\tests\DesktopTests.exe"
if errorlevel 1 exit /b 1
set "UV_CACHE_DIR=%CD%\.build\uv-cache"
where.exe uv.exe >nul 2>nul
if not errorlevel 1 (
    uv.exe run --offline --no-python-downloads --python ">=3.10" -- python -X utf8 Windows\Tests\test_rooms.py
    goto done
)
where.exe py.exe >nul 2>nul
if not errorlevel 1 (
    py.exe -3 -X utf8 Windows\Tests\test_rooms.py
    goto done
)
python.exe -X utf8 Windows\Tests\test_rooms.py
:done
exit /b %errorlevel%
