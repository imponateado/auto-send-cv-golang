@echo off
rem Duplo clique para subir a API. O trabalho todo fica no iniciar.ps1.
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0iniciar.ps1"
if errorlevel 1 pause
