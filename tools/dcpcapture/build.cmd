@echo off
rem Builds the 32-bit capture DLL and injector (the official GoXLR App is 32-bit).
setlocal
for /f "usebackq delims=" %%i in (`"%ProgramFiles(x86)%\Microsoft Visual Studio\Installer\vswhere.exe" -latest -products * -property installationPath`) do set VS=%%i
call "%VS%\VC\Auxiliary\Build\vcvars32.bat" >nul || exit /b 1
cd /d "%~dp0"
if not exist bin mkdir bin
cl /nologo /D_CRT_SECURE_NO_WARNINGS /O2 /W4 /WX /LD /MT dcpcapture.c /Fe:bin\dcpcapture.dll /Fo:bin\ kernel32.lib || exit /b 1
cl /nologo /D_CRT_SECURE_NO_WARNINGS /O2 /W4 /WX /MT inject.c /Fe:bin\inject.exe /Fo:bin\ kernel32.lib || exit /b 1
echo built
