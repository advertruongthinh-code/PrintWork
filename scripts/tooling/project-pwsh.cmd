@echo off
set "PRINTWORK_PWSH=%~dp0..\..\.tooling\runtime\powershell"
set "PSModulePath=%PRINTWORK_PWSH%\Modules;%PSModulePath%"
"%PRINTWORK_PWSH%\pwsh.exe" %*
exit /b %ERRORLEVEL%
