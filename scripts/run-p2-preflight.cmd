@echo off
REM ---------------------------------------------------------------------------------------------
REM  P2 PRODUCTION MIGRATION - PREFLIGHT (VERIFY ONLY).
REM
REM  Runs scripts\p2-migration-preflight.ps1 without -Execute, so it verifies every guard and
REM  applies nothing. This wrapper deliberately has no way to pass -Execute: applying the six
REM  migrations to ai_investment is a deliberate act, and it is performed by invoking the
REM  PowerShell script directly with -Execute and an -ExpectedHead.
REM
REM  IT MUST INVOKE pwsh, NOT powershell.
REM
REM  This wrapper previously called Windows PowerShell 5.1, which the preflight does not run
REM  correctly under. Under 5.1 a native command loses the embedded double quotes from an argument,
REM  so the preflight's
REM
REM      select "MigrationId" from "__EFMigrationsHistory"
REM
REM  reached psql unquoted, PostgreSQL folded the identifier to lower case, and every migration
REM  read failed with 'relation "__efmigrationshistory" does not exist'. The failure was
REM  fail-closed - the script stops in its pre-state section, long before anything is applied - but
REM  it made the wrapper unusable. pwsh 7 passes arguments through unaltered, and pwsh 7 is what
REM  the script was verified under.
REM
REM  Before running, set in THIS shell:
REM     set AIINV_DESIGNTIME_DB=<connection string naming ai_investment>
REM     set AIINV_ALLOW_PRODUCTION_MIGRATIONS=I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE
REM     set Providers__Eodhd__Enabled=false
REM     set Providers__SecEdgar__Enabled=false
REM ---------------------------------------------------------------------------------------------
setlocal

where pwsh >nul 2>&1
if errorlevel 1 (
  echo.
  echo   STOPPING. pwsh ^(PowerShell 7+^) was not found on PATH.
  echo.
  echo   This preflight is not run under Windows PowerShell 5.1: quoted SQL identifiers do not
  echo   survive 5.1's native-command argument passing, so every migration-history read fails.
  echo   Install PowerShell 7 or run the .ps1 directly under pwsh.
  echo.
  exit /b 9
)

pwsh -NoProfile -ExecutionPolicy Bypass -File "%~dp0p2-migration-preflight.ps1" %*
exit /b %ERRORLEVEL%
