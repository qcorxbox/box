@echo off
call "C:\Program Files (x86)\Microsoft Visual Studio\18\BuildTools\VC\Auxiliary\Build\vcvars64.bat"
cd /d E:\托盒\GarlicV2-Deobf-main
if not exist build_msvc mkdir build_msvc
cd build_msvc
cmake -G "Visual Studio 17 2022" -A x64 -DCMAKE_CONFIGURATION_TYPES=Release ..
if errorlevel 1 exit /b 1
cmake --build . --config Release --target MinecraftProxy_msvc
if errorlevel 1 exit /b 1
echo BUILD_DONE
dir /b Release\MinecraftProxy_msvc.dll
