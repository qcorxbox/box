// MassUnpacker.cpp
// ---------------------------------------------------------------------------
// Native x64 DLL that hooks the CLR JIT's `compileMethod` (vtable[0] of the
// ICorJitCompiler returned by clrjit!getJit) and dumps the IL *after* DNGuard
// has decrypted it. DNGuard wraps the real JIT; when it calls what it thinks is
// the real JIT (us), methodInfo->ILCode already points at the DECRYPTED IL.
//
// Built with NO CRT and NO Windows SDK: only GetModuleHandleW/GetProcAddress
// are imported (from kernel32.lib, generated from kernel32.def). Every other
// API is resolved at runtime via GetProcAddress, so this compiles on a machine
// that only has the VS BuildTools + the generated kernel32.lib.
//
// Only vtable[0] of the JIT is touched -> no fragile vtable-index guessing,
// so a wrong runtime version cannot crash MASS (at worst we dump nothing).
//
// Output:  %TEMP%\mass_unpack\<seq>.il        (raw decrypted IL bytes)
//          %TEMP%\mass_unpack\manifest.tsv    (seq <TAB> ilSize <TAB> first32hex)
//          %TEMP%\mass_unpack\unpack.log      (diagnostics)
// Override the directory with env var MASS_UNPACK_DIR.
// ---------------------------------------------------------------------------

// ---- minimal fixed-width types (no <stdint.h> dependency) ----
typedef unsigned char  uint8_t;
typedef unsigned short uint16_t;
typedef unsigned int   uint32_t;
typedef unsigned long long uint64_t;
typedef int            int32_t;
typedef wchar_t        WCHAR;
typedef void*          HANDLE;
typedef void*          HMODULE;
typedef int            BOOL;
typedef unsigned long  DWORD;
typedef long           LONG;
typedef unsigned long  ULONG;
typedef uint64_t       SIZE_T;
typedef LONG           HRESULT;

#define INVALID_HANDLE_VALUE ((HANDLE)(-1))
#define GENERIC_WRITE       0x40000000UL
#define CREATE_ALWAYS       2UL
#define FILE_ATTRIBUTE_NORMAL 0x80UL
#define PAGE_EXECUTE_READWRITE 0x40UL
#define MEM_COMMIT          0x1000UL
#define PAGE_READWRITE      0x04UL
#define WINAPI  /* x64: single calling convention; WINAPI is a no-op */
#define TRUE  1
#define FALSE 0

// Bootstrap imports (resolved from kernel32.lib generated via kernel32.def).
extern "C" HMODULE __stdcall GetModuleHandleW(const WCHAR*);
extern "C" void*    __stdcall GetProcAddress(HMODULE, const char*);

// ---- runtime-resolved API pointers ----
static HANDLE  (WINAPI* g_CreateFileW)(const WCHAR*, DWORD, DWORD, void*, DWORD, DWORD, HANDLE) = 0;
static BOOL    (WINAPI* g_WriteFile)(HANDLE, const void*, DWORD, DWORD*, void*) = 0;
static BOOL    (WINAPI* g_CloseHandle)(HANDLE) = 0;
static BOOL    (WINAPI* g_CreateDirectoryW)(const WCHAR*, void*) = 0;
static DWORD   (WINAPI* g_GetEnvironmentVariableW)(const WCHAR*, WCHAR*, DWORD) = 0;
static BOOL    (WINAPI* g_VirtualProtect)(void*, SIZE_T, DWORD, DWORD*) = 0;
static void    (WINAPI* g_Sleep)(DWORD) = 0;
static LONG    (WINAPI* g_InterlockedIncrement)(LONG volatile*) = 0;
static LONG    (WINAPI* g_InterlockedCompareExchange)(LONG volatile*, LONG, LONG) = 0;
static HANDLE  (WINAPI* g_CreateThread)(void*, SIZE_T, void*, void*, DWORD, DWORD*) = 0;
static DWORD   (WINAPI* g_GetLastError)(void) = 0;

// Hand-written memcpy/memset so /O2 loop-idiom recognition has a symbol to
// link against (no CRT is available under /NODEFAULTLIB). Optimization is
// disabled for these two so the compiler does not turn their own loops back
// into recursive memcpy/memset calls.
#pragma optimize("", off)
extern "C" void* memcpy(void* dst, const void* src, SIZE_T n) {
    uint8_t* d = (uint8_t*)dst; const uint8_t* s = (const uint8_t*)src;
    for (SIZE_T i = 0; i < n; i++) d[i] = s[i];
    return dst;
}
extern "C" void* memset(void* dst, int v, SIZE_T n) {
    uint8_t* d = (uint8_t*)dst; uint8_t c = (uint8_t)v;
    for (SIZE_T i = 0; i < n; i++) d[i] = c;
    return dst;
}
#pragma optimize("", on)

// ---- state ----
static WCHAR    g_outDir[600];
static HANDLE   g_hManifest = INVALID_HANDLE_VALUE;
static HANDLE   g_hLog      = INVALID_HANDLE_VALUE;
static LONG     g_seq       = 0;
static LONG     g_lock      = 0;
static volatile int g_installed = 0;

// compileMethod signature (x64: single calling convention, so plain C pointer works)
typedef int32_t (*CompileMethodFn)(void* comp, void* info, uint32_t flags,
                                   uint8_t** nativeEntry, uint32_t* nativeSizeOfCode);
static CompileMethodFn g_origCompile = 0;

// ---------------------------------------------------------------------------
// tiny string helpers (no CRT)
// ---------------------------------------------------------------------------
static int u32todec(uint32_t v, WCHAR* buf) {
    if (v == 0) { buf[0] = '0'; return 1; }
    WCHAR tmp[12]; int n = 0;
    while (v) { tmp[n++] = (WCHAR)('0' + (v % 10)); v /= 10; }
    for (int i = 0; i < n; i++) buf[i] = tmp[n - 1 - i];
    return n;
}
static int u8tohex(uint8_t b, WCHAR* buf) {
    static const WCHAR h[] = L"0123456789abcdef";
    buf[0] = h[b >> 4]; buf[1] = h[b & 0xF]; return 2;
}

// minimal wcslen (avoid name clash with any imported one)
static SIZE_T wcslen_impl(const WCHAR* s);

static void LogW(const WCHAR* msg) {
    if (g_hLog == INVALID_HANDLE_VALUE) return;
    DWORD wr; g_WriteFile(g_hLog, msg, (DWORD)(wcslen_impl(msg) * 2), &wr, 0);
}
static SIZE_T wcslen_impl(const WCHAR* s) { SIZE_T n = 0; while (s[n]) n++; return n; }

// ---------------------------------------------------------------------------
// Resolve all kernel32 APIs we use (besides the two bootstrap imports).
// ---------------------------------------------------------------------------
static void ResolveApis() {
    HMODULE k = GetModuleHandleW(L"kernel32");
    // macros to keep it readable
    #define R(name, sym) g_##name = (decltype(g_##name))GetProcAddress(k, sym)
    R(CreateFileW, "CreateFileW");
    R(WriteFile, "WriteFile");
    R(CloseHandle, "CloseHandle");
    R(CreateDirectoryW, "CreateDirectoryW");
    R(GetEnvironmentVariableW, "GetEnvironmentVariableW");
    R(VirtualProtect, "VirtualProtect");
    R(Sleep, "Sleep");
    R(InterlockedIncrement, "InterlockedIncrement");
    R(InterlockedCompareExchange, "InterlockedCompareExchange");
    R(CreateThread, "CreateThread");
    R(GetLastError, "GetLastError");
    #undef R
}

// ---------------------------------------------------------------------------
// Spinlock helpers
// ---------------------------------------------------------------------------
static void Lock()   { while (g_InterlockedCompareExchange(&g_lock, 1, 0) != 0) g_Sleep(0); }
static void Unlock() { g_InterlockedCompareExchange(&g_lock, 0, 1); }

// ---------------------------------------------------------------------------
// Dump one method's decrypted IL to <outDir>/<seq>.il and append a manifest row.
// ---------------------------------------------------------------------------
static void DumpIL(const uint8_t* il, uint32_t ilSize) {
    LONG s = g_InterlockedIncrement(&g_seq);

    // build full path: outDir + L"\\" + dec(s) + L".il"
    WCHAR path[700];
    SIZE_T base = wcslen_impl(g_outDir);
    for (SIZE_T i = 0; i < base && i < 600; i++) path[i] = g_outDir[i];
    if (base > 0 && path[base - 1] != L'\\') path[base++] = L'\\';
    int dl = u32todec((uint32_t)s, path + base); base += dl;
    const WCHAR suf[] = L".il";
    for (int i = 0; suf[i]; i++) path[base + i] = suf[i];
    path[base + 4] = 0;

    HANDLE h = g_CreateFileW(path, GENERIC_WRITE, 0, 0, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, 0);
    if (h != INVALID_HANDLE_VALUE) {
        DWORD wr = 0;
        g_WriteFile(h, il, ilSize, &wr, 0);
        g_CloseHandle(h);
    }

    // manifest: seq <TAB> ilSize <TAB> first32hex <NL>
    WCHAR line[200];
    int p = 0;
    p += u32todec((uint32_t)s, line + p); line[p++] = L'\t';
    p += u32todec(ilSize, line + p);       line[p++] = L'\t';
    uint32_t n = ilSize < 32 ? ilSize : 32;
    for (uint32_t i = 0; i < n; i++) p += u8tohex(il[i], line + p);
    line[p++] = L'\n';

    Lock();
    if (g_hManifest != INVALID_HANDLE_VALUE) {
        DWORD wr = 0;
        g_WriteFile(g_hManifest, line, (DWORD)(p * 2), &wr, 0);
    }
    Unlock();
}

// ---------------------------------------------------------------------------
// compileMethod trampoline. Called by DNGuard with already-decrypted IL.
// ---------------------------------------------------------------------------
static int32_t Trampoline(void* comp, void* info, uint32_t flags,
                          uint8_t** nativeEntry, uint32_t* nativeSizeOfCode) {
    if (info) {
        // CORINFO_METHOD_INFO (x64): ftn@0, scope@8, ILCode@16 (ptr), ILCodeSize@24 (uint32)
        uint8_t* il     = *(uint8_t**)((uint8_t*)info + 16);
        uint32_t ilSize = *(uint32_t*)((uint8_t*)info + 24);
        if (il && ilSize > 0 && ilSize < 0x1000000) {
            DumpIL(il, ilSize);
        }
    }
    return g_origCompile(comp, info, flags, nativeEntry, nativeSizeOfCode);
}

// ---------------------------------------------------------------------------
// Worker: wait for clrjit.dll + getJit, then patch vtable[0].
// ---------------------------------------------------------------------------
static void Worker(void*) {
    for (int i = 0; i < 6000; i++) {        // up to ~5 min of polling
        HMODULE clrjit = GetModuleHandleW(L"clrjit");
        if (!clrjit) { g_Sleep(50); continue; }

        void* getJit = GetProcAddress(clrjit, "getJit");
        if (!getJit) { g_Sleep(50); continue; }

        // getJit() returns ICorJitCompiler* (call it with no args)
        typedef void* (*GetJitFn)(void);
        void* jit = ((GetJitFn)getJit)();

        if (jit) {
            void** vtable = *(void***)jit;          // vtable pointer
            void* orig = vtable[0];                  // compileMethod
            if (orig && orig != (void*)Trampoline) {
                DWORD old = 0;
                g_VirtualProtect(vtable, sizeof(void*) * 2, PAGE_EXECUTE_READWRITE, &old);
                g_origCompile = (CompileMethodFn)orig;
                vtable[0] = (void*)Trampoline;
                g_VirtualProtect(vtable, sizeof(void*) * 2, old, &old);
                g_installed = 1;
                LogW(L"[MassUnpacker] compileMethod hooked OK\n");
                return;
            }
            if (orig == (void*)Trampoline) { LogW(L"[MassUnpacker] already hooked\n"); return; }
        }
        g_Sleep(50);
    }
    LogW(L"[MassUnpacker] clrjit/getJit not found within timeout\n");
}

// ---------------------------------------------------------------------------
// Setup output dir + log handles, then start worker thread.
// ---------------------------------------------------------------------------
static void Startup() {
    ResolveApis();

    // output dir
    DWORD len = g_GetEnvironmentVariableW(L"MASS_UNPACK_DIR", g_outDir, 600);
    if (len == 0 || len >= 600) {
        DWORD tlen = g_GetEnvironmentVariableW(L"TEMP", g_outDir, 600);
        if (tlen == 0 || tlen >= 600) {
            const WCHAR fb[] = L"C:\\mass_unpack";
            for (int i = 0; fb[i]; i++) g_outDir[i] = fb[i];
            g_outDir[wcslen_impl(fb)] = 0;
        }
        SIZE_T bl = wcslen_impl(g_outDir);
        if (bl > 0 && g_outDir[bl - 1] != L'\\') g_outDir[bl++] = L'\\';
        const WCHAR sub[] = L"mass_unpack";
        for (int i = 0; sub[i]; i++) g_outDir[bl + i] = sub[i];
        g_outDir[bl + wcslen_impl(sub)] = 0;
    }

    g_CreateDirectoryW(g_outDir, 0);

    WCHAR logPath[700];
    SIZE_T base = wcslen_impl(g_outDir);
    for (SIZE_T i = 0; i < base; i++) logPath[i] = g_outDir[i];
    const WCHAR lp[] = L"unpack.log";
    for (int i = 0; lp[i]; i++) logPath[base + i] = lp[i];
    logPath[base + wcslen_impl(lp)] = 0;
    g_hLog = g_CreateFileW(logPath, GENERIC_WRITE, 0, 0, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, 0);

    WCHAR manPath[700];
    for (SIZE_T i = 0; i < base; i++) manPath[i] = g_outDir[i];
    const WCHAR mp[] = L"manifest.tsv";
    for (int i = 0; mp[i]; i++) manPath[base + i] = mp[i];
    manPath[base + wcslen_impl(mp)] = 0;
    g_hManifest = g_CreateFileW(manPath, GENERIC_WRITE, 0, 0, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, 0);

    LogW(L"[MassUnpacker] attached; outDir=");
    LogW(g_outDir);
    LogW(L"\n");

    DWORD tid = 0;
    g_CreateThread(0, 0, (void*)Worker, 0, 0, &tid);
}

// ---------------------------------------------------------------------------
// DLL entry.
// ---------------------------------------------------------------------------
extern "C" BOOL __stdcall DllMain(HANDLE hinst, DWORD reason, void* reserved) {
    (void)hinst; (void)reserved;
    if (reason == 1 /*DLL_PROCESS_ATTACH*/) {
        Startup();
    }
    return TRUE;
}
