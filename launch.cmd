@echo off
rem Double-click to start Space Engineers 2 (Steam) with this plugin, as last built in this folder.
rem It doesn't build: deploy.cmd builds first and then launches. Close the game before running either.
rem It loads this plugin only: the game reads just one -plugins: list.
rem (The zip made by package.ps1 has its own launch.cmd, from tools\.)
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run-game.ps1" -NoBuild
if errorlevel 1 pause
