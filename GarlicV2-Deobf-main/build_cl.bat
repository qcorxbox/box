@echo off
chcp 65001 >nul
call "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat" >nul 2>&1
cd /d E:\托盒\GarlicV2-Deobf-main
set SRC=E:\托盒\GarlicV2-Deobf-main\native
set INC=/I"%SRC%\include" /I"%SRC%"
set FLAGS=/O2 /EHsc /std:c++17 /DREFLECTIVEDLLINJECTION_CUSTOM_DLLMAIN /DWIN_X64 /DWIN32_LEAN_AND_MEAN /DNOMINMAX /D_CRT_SECURE_NO_WARNINGS %INC%
if not exist build_cl mkdir build_cl

echo [1/2] compiling objects...
cl /c %FLAGS% "%SRC%\ReflectiveLoader.c" /Fo"build_cl\ReflectiveLoader.obj" >nul 2>&1
if errorlevel 1 goto FAIL
for %%f in (loader env random_name classfile class_edit trampolines relay_handler connection_hook world_cache b_server) do (
  cl /c %FLAGS% "%SRC%\%%f.cpp" /Fo"build_cl\%%f.obj" >nul 2>&1
  if errorlevel 1 goto FAIL
)

echo [2/2] linking DLL...
link /DLL /OUT:"build_cl\GarlicProxy.dll" build_cl\ReflectiveLoader.obj build_cl\loader.obj build_cl\env.obj build_cl\random_name.obj build_cl\classfile.obj build_cl\class_edit.obj build_cl\trampolines.obj build_cl\relay_handler.obj build_cl\connection_hook.obj build_cl\world_cache.obj build_cl\b_server.obj psapi.lib ws2_32.lib kernel32.lib user32.lib advapi32.lib >nul 2>&1
if errorlevel 1 goto FAIL

dumpbin /exports "build_cl\GarlicProxy.dll" | findstr /i "ReflectiveLoader" > build_cl\exports.txt
echo BUILD_OK
goto END
:FAIL
echo BUILD_FAIL
:END
