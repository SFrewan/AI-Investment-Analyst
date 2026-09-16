@echo off
REM ---------------------------------------------------------------------------------------------
REM  P2 PRODUCTION MIGRATION - PREFLIGHT (VERIFY ONLY).
REM
REM  Runs scripts\p2-migration-preflight.ps1 without -Execute, so it verifies every guard and
REM  applies nothing. This wrapper deliberately has no way to pass -Execute: applying the six
REM  migrations to ai_investment is a deliberate act, and it is performed by invoking the
REM  PowerShell script directly with -Execute and an -ExpectedHead.
REM
REM  Before running, set in THIS shell:
REM     set AIINV_DESIGNTIME_DB=<connection string naming ai_investment>
REM     set AIINV_ALLOW_PRODUCTION_MIGRATIONS=I-UNDERSTAND-THIS-APPLIES-SCHEMA-TO-THE-EVIDENCE-DATABASE
REM     set Providers__Eodhd__Enabled=false
REM     set Providers__SecEdgar__Enabled=false
REM ---------------------------------------------------------------------------------------------
setlocal
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0p2-migration-preflight.ps1" %*
exit /b %ERRORLEVEL%
