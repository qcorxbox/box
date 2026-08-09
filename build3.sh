#!/bin/bash
DOTNET="C:/Users/ASUS/.workbuddy/dn10/dotnet.exe"
LOG="/e/托盒/b3.log"
cd /e/托盒
: > "$LOG"
echo "=== build3 started $(date +%H:%M:%S) ===" >> "$LOG"

for proj in "Nirvana.Common/Nirvana.Common.csproj" "Nirvana.Public/Nirvana.Public.csproj" "Fantnel/Fantnel.csproj"; do
  i=1
  while [ $i -le 40 ]; do
    echo "[$proj] attempt $i" >> "$LOG"
    OUT=$("$DOTNET" build "$proj" -c Release --disable-build-servers -p:DebugType=none -p:DebugSymbols=false -m:1 2>&1)
    if echo "$OUT" | grep -qE "Build succeeded|生成成功"; then
      echo "[$proj] SUCCEEDED on attempt $i" >> "$LOG"
      break
    fi
    echo "  build failed; running dotnet clean to clear locked obj/bin" >> "$LOG"
    "$DOTNET" clean "$proj" -c Release --disable-build-servers >> "$LOG" 2>&1
    echo "  clean done" >> "$LOG"
    i=$((i+1))
  done
done
echo "=== DONE $(date +%H:%M:%S) ===" >> "$LOG"
