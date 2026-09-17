@echo off
setlocal
rem BUILD ONLY. No tests, no network, no database.

cd /d "%~dp0.."

echo.
echo === Release build (warnings are errors) ===
echo.

dotnet build "%~dp0..\AI-Investment-Analyst.sln" -c Release --nologo > "%~dp0..\artifacts\verify\build-check.log" 2>&1
set EXITCODE=%ERRORLEVEL%

echo Exit code: %EXITCODE%
echo.
findstr /C:"error " "%~dp0..\artifacts\verify\build-check.log"
echo.
echo Full log: artifacts\verify\build-check.log
echo.
pause

REM  Propagate it, and note the shape of the line: 'endlocal & exit /b %EXITCODE%', not 'endlocal'
REM  followed by 'exit /b %EXITCODE%'.
REM
REM  Without any propagation this script ENDED on 'pause'/'endlocal' and returned THEIR exit code,
REM  which is always 0 - so a caller checking the status saw success while the log recorded compiler
REM  errors. Observed in DOM-3C: a build that failed with CS0051 still produced exit 0. The sibling
REM  fix is in run-full-suite.cmd, with the same shape and the same reason.
REM
REM  And the obvious repair does not work: 'endlocal' discards the variable set inside 'setlocal',
REM  so a later 'exit /b %EXITCODE%' expands to 'exit /b' and returns 0 again.
endlocal & exit /b %EXITCODE%
