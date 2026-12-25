@echo off
:: Builds the Darkstar helper with the C# compiler inside Windows. Meant for GitHub's machines, from the root of the
:: patched Ohman checkout, with this folder at darkstar\. Not for darkstar itself: McAfee quarantines fresh programs.
setlocal enabledelayedexpansion
set FW=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319
set REFS=/r:System.Runtime.Serialization.dll /r:System.Management.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xaml.dll /r:"%FW%\WPF\PresentationCore.dll" /r:"%FW%\WPF\WindowsBase.dll"
set SRC=darkstar\src\*.cs
for /f "usebackq delims=" %%f in ("darkstar\files.txt") do set SRC=!SRC! %%f
:: Only the Intel module: PawnIO loads nothing it has not signed, and this laptop needs no other.
set RES=/resource:third_party\PawnIO.Modules\IntelMSR.bin,Ohman.pawnio.IntelMSR.bin
if not exist out mkdir out
"%FW%\csc.exe" /nologo /target:exe /platform:x64 /optimize+ /warn:1 /define:TESTS /out:out\helper-tests.exe /win32manifest:app.demo.manifest %RES% %REFS% %SRC% || exit /b 1
out\helper-tests.exe || exit /b 1
"%FW%\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /warn:1 /out:out\DarkstarHelper.exe /win32manifest:app.manifest %RES% %REFS% %SRC% || exit /b 1
echo Built out\DarkstarHelper.exe
