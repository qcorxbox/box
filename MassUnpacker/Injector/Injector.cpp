// Injector.cpp
// ---------------------------------------------------------------------------
// Minimal x64 native EXE (no CRT, no SDK) that injects MassUnpacker.dll into a
// running process by PID:
//
//     Injector.exe <PID> [path\to\MassUnpacker.dll]
//
// Launch MASS (Mass.WinUI.exe) first, note its PID (Task Manager / tasklist),
// then run this. The hook patches clrjit's compileMethod from inside MASS and
// writes decrypted IL to %TEMP%\mass_unpack.
// ---------------------------------------------------------------------------

typedef unsigned char  uint8_t;
typedef unsigned short uint16_t;
typedef unsigned int   uint32_t;
typedef unsigned long long uint64_t;
typedef wchar_t        WCHAR;
typedef void*          HANDLE;
typedef void*          HMODULE;
typedef int            BOOL;
typedef unsigned long  DWORD;
typedef unsigned long long SIZE_T;
typedef long           LONG;

#define INVALID_HANDLE_VALUE ((HANDLE)(-1))
#define PROCESS_ALL_ACCESS   0x1F0FFFUL
#define MEM_COMMIT           0x1000UL
#define PAGE_READWRITE       0x04UL
#define INFINITE             0xFFFFFFFFUL
#define STD_OUTPUT_HANDLE    ((DWORD)-11)
#define ATTACH_PARENT_PROCESS ((DWORD)-1)
#define WINAPI  /* x64: single calling convention; WINAPI is a no-op */
#define TRUE  1
#define FALSE 0

extern "C" HMODULE __stdcall GetModuleHandleW(const WCHAR*);
extern "C" void*    __stdcall GetProcAddress(HMODULE, const char*);

static HANDLE  (WINAPI* g_OpenProcess)(DWORD, BOOL, DWORD) = 0;
static void*   (WINAPI* g_VirtualAllocEx)(HANDLE, void*, SIZE_T, DWORD, DWORD) = 0;
static BOOL    (WINAPI* g_WriteProcessMemory)(HANDLE, void*, const void*, SIZE_T, SIZE_T*) = 0;
static HANDLE  (WINAPI* g_CreateRemoteThread)(HANDLE, void*, SIZE_T, void*, void*, DWORD, DWORD*) = 0;
static DWORD   (WINAPI* g_WaitForSingleObject)(HANDLE, DWORD) = 0;
static BOOL    (WINAPI* g_VirtualFreeEx)(HANDLE, void*, SIZE_T, DWORD) = 0;
static BOOL    (WINAPI* g_CloseHandle)(HANDLE) = 0;
static DWORD   (WINAPI* g_GetLastError)(void) = 0;
static DWORD   (WINAPI* g_GetModuleFileNameW)(HMODULE, WCHAR*, DWORD) = 0;
static WCHAR*  (WINAPI* g_GetCommandLineW)(void) = 0;
static BOOL    (WINAPI* g_AttachConsole)(DWORD) = 0;
static HANDLE  (WINAPI* g_GetStdHandle)(DWORD) = 0;

static SIZE_T wcslen_w(const WCHAR* s) { SIZE_T n = 0; while (s[n]) n++; return n; }

// WriteFile resolved from kernel32 at runtime.
static BOOL (WINAPI* g_WriteFileC)(HANDLE, const void*, DWORD, DWORD*, void*) = 0;
static void Print(const WCHAR* msg) {
    HANDLE h = g_GetStdHandle(STD_OUTPUT_HANDLE);
    if (h == INVALID_HANDLE_VALUE || h == 0) return;
    DWORD wr = 0;
    g_WriteFileC(h, msg, (DWORD)(wcslen_w(msg) * 2), &wr, 0);
}

static void Resolve() {
    HMODULE k = GetModuleHandleW(L"kernel32");
    #define R(n, s) g_##n = (decltype(g_##n))GetProcAddress(k, s)
    R(OpenProcess, "OpenProcess");
    R(VirtualAllocEx, "VirtualAllocEx");
    R(WriteProcessMemory, "WriteProcessMemory");
    R(CreateRemoteThread, "CreateRemoteThread");
    R(WaitForSingleObject, "WaitForSingleObject");
    R(VirtualFreeEx, "VirtualFreeEx");
    R(CloseHandle, "CloseHandle");
    R(GetLastError, "GetLastError");
    R(GetModuleFileNameW, "GetModuleFileNameW");
    R(GetCommandLineW, "GetCommandLineW");
    R(AttachConsole, "AttachConsole");
    R(GetStdHandle, "GetStdHandle");
    R(WriteFileC, "WriteFile");
    #undef R
}

static WCHAR g_msg[256];
static const WCHAR* Cat(const WCHAR* a, const WCHAR* b) {
    SIZE_T i = 0, j = 0;
    while (a[i]) g_msg[i] = a[i], i++;
    while (b[j]) g_msg[i++] = b[j++];
    g_msg[i] = 0;
    return g_msg;
}

static int main() {
    g_AttachConsole(ATTACH_PARENT_PROCESS);
    Resolve();

    WCHAR* cl = g_GetCommandLineW();
    // skip injector's own first token
    int i = 0; while (cl[i] && cl[i] != ' ') i++;
    while (cl[i] == ' ') i++;
    WCHAR* t1 = cl + i;
    while (cl[i] && cl[i] != ' ') i++;
    if (cl[i]) cl[i++] = 0;
    while (cl[i] == ' ') i++;
    WCHAR* t2 = cl + i;

    if (t1[0] == 0) {
        Print(L"Usage: Injector.exe <PID> [path\\MassUnpacker.dll]\n");
        Print(L"  Launch Mass.WinUI.exe, get its PID, then inject.\n");
        return 1;
    }

    // parse PID (all digits)
    DWORD pid = 0; BOOL digits = TRUE;
    for (int k = 0; t1[k]; k++) { if (t1[k] < '0' || t1[k] > '9') digits = FALSE; }
    if (!digits) { Print(L"First argument must be a numeric PID.\n"); return 1; }
    for (int k = 0; t1[k]; k++) pid = pid * 10 + (t1[k] - '0');

    // dll path: explicit or default to injector-dir\MassUnpacker.dll
    WCHAR dllPath[700];
    if (t2[0]) {
        for (int k = 0; t2[k] && k < 699; k++) dllPath[k] = t2[k];
        dllPath[wcslen_w(t2)] = 0;
    } else {
        g_GetModuleFileNameW(0, dllPath, 700);
        SIZE_T e = wcslen_w(dllPath);
        while (e > 0 && dllPath[e - 1] != L'\\') e--;
        const WCHAR d[] = L"MassUnpacker.dll";
        for (int k = 0; d[k]; k++) dllPath[e + k] = d[k];
        dllPath[e + wcslen_w(d)] = 0;
    }

    Print(Cat(L"[Injector] target PID=" , t1));
    Print(L"  dll=");
    Print(dllPath);
    Print(L"\n");

    HANDLE hProc = g_OpenProcess(PROCESS_ALL_ACCESS, FALSE, pid);
    if (hProc == INVALID_HANDLE_VALUE || hProc == 0) {
        Print(Cat(L"[Injector] OpenProcess failed, err=", 0));
        Print(L"\n");
        return 2;
    }

    SIZE_T bytes = (wcslen_w(dllPath) + 1) * 2;
    void* remote = g_VirtualAllocEx(hProc, 0, bytes, MEM_COMMIT, PAGE_READWRITE);
    if (!remote) { Print(L"[Injector] VirtualAllocEx failed\n"); g_CloseHandle(hProc); return 3; }

    SIZE_T written = 0;
    if (!g_WriteProcessMemory(hProc, remote, dllPath, bytes, &written)) {
        Print(L"[Injector] WriteProcessMemory failed\n"); g_CloseHandle(hProc); return 4;
    }

    void* loadLib = GetProcAddress(GetModuleHandleW(L"kernel32"), "LoadLibraryW");
    DWORD tid = 0;
    HANDLE hThread = g_CreateRemoteThread(hProc, 0, 0, (void*)loadLib, remote, 0, &tid);
    if (!hThread) { Print(L"[Injector] CreateRemoteThread failed\n"); g_CloseHandle(hProc); return 5; }

    g_WaitForSingleObject(hThread, INFINITE);
    g_CloseHandle(hThread);
    g_VirtualFreeEx(hProc, remote, 0, MEM_COMMIT);
    g_CloseHandle(hProc);

    Print(L"[Injector] injected. MassUnpacker is now hooking clrjit inside the target.\n");
    Print(L"[Injector] Use MASS (trigger launch/shadow-client flows), then collect %TEMP%\\mass_unpack.\n");
    return 0;
}
