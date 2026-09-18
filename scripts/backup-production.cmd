@echo off
REM ---------------------------------------------------------------------------
REM  Double-clickable launcher for the guarded production backup.
REM
REM  It sets nothing. The three variables the backup needs are deliberately the
REM  operator's to supply, because each one is a decision:
REM
REM    AIINV_PRODUCTION_BACKUP_DB     which database
REM    AIINV_ALLOW_PRODUCTION_BACKUP  the exact acknowledgement token
REM    AIINV_PRODUCTION_BACKUP_DIR    where the copy goes
REM
REM  A launcher that filled any of them in would be choosing on the operator's
REM  behalf, which is the shape every guard in this repository exists to avoid.
REM
REM  PowerShell 7 (pwsh), not Windows PowerShell: the script loads the .NET 8
REM  assembly that holds the policy, so the decision and its tests are the same
REM  code rather than two copies that agree today.
REM ---------------------------------------------------------------------------
setlocal
cd /d "%~dp0.."

pwsh -NoProfile -ExecutionPolicy Bypass -File "scripts\backup-production.ps1" %*
set EXITCODE=%ERRORLEVEL%

echo.
echo Backup exit code: %EXITCODE%
if not "%EXITCODE%"=="0" (
  echo.
  echo REFUSED or FAILED. What the codes mean:
  echo    2 = the Release build or pg_dump is missing
  echo    3 = AIINV_PRODUCTION_BACKUP_DB is not set, or carries no credential
  echo    4 = the acknowledgement is missing or is not the exact token
  echo    5 = the target does not name exactly one database
  echo    6 = that is not a database this path backs up
  echo    7 = AIINV_PRODUCTION_BACKUP_DIR is relative, unset, or a build directory
  echo    8 = a backup of that name already exists and is never overwritten
)
echo.
endlocal
