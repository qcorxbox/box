@echo off
setlocal
REM Build Injector.exe (x64 native, no CRT/SDK) to inject MassUnpacker.dll by PID.
set ROOT=%~dp0
call "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
pushd %ROOT%

echo [*] Generating kernel32.lib import library from kernel32.def ...
lib /nologo /def:%ROOT%kernel32.def /machine:x64 /out:%ROOT%kernel32.lib
if errorlevel 1 ( echo [!] lib.exe failed & goto end )

echo [*] Compiling Injector.cpp (x64, no-CRT) ...
cl /nologo /c /O2 /GS- /EHs- /Oi- /utf-8 Injector.cpp
if errorlevel 1 ( echo [!] cl.exe failed & goto end )

echo [*] Linking Injector.exe (no default libs, console) ...
link /nologo /ENTRY:main /SUBSYSTEM:CONSOLE /NODEFAULTLIB /OUT:Injector.exe Injector.obj kernel32.lib
if errorlevel 1 ( echo [!] link.exe failed & goto end )

echo [+] Done: %ROOT%Injector.exe
:end
popd
