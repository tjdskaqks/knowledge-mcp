: << 'CMDBLOCK'
@echo off
setlocal
set "SCRIPT_DIR=%~dp0"
py -3 -V >nul 2>nul
if %ERRORLEVEL%==0 (
  py -3 "%SCRIPT_DIR%goal_guard.py" %*
  exit /b %ERRORLEVEL%
)
python -V >nul 2>nul
if %ERRORLEVEL%==0 (
  python "%SCRIPT_DIR%goal_guard.py" %*
  exit /b %ERRORLEVEL%
)
python3 -V >nul 2>nul
if %ERRORLEVEL%==0 (
  python3 "%SCRIPT_DIR%goal_guard.py" %*
  exit /b %ERRORLEVEL%
)
echo {}
exit /b 0
CMDBLOCK
SCRIPT_DIR="$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)"
if command -v python3 >/dev/null 2>&1; then
  exec python3 "$SCRIPT_DIR/goal_guard.py" "$@"
elif command -v python >/dev/null 2>&1; then
  exec python "$SCRIPT_DIR/goal_guard.py" "$@"
else
  printf '{}\n'
  exit 0
fi
