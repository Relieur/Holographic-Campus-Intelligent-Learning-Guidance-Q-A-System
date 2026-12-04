@echo off
chcp 65001 >nul
cd /d "%~dp0"

if not exist ".venv\Scripts\python.exe" (
    echo [1/3] 创建虚拟环境...
    python -m venv .venv
    if errorlevel 1 goto :fail
)

echo [2/3] 安装依赖...
call ".venv\Scripts\activate.bat"
python -m pip install -q --upgrade pip
python -m pip install -q -r requirements.txt
if errorlevel 1 goto :fail

if not exist ".env" (
    echo [提示] 未找到 .env，已从 .env.example 复制一份
    copy ".env.example" ".env" >nul
)

echo [3/3] 启动服务： http://127.0.0.1:8000/docs
python -m uvicorn app.main:app --host 127.0.0.1 --port 8000
goto :eof

:fail
echo 启动失败，请查看上方错误信息。
pause
