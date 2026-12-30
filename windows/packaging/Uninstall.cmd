@echo off
rem Runs "Montage.scr /uninstall" from this folder. Opening a .scr through the shell runs
rem "%%1" /S and drops the argument, so PowerShell starts it directly. The path travels in an
rem environment variable so that no character in it is read as part of a command.
setlocal DisableDelayedExpansion
set "MONTAGE_SCR=%~dp0Montage.scr"
if not exist "%MONTAGE_SCR%" goto missing
"%SystemRoot%\System32\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$ErrorActionPreference = 'Stop'; $start = New-Object System.Diagnostics.ProcessStartInfo; $start.FileName = $env:MONTAGE_SCR; $start.Arguments = '/uninstall'; $start.UseShellExecute = $false; $process = [System.Diagnostics.Process]::Start($start); $process.WaitForExit(); exit $process.ExitCode"
if not "%ERRORLEVEL%"=="0" goto failed
exit /b 0

:missing
echo Montage.scr is not in this folder, so nothing was uninstalled.
echo.
echo If you opened this file from inside the zip, close this window, right-click the
echo zip, choose Extract All, and run Uninstall.cmd from the extracted folder.
echo.
pause
exit /b 1

:failed
echo.
echo Uninstallation did not finish. See the message above, or the one Montage showed.
echo Check that you downloaded the zip for your PC: x64 or arm64.
pause
exit /b 1
