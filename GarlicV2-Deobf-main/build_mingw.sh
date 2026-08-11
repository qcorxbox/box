#!/bin/bash
# 必须在仓库根目录用相对路径编译（MinGW gcc 对绝对中文路径参数解析会失败）
cd "$(dirname "$0")" || exit 1
GCC=/d/msys64/ucrt64/bin/gcc.exe
GPP=/d/msys64/ucrt64/bin/g++.exe
OUT=build_mingw
mkdir -p "$OUT"
INC="-Inative/include -Inative"
DEF="-DWIN_X64 -DREFLECTIVEDLLINJECTION_CUSTOM_DLLMAIN -DWIN32_LEAN_AND_MEAN -DNOMINMAX -D_CRT_SECURE_NO_WARNINGS"
BASE="-O2 -fno-stack-protector $DEF $INC"

echo "[CC] ReflectiveLoader.c"
"$GCC" -c $BASE native/ReflectiveLoader.c -o "$OUT/ReflectiveLoader.o" || { echo BUILD_FAIL; exit 1; }

for f in loader env random_name classfile class_edit trampolines relay_handler connection_hook world_cache b_server; do
  echo "[CXX] $f.cpp"
  "$GPP" -c -std=c++17 $BASE "native/$f.cpp" -o "$OUT/$f.o" || { echo BUILD_FAIL; exit 1; }
done

echo "[LD] GarlicProxy.dll"
"$GPP" -shared -static-libgcc -static-libstdc++ \
  "$OUT/ReflectiveLoader.o" "$OUT/loader.o" "$OUT/env.o" "$OUT/random_name.o" \
  "$OUT/classfile.o" "$OUT/class_edit.o" "$OUT/trampolines.o" "$OUT/relay_handler.o" \
  "$OUT/connection_hook.o" "$OUT/world_cache.o" "$OUT/b_server.o" \
  -lpsapi -lws2_32 -lkernel32 -luser32 -ladvapi32 \
  -o "$OUT/GarlicProxy.dll" || { echo BUILD_FAIL; exit 1; }

echo BUILD_OK
ls -la "$OUT/GarlicProxy.dll"
