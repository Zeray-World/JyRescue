@echo off
chcp 936 >nul 2>&1
setlocal enabledelayedexpansion
title 构建 JyRescue

REM ============================================================
REM  用 Windows 自带的 .NET Framework 编译器构建, 不依赖 VS
REM  Win7/Win10 都自带 Framework 目录下的 csc.exe
REM ============================================================

set "ROOT=%~dp0"
cd /d "%ROOT%"

REM ---- 找 csc.exe: 优先 v3.5(目标运行时 2.0), 退到 v4.0 ----
set "CSC="
for %%V in (v3.5 v4.0.30319) do (
    if exist "%SystemRoot%\Microsoft.NET\Framework\%%V\csc.exe" (
        set "CSC=%SystemRoot%\Microsoft.NET\Framework\%%V\csc.exe"
        set "CV=%%V"
        goto :found
    )
)
:found
if "%CSC%"=="" (
    echo [错误] 没找到 csc.exe。请确认已安装 .NET Framework。
    pause
    exit /b 1
)
echo [信息] 编译器: %CSC%  ^(%CV%^)

if not exist "bin" mkdir "bin"

REM ---- 生成图标(从 explorer.exe 提取, 不存在则跳过) ----
if not exist "app.ico" (
    echo [信息] app.ico 缺失, 将以内置图标构建
    set "ICONOPT="
) else (
    set "ICONOPT=/win32icon:"%ROOT%app.ico""
)

REM ---- 生成响应文件 ----
set "RSP=%ROOT%build.rsp"
> "%RSP%" echo /nologo
>>"%RSP%" echo /target:winexe
>>"%RSP%" echo /platform:x86
>>"%RSP%" echo /optimize+
>>"%RSP%" echo /warn:4
>>"%RSP%" echo /out:"%ROOT%bin\JyRescue.exe"
if defined ICONOPT >>"%RSP%" echo %ICONOPT%
>>"%RSP%" echo /win32manifest:"%ROOT%src\app.manifest"
>>"%RSP%" echo /reference:System.dll
>>"%RSP%" echo /reference:System.Drawing.dll
>>"%RSP%" echo /reference:System.Windows.Forms.dll
for %%F in ("%ROOT%src\*.cs") do >>"%RSP%" echo "%%~fF"

echo [信息] 编译中...
"%CSC%" "@%RSP%"
if errorlevel 1 (
    echo.
    echo [失败] 编译出错, 见上方信息。
    pause
    exit /b 1
)

echo.
echo [成功] 产物: %ROOT%bin\JyRescue.exe
for %%F in ("%ROOT%bin\JyRescue.exe") do echo         大小: %%~zF 字节
echo.
echo 用法: 双击 bin\JyRescue.exe, 首次会弹 UAC 请求管理员权限。
pause
