@echo off
rem Builds TABMP. Same as build.ps1 (pass the same options, e.g. build.cmd -GameDir "C:\GOG Games\They Are Billions").
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0build.ps1" %*
