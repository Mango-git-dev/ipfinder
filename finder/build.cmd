@echo off
rem Dung trinh bien dich C# co san trong Windows, khong can cai them gi.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /optimize+ /unsafe /platform:x64 /target:winexe /win32manifest:src\app.manifest /out:IPFinder.exe src\*.cs
if errorlevel 1 exit /b 1
echo OK: IPFinder.exe
