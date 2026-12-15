@echo off
rem Copyright (c) 2026 Intel Corporation
rem SPDX-License-Identifier: MIT
setlocal

set CONFIG=Debug
if /i "%~1"=="/r" (
  set CONFIG=Release
) else if not "%~1"=="" (
  echo Usage: build.bat [/r]
  echo   /r  Release build. The default is Debug.
  exit /b 1
)

dotnet build "%~dp0WslDiskCompactor.sln" -c %CONFIG% -nologo -v:m
if errorlevel 1 exit /b %errorlevel%

echo.
echo Built %~dp0src\WslDiskCompactor\bin\%CONFIG%\net481\WslDiskCompactor.exe
exit /b 0
