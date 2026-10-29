@echo off
rem Run the client with the normal Windows platform plugin.
rem Clears QT_QPA_PLATFORM so a leftover offscreen setting from a smoke test
rem cannot block start-up.
set "QT_QPA_PLATFORM="
start "" "%~dp0printwork-client.exe"
