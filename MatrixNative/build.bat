@echo off
setlocal
REM Build QBoxHook.dll (x64 native Hook DLL for Q盒 Matrix injection).
REM No Windows SDK required: kernel32.lib is generated from kernel32.def via lib.exe.
set ROOT=%~dp0
call "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
pushd %ROOT%

echo [*] Generating kernel32.lib import library from kernel32.def ...
lib /nologo /def:%ROOT%kernel32.def /machine:x64 /out:%ROOT%kernel32.lib
if errorlevel 1 (
  echo [!] lib.exe failed to generate kernel32.lib
  goto end
)

echo [*] Compiling QBoxHook.cpp (x64, no-CRT) ...
cl /nologo /c /O2 /GS- /EHs- /Oi- /utf-8 QBoxHook.cpp
if errorlevel 1 (
  echo [!] cl.exe failed
  goto end
)

echo [*] Linking QBoxHook.dll (no default libs, DllMain entry) ...
link /nologo /DLL /ENTRY:DllMain /NODEFAULTLIB /OUT:QBoxHook.dll QBoxHook.obj kernel32.lib
if errorlevel 1 (
  echo [!] link.exe failed
  goto end
)

echo [+] Done: %ROOT%QBoxHook.dll
:end
popd
