@echo off
setlocal
cd /d "%~dp0"

if not exist ".venv\Scripts\python.exe" (
    echo [1/3] Creating virtual environment...
    python -m venv .venv
    if errorlevel 1 goto :fail
)

echo [2/3] Installing dependencies...
call ".venv\Scripts\activate.bat"
python -m pip install -q --upgrade pip
python -m pip install -q -r requirements.txt
if errorlevel 1 goto :fail

if not exist ".env" (
    echo [INFO] .env not found, copying from .env.example
    copy ".env.example" ".env" >nul
)

echo [3/3] Starting server: http://127.0.0.1:8000/docs
python -m uvicorn app.main:app --host 127.0.0.1 --port 8000
goto :eof

:fail
echo Startup failed. See the error messages above.
pause
