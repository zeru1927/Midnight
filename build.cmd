@echo off
rem Builds Midnight.exe with the C# compiler that ships with Windows.
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /platform:x64 /target:winexe /win32icon:Midnight.ico /resource:Midnight.ico,icon /resource:ChakraPetch-BoldItalic.ttf,font /out:Midnight.exe Midnight.cs && echo Built Midnight.exe
pause
