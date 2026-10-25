@echo off
rem Builds AwayMode.exe from src\AwayMode.cs with the C# compiler that ships with Windows (.NET Framework 4.x).
cd /d "%~dp0"
"%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ ^
  /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /out:AwayMode.exe src\AwayMode.cs
