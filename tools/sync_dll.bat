@echo off
chcp 65001 >nul
REM 一键同步编译产物到游戏插件目录（需先关闭游戏）
set SRC=C:\Users\Zero\WorkBuddy\2026-11-29-22-58-18\MegaManX-In-Silksong\MegaManXInSilksong\bin\Release\netstandard2.1\MegaManXInSilksong.dll
set DST=F:\steam\steamapps\common\Hollow Knight Silksong\BepInEx\plugins\megamanx-insilksong\MegaManXInSilksong.dll

tasklist /FI "IMAGENAME eq Hollow Knight Silksong.exe" 2>NUL | find /I "Hollow Knight Silksong.exe" >NUL
if %ERRORLEVEL%==0 (
    echo [ERROR] 游戏正在运行，请先退出游戏再运行本脚本。
    pause
    exit /b 1
)

if not exist "%SRC%" (
    echo [ERROR] 编译产物不存在: %SRC%
    echo 请先运行: dotnet build -c Release -p:SkipCopyMod=true
    pause
    exit /b 1
)

copy /Y "%SRC%" "%DST%"
if %ERRORLEVEL%==0 (
    echo [OK] DLL 已同步到游戏目录。现在可以启动游戏了。
) else (
    echo [ERROR] 复制失败，请检查路径与权限。
)
pause
