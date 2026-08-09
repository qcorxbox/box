// QBoxHook.cpp — x64 native Hook DLL for Q盒 Matrix injection.
// Pure kernel32, no CRT, no Windows SDK. Hosts \\.\pipe\QBoxMatrix and:
//   1) chat injection  -> SendInput drives the game window (T, type, Enter)
//   2) HWID spoof      -> IAT hooks on GetVolumeInformationW/GetComputerNameW/GetUserNameW
//   3) SAuth passthrough -> parse %LOCALAPPDATA%/QBox/matrix/session.cookie
//
// NOTE: the client-specific "Native protocol" payload (real in-game command APIs,
// HeypixelController/ShadowJavaRpc equivalents) lives behind DNGuard+Themida in MSS
// and is NOT generically implementable here. This DLL provides the verified
// transport + identity-spoof scaffolding; fill ApplySauthToClient() with the
// target-client-specific injection when you have its class/method signatures.

#ifndef _WIN64
#error "QBoxHook must be built as x64"
#endif

#define WINAPI
#define CALLBACK
#define APIENTRY

// ---- hand-declared Win32 types (no SDK) ----
typedef int                 BOOL;
typedef unsigned char      BYTE;
typedef unsigned short     WORD;
typedef unsigned long       DWORD;
typedef unsigned int        UINT;
typedef long                LONG;
typedef unsigned long long  ULONG_PTR;
typedef unsigned long long  ULONGLONG;
typedef ULONG_PTR           SIZE_T;
typedef void*               HANDLE;
typedef void*               HMODULE;
typedef HANDLE              HINSTANCE;
typedef void*               HWND;
typedef void*               PVOID;
typedef void*               LPVOID;
typedef wchar_t*            LPWSTR;
typedef const wchar_t*      LPCWSTR;
typedef char*               LPSTR;
typedef const char*         LPCSTR;
typedef BYTE*               LPBYTE;
typedef DWORD*              LPDWORD;
typedef const void*         LPCVOID;
typedef DWORD               ULONG;
typedef __int64             INT_PTR;
typedef unsigned __int64    UINT_PTR;
typedef __int64             LONGLONG;
typedef ULONG_PTR           LPARAM;
typedef union _LI { struct { DWORD LowPart; LONG HighPart; } u; LONGLONG QuadPart; } LARGE_INTEGER, *PLARGE_INTEGER;
typedef DWORD (WINAPI *LPTHREAD_START_ROUTINE)(LPVOID);

#define TRUE  1
#define FALSE 0
#define NULL  0
#define INVALID_HANDLE_VALUE ((HANDLE)(ULONG_PTR)-1)

// constants
#define ERROR_FILE_NOT_FOUND 2
#define PAGE_READWRITE       0x04
#define FILE_SHARE_READ      0x00000001
#define OPEN_EXISTING        3
#define OPEN_ALWAYS          4
#define GENERIC_READ         0x80000000
#define GENERIC_WRITE        0x40000000
#define PIPE_ACCESS_INBOUND  0x00000001
#define PIPE_TYPE_BYTE       0x00000000
#define PIPE_READMODE_BYTE   0x00000000
#define PIPE_WAIT            0x00000000
#define PIPE_UNLIMITED_INSTANCES 255
#define INPUT_KEYBOARD       1
#define KEYEVENTF_KEYUP      0x0002
#define KEYEVENTF_UNICODE    0x0004
#define VK_RETURN            0x0D

// ---- function pointer typedefs ----
typedef HANDLE (WINAPI *fnCreateNamedPipeW)(LPCWSTR, DWORD, DWORD, DWORD, DWORD, DWORD, DWORD, LPVOID);
typedef BOOL  (WINAPI *fnConnectNamedPipe)(HANDLE, LPVOID);
typedef BOOL  (WINAPI *fnDisconnectNamedPipe)(HANDLE);
typedef BOOL  (WINAPI *fnReadFile)(HANDLE, LPVOID, DWORD, LPDWORD, LPVOID);
typedef BOOL  (WINAPI *fnWriteFile)(HANDLE, LPCVOID, DWORD, LPDWORD, LPVOID);
typedef HANDLE(WINAPI *fnCreateThread)(LPVOID, SIZE_T, LPTHREAD_START_ROUTINE, LPVOID, DWORD, LPDWORD);
typedef BOOL  (WINAPI *fnCloseHandle)(HANDLE);
typedef void  (WINAPI *fnSleep)(DWORD);
typedef void  (WINAPI *fnOutputDebugStringW)(LPCWSTR);
typedef DWORD (WINAPI *fnGetEnvironmentVariableW)(LPCWSTR, LPWSTR, DWORD);
typedef BOOL  (WINAPI *fnCreateDirectoryW)(LPCWSTR, LPVOID);
typedef HANDLE(WINAPI *fnCreateFileW)(LPCWSTR, DWORD, DWORD, LPVOID, DWORD, DWORD, HANDLE);
typedef DWORD (WINAPI *fnGetFileAttributesW)(LPCWSTR);
typedef DWORD (WINAPI *fnGetLastError)(void);
typedef DWORD (WINAPI *fnGetCurrentProcessId)(void);
typedef HMODULE(WINAPI *fnGetModuleHandleW)(LPCWSTR);
typedef LPVOID(WINAPI *fnGetProcAddress)(HMODULE, LPCSTR);
typedef BOOL  (WINAPI *fnVirtualProtect)(LPVOID, SIZE_T, DWORD, LPDWORD);
typedef BOOL  (WINAPI *fnGetVolumeInformationW)(LPCWSTR, LPWSTR, DWORD, LPDWORD, LPDWORD, LPDWORD, LPCWSTR, DWORD);
typedef BOOL  (WINAPI *fnGetComputerNameW)(LPWSTR, LPDWORD);
typedef BOOL  (WINAPI *fnGetUserNameW)(LPWSTR, LPDWORD);
typedef LPVOID (WINAPI *fnHeapAlloc)(HANDLE, DWORD, SIZE_T);
typedef BOOL  (WINAPI *fnHeapFree)(HANDLE, DWORD, LPVOID);
typedef HANDLE(WINAPI *fnGetProcessHeap)(void);
typedef BOOL  (WINAPI *fnGetFileSizeEx)(HANDLE, LARGE_INTEGER*);
typedef BOOL  (WINAPI *fnSetFilePointerEx)(HANDLE, LARGE_INTEGER, LARGE_INTEGER*, DWORD);

// user32 / dynamic
typedef BOOL  (WINAPI *WNDENUMPROC)(HWND, LPARAM);
typedef BOOL  (WINAPI *fnEnumWindows)(WNDENUMPROC, LPARAM);
typedef DWORD (WINAPI *fnGetWindowThreadProcessId)(HWND, LPDWORD);
typedef BOOL  (WINAPI *fnSetForegroundWindow)(HWND);
typedef HWND  (WINAPI *fnGetForegroundWindow)(void);
typedef DWORD (WINAPI *fnGetCurrentThreadId)(void);
typedef BOOL  (WINAPI *fnAttachThreadInput)(DWORD, DWORD, BOOL);
typedef int   (WINAPI *fnGetWindowTextW)(HWND, LPWSTR, int);
typedef BOOL  (WINAPI *fnIsWindowVisible)(HWND);
typedef UINT  (WINAPI *fnSendInput)(UINT, LPVOID, int);

typedef struct { WORD wVk; WORD wScan; DWORD dwFlags; DWORD time; ULONG_PTR dwExtraInfo; } KEYBDINPUT;
typedef struct { DWORD type; KEYBDINPUT ki; BYTE pad[12]; } MYINPUT; // sizeof == 40 on x64

// CRT substitutes (declared for compiler-emitted calls)
extern "C" void* __cdecl memcpy(void* d, const void* s, SIZE_T n);
extern "C" void* __cdecl memset(void* d, int v, SIZE_T n);
extern "C" void __chkstk(void);

// tiny varargs (x64 Microsoft ABI: home space is contiguous from &first_param)
typedef char* va_list_;
#define va_start_(ap, fmt) (ap = (char*)(&fmt) + 8)
#define va_arg_(ap, t)     (*(t*)((ap += 8) - 8))
#define va_arg_w_(ap)      (*(LPCWSTR*)((ap += 8) - 8))

// forward decls
static void* my_memchr(const void* s, int c, SIZE_T n);
static char* my_strstr(const char* h, const char* n);
static int   my_stricmp_n(LPCSTR a, LPCSTR b, SIZE_T n);

// direct kernel32 imports (bootstrap; resolved by the linker from kernel32.lib)
extern "C" HMODULE __stdcall GetModuleHandleW(LPCWSTR);
extern "C" LPVOID  __stdcall GetProcAddress(HMODULE, LPCSTR);

// ---- resolved API pointers ----
static fnCreateNamedPipeW     g_CreateNamedPipeW     = NULL;
static fnConnectNamedPipe     g_ConnectNamedPipe     = NULL;
static fnDisconnectNamedPipe  g_DisconnectNamedPipe  = NULL;
static fnReadFile             g_ReadFile             = NULL;
static fnWriteFile            g_WriteFile            = NULL;
static fnCreateThread         g_CreateThread         = NULL;
static fnCloseHandle          g_CloseHandle          = NULL;
static fnSleep                g_Sleep                = NULL;
static fnOutputDebugStringW   g_OutputDebugStringW   = NULL;
static fnGetEnvironmentVariableW g_GetEnvironmentVariableW = NULL;
static fnCreateDirectoryW     g_CreateDirectoryW     = NULL;
static fnCreateFileW          g_CreateFileW          = NULL;
static fnGetFileAttributesW   g_GetFileAttributesW   = NULL;
static fnGetLastError         g_GetLastError         = NULL;
static fnGetCurrentProcessId  g_GetCurrentProcessId  = NULL;
static fnGetModuleHandleW     g_GetModuleHandleW     = NULL;
static fnGetProcAddress       g_GetProcAddress       = NULL;
static fnVirtualProtect       g_VirtualProtect       = NULL;
static fnGetVolumeInformationW g_GetVolumeInformationW = NULL;
static fnGetComputerNameW     g_GetComputerNameW     = NULL;
static fnGetUserNameW         g_GetUserNameW         = NULL;
static fnHeapAlloc            g_HeapAlloc            = NULL;
static fnHeapFree             g_HeapFree             = NULL;
static fnGetProcessHeap       g_GetProcessHeap       = NULL;

static fnEnumWindows          g_EnumWindows          = NULL;
static fnGetWindowThreadProcessId g_GetWindowThreadProcessId = NULL;
static fnSetForegroundWindow  g_SetForegroundWindow  = NULL;
static fnGetForegroundWindow  g_GetForegroundWindow  = NULL;
static fnGetCurrentThreadId   g_GetCurrentThreadId   = NULL;
static fnAttachThreadInput    g_AttachThreadInput    = NULL;
static fnGetWindowTextW       g_GetWindowTextW       = NULL;
static fnIsWindowVisible      g_IsWindowVisible      = NULL;
static fnSendInput            g_SendInput            = NULL;

// ---- globals ----
static wchar_t g_logPath[520] = {0};
static DWORD   g_pid = 0;
static BOOL    g_hooksInstalled = FALSE;

static DWORD   g_spoofSerial     = 0;
static wchar_t g_spoofCompName[64] = {0};
static DWORD   g_spoofCompNameLen = 0;
static wchar_t g_spoofUserName[64] = {0};
static DWORD   g_spoofUserNameLen = 0;

static wchar_t g_machineCode[256] = {0};
static wchar_t g_sauthCookie[1024] = {0};

// ---- string helpers ----
static SIZE_T my_wcslen(LPCWSTR s){ SIZE_T n=0; if(s) while(s[n]) n++; return n; }
static void   my_wcscpy(LPWSTR d, LPCWSTR s){ while(*s){ *d++=*s++; } *d=0; }
static void   my_wcsncpy(LPWSTR d, LPCWSTR s, SIZE_T n){ SIZE_T i=0; while(i+1<n && *s){ d[i++]=*s++; } if(n>0) d[i]=0; }
static int    my_stricmp(LPCSTR a, LPCSTR b){
    if(!a||!b) return (a==b)?0:(a?1:-1);
    while(*a && *b){
        char ca=*a, cb=*b;
        if(ca>='A'&&ca<='Z') ca+=32;
        if(cb>='A'&&cb<='Z') cb+=32;
        if(ca!=cb) return (ca<cb)?-1:1;
        a++; b++;
    }
    return (*a==*b)?0:(*a?1:-1);
}
static void   my_memcpy(void* d, const void* s, SIZE_T n){ BYTE* p=(BYTE*)d; const BYTE* q=(const BYTE*)s; for(SIZE_T i=0;i<n;i++) p[i]=q[i]; }
static void   my_memset(void* d, int v, SIZE_T n){ BYTE* p=(BYTE*)d; for(SIZE_T i=0;i<n;i++) p[i]=(BYTE)v; }
static SIZE_T utf8_to_wcs(LPCSTR src, SIZE_T len, LPWSTR out, SIZE_T cap){
    SIZE_T i=0, o=0;
    while(i<len && o+1<cap){
        DWORD cp; BYTE b0=(BYTE)src[i];
        if(b0<0x80){ cp=b0; i++; }
        else if((b0&0xE0)==0xC0){ cp=((b0&0x1F)<<6)|(src[i+1]&0x3F); i+=2; }
        else if((b0&0xF0)==0xE0){ cp=((b0&0x0F)<<12)|((src[i+1]&0x3F)<<6)|(src[i+2]&0x3F); i+=3; }
        else if((b0&0xF8)==0xF0){ cp=((b0&0x07)<<18)|((src[i+1]&0x3F)<<12)|((src[i+2]&0x3F)<<6)|(src[i+3]&0x3F); i+=4; }
        else { cp=b0; i++; }
        out[o++]=(wchar_t)cp;
    }
    out[o]=0;
    return o;
}
static void* my_memchr(const void* s, int c, SIZE_T n){ const BYTE* p=(const BYTE*)s; for(SIZE_T i=0;i<n;i++) if(p[i]==(BYTE)c) return (void*)(p+i); return NULL; }
static char* my_strstr(const char* h, const char* n){ if(!*n) return (char*)h; for(;*h;h++){ const char* p=h,*q=n; while(*p&&*q&&*p==*q){p++;q++;} if(!*q) return (char*)h; } return NULL; }
static int   my_stricmp_n(LPCSTR a, LPCSTR b, SIZE_T n){ SIZE_T i=0; while(i<n){ char ca=a[i],cb=b[i]; if(ca>='A'&&ca<='Z')ca+=32; if(cb>='A'&&cb<='Z')cb+=32; if(ca!=cb) return (ca<cb)?-1:1; i++; } return 0; }

// ---- logging ----
// Use FILE_APPEND_DATA so every write is atomically appended at EOF.
static void Log(const wchar_t* msg){
    if(g_OutputDebugStringW) g_OutputDebugStringW(msg);
    if(!g_logPath[0]) return;
    HANDLE h = g_CreateFileW ? g_CreateFileW(g_logPath, 0x4/*FILE_APPEND_DATA*/, FILE_SHARE_READ|0x2/*FILE_SHARE_WRITE*/, NULL, OPEN_ALWAYS, 0, NULL) : INVALID_HANDLE_VALUE;
    if(h==INVALID_HANDLE_VALUE) return;
    DWORD w=0;
    g_WriteFile(h, msg, (DWORD)(my_wcslen(msg)*2), &w, NULL);
    g_CloseHandle(h);
}
static wchar_t g_line[1024];
static void LogF(const wchar_t* fmt, ...){
    const wchar_t* p=fmt; SIZE_T oi=0;
    va_list_ ap; va_start_(ap, fmt);
    while(*p && oi+1<1020){
        if(*p!='%'){ g_line[oi++]=*p++; continue; }
        p++;
        if(*p=='s'){ LPCWSTR s=va_arg_w_(ap); while(s && *s && oi+1<1020) g_line[oi++]=*s++; p++; }
        else if(*p=='d'){ int v=va_arg_(ap,int); wchar_t t[16]; int ti=0; if(v==0)t[ti++]=L'0'; else{ int n=v; if(n<0)n=-n; while(n){ t[ti++]=(wchar_t)(L'0'+n%10); n/=10; } } if(v<0) g_line[oi++]=L'-'; while(ti>0) g_line[oi++]=t[--ti]; p++; }
        else if(*p=='u'){ UINT v=va_arg_(ap,UINT); wchar_t t[16]; int ti=0; if(v==0)t[ti++]=L'0'; else{ while(v){ t[ti++]=(wchar_t)(L'0'+v%10); v/=10; } } while(ti>0) g_line[oi++]=t[--ti]; p++; }
        else if(*p=='x'||*p=='X'){ UINT v=va_arg_(ap,UINT); static const wchar_t hex[]=L"0123456789abcdef"; wchar_t t[16]; int ti=0; if(v==0)t[ti++]=L'0'; else{ while(v){ t[ti++]=hex[v&0xF]; v>>=4; } } while(ti>0) g_line[oi++]=t[--ti]; p++; }
        else { g_line[oi++]=*p++; }
    }
    g_line[oi]=0;
    Log(g_line);
}

// ---- API resolution ----
static void ResolveApis(){
    HMODULE k32 = GetModuleHandleW(L"kernel32.dll");
    HMODULE u32 = GetModuleHandleW(L"user32.dll");
    if(!k32) return;
    #define R(name) g_##name = (fn##name)GetProcAddress(k32, #name)
    R(CreateNamedPipeW); R(ConnectNamedPipe); R(DisconnectNamedPipe);
    R(ReadFile); R(WriteFile); R(CreateThread); R(CloseHandle); R(Sleep);
    R(OutputDebugStringW); R(GetEnvironmentVariableW); R(CreateDirectoryW);
    R(CreateFileW); R(GetFileAttributesW); R(GetLastError); R(GetCurrentProcessId);
    R(GetModuleHandleW); R(GetProcAddress); R(VirtualProtect);
    R(GetVolumeInformationW); R(GetComputerNameW); R(GetUserNameW);
    R(HeapAlloc); R(HeapFree); R(GetProcessHeap);
    #undef R
    if(u32){
        g_EnumWindows = (fnEnumWindows)GetProcAddress(u32, "EnumWindows");
        g_GetWindowThreadProcessId = (fnGetWindowThreadProcessId)GetProcAddress(u32, "GetWindowThreadProcessId");
        g_SetForegroundWindow = (fnSetForegroundWindow)GetProcAddress(u32, "SetForegroundWindow");
        g_GetForegroundWindow = (fnGetForegroundWindow)GetProcAddress(u32, "GetForegroundWindow");
        g_GetCurrentThreadId = (fnGetCurrentThreadId)GetProcAddress(u32, "GetCurrentThreadId");
        g_AttachThreadInput = (fnAttachThreadInput)GetProcAddress(u32, "AttachThreadInput");
        g_GetWindowTextW = (fnGetWindowTextW)GetProcAddress(u32, "GetWindowTextW");
        g_IsWindowVisible = (fnIsWindowVisible)GetProcAddress(u32, "IsWindowVisible");
        g_SendInput = (fnSendInput)GetProcAddress(u32, "SendInput");
    }
}

// ---- HWID spoof: IAT hook on target main module ----
typedef struct { WORD e_magic; BYTE _pad[0x3A]; LONG e_lfanew; } IMAGE_DOS_HEADER;
typedef struct { DWORD OriginalFirstThunk; DWORD TimeDateStamp; DWORD ForwarderChain; DWORD Name; DWORD FirstThunk; } IID;
typedef struct { ULONGLONG u; } THUNK64;
#define ORDINAL_FLAG64 0x8000000000000000ULL
typedef struct { WORD Hint; BYTE Name[1]; } IMPORT_BY_NAME;

static fnGetVolumeInformationW g_realGetVolumeInformationW = NULL;
static fnGetComputerNameW     g_realGetComputerNameW     = NULL;
static fnGetUserNameW         g_realGetUserNameW         = NULL;

static BOOL WINAPI HookGetVolumeInformationW(LPCWSTR root, LPWSTR volName, DWORD volNameSize,
        LPDWORD serial, LPDWORD maxComp, LPDWORD fsFlags, LPCWSTR fsName, DWORD fsNameSize){
    BOOL r = g_realGetVolumeInformationW ? g_realGetVolumeInformationW(root,volName,volNameSize,serial,maxComp,fsFlags,fsName,fsNameSize) : FALSE;
    if(serial && g_spoofSerial) *serial = g_spoofSerial;
    return r;
}
static BOOL WINAPI HookGetComputerNameW(LPWSTR buf, LPDWORD sz){
    if(buf && sz && *sz >= g_spoofCompNameLen+1){
        my_wcsncpy(buf, g_spoofCompName, g_spoofCompNameLen+1);
        *sz = g_spoofCompNameLen;
        return TRUE;
    }
    return g_realGetComputerNameW ? g_realGetComputerNameW(buf, sz) : FALSE;
}
static BOOL WINAPI HookGetUserNameW(LPWSTR buf, LPDWORD sz){
    if(buf && sz && *sz >= g_spoofUserNameLen+1){
        my_wcsncpy(buf, g_spoofUserName, g_spoofUserNameLen+1);
        *sz = g_spoofUserNameLen;
        return TRUE;
    }
    return g_realGetUserNameW ? g_realGetUserNameW(buf, sz) : FALSE;
}
static void IatReplace(THUNK64* thunk, void* pNew, void** ppOld){
    DWORD old=0;
    g_VirtualProtect(thunk, 8, PAGE_READWRITE, &old);
    if(ppOld) *ppOld = (void*)(ULONG_PTR)thunk->u;
    thunk->u = (ULONGLONG)(ULONG_PTR)pNew;
    g_VirtualProtect(thunk, 8, old, &old);
}
// bounds check: is [ptr, ptr+sz) fully inside [base, end) of the module image
static BOOL InMod(ULONGLONG base, ULONGLONG end, ULONGLONG ptr, SIZE_T sz){
    return (ptr >= base) && (ptr + sz > ptr) && (ptr + sz <= end);
}
static void InstallHwidHooks(){
    if(g_hooksInstalled) return;
    ULONGLONG base = (ULONGLONG)(ULONG_PTR)g_GetModuleHandleW(NULL);
    if(!base) return;
    BYTE* m = (BYTE*)base;
    IMAGE_DOS_HEADER* dos = (IMAGE_DOS_HEADER*)m;
    if(dos->e_magic != 0x5A4D) return; // 'MZ'
    LONG lfanew = dos->e_lfanew;
    if(lfanew < 0x40 || (ULONGLONG)lfanew > 0x1000000) return;
    BYTE* nt = m + lfanew;
    if(*(DWORD*)nt != 0x00004550) return; // 'PE\0\0'
    DWORD sizeOfImage = *(DWORD*)(nt + 24 + 56); // SizeOfImage (optional header +0x38)
    if(sizeOfImage < 0x1000) return;
    ULONGLONG end = base + sizeOfImage;
    DWORD importRVA = *(DWORD*)(nt + 24 + 112); // optional header data dir[1] (IMPORT)
    if(!importRVA || !InMod(base, end, base + importRVA, sizeof(IID))) return;
    IID* desc = (IID*)(m + importRVA);
    for(; desc->Name; desc++){
        if(!InMod(base, end, (ULONGLONG)(ULONG_PTR)desc, sizeof(IID))) break;
        if(!InMod(base, end, base + desc->Name, 1)) continue;
        char* dllName = (char*)(m + desc->Name);
        if(my_stricmp(dllName, "kernel32.dll")!=0) continue;
        if(!desc->FirstThunk) continue;
        if(!InMod(base, end, base + desc->FirstThunk, 8)) continue;
        THUNK64* thunk = (THUNK64*)(m + desc->FirstThunk);
        THUNK64* orig  = desc->OriginalFirstThunk ? (THUNK64*)(m + desc->OriginalFirstThunk) : thunk;
        for(; thunk->u; thunk++, orig++){
            if(!InMod(base, end, (ULONGLONG)(ULONG_PTR)thunk, 8)) break;
            if(orig->u & ORDINAL_FLAG64) continue;
            ULONGLONG nameRVA = base + (orig->u & ~ORDINAL_FLAG64) + 2; // skip Hint (2 bytes)
            if(!InMod(base, end, nameRVA, 1)) continue;
            char* apiName = (char*)nameRVA;
            if(my_stricmp(apiName,"GetVolumeInformationW")==0) IatReplace(thunk,(void*)HookGetVolumeInformationW,(void**)&g_realGetVolumeInformationW);
            else if(my_stricmp(apiName,"GetComputerNameW")==0) IatReplace(thunk,(void*)HookGetComputerNameW,(void**)&g_realGetComputerNameW);
            else if(my_stricmp(apiName,"GetUserNameW")==0)    IatReplace(thunk,(void*)HookGetUserNameW,(void**)&g_realGetUserNameW);
        }
    }
    g_hooksInstalled = TRUE;
    LogF(L"[QBoxHook] HWID 伪造钩子已安装（磁盘序列号/计算机名/用户名）pid=%u", g_pid);
}
static void DeriveSpoof(){
    DWORD h = 0x811c9dc3;
    for(SIZE_T i=0; g_machineCode[i]; i++){
        wchar_t c = g_machineCode[i];
        BYTE lo=(BYTE)(c&0xFF), hi=(BYTE)((c>>8)&0xFF);
        h ^= lo; h *= 0x01000193; h ^= hi; h *= 0x01000193;
    }
    if(h==0) h = 0x12345678;
    g_spoofSerial = h;
    static const wchar_t hex[] = L"0123456789abcdef";
    my_wcscpy(g_spoofCompName, L"QBOX-");
    DWORD v = h;
    for(int i=0;i<8;i++){ g_spoofCompName[5+i] = hex[(v>>(28-i*4))&0xF]; }
    g_spoofCompName[13]=0; g_spoofCompNameLen=13;
    my_wcscpy(g_spoofUserName, L"qboxuser"); g_spoofUserNameLen=8;
    LogF(L"[QBoxHook] 伪造值: serial=0x%x comp=%s", g_spoofSerial, g_spoofCompName);
}

// ---- SAuth cookie parse ----
static void ReadSessionCookie(){
    wchar_t la[520]={0};
    if(g_GetEnvironmentVariableW) g_GetEnvironmentVariableW(L"LOCALAPPDATA", la, 520);
    wchar_t ck[620]; my_wcscpy(ck, la); my_wcscpy(ck+my_wcslen(ck), L"\\QBox\\matrix\\session.cookie");
    HANDLE h = g_CreateFileW ? g_CreateFileW(ck, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL) : INVALID_HANDLE_VALUE;
    if(h==INVALID_HANDLE_VALUE){ Log(L"[QBoxHook] no SAuth cookie yet (QBox writes it on login)"); return; }
    LARGE_INTEGER fs; fs.QuadPart=0; SIZE_T total=0;
    static fnGetFileSizeEx getSize=NULL;
    if(!getSize){ HMODULE k32=g_GetModuleHandleW(L"kernel32.dll"); if(k32&&g_GetProcAddress) getSize=(fnGetFileSizeEx)g_GetProcAddress(k32,"GetFileSizeEx"); }
    if(getSize && getSize(h,&fs) && fs.QuadPart>0) total=(SIZE_T)fs.QuadPart;
    if(total>0 && total<4096){
        HANDLE heap = g_GetProcessHeap ? g_GetProcessHeap() : NULL;
        if(g_HeapAlloc && g_HeapFree && heap){
            char* buf=(char*)g_HeapAlloc(heap,0,(SIZE_T)(total+2));
            if(buf){
                DWORD rd=0,got=0; while(got<total){ DWORD c=0; if(!g_ReadFile(h,buf+got,(DWORD)(total-got),&c,NULL)||c==0) break; got+=(SIZE_T)c; }
                buf[got]=0;
                char* nl=(char*)my_memchr(buf,'\n',got);
                if(nl){ *nl=0; char* line1=buf; char* line2=nl+1;
                    char* m=my_strstr(line1,"machine_code");
                    if(m){ char* q=my_strstr(m,":\""); if(q){ q+=2; char* e=my_strstr(q,"\""); if(e){ SIZE_T n=(SIZE_T)(e-q); if(n<255) utf8_to_wcs(q,n,g_machineCode,256); } } }
                    SIZE_T l2=(SIZE_T)(got-(SIZE_T)(line2-buf));
                    if(l2<1023) utf8_to_wcs(line2,l2,g_sauthCookie,1024);
                }
                g_HeapFree(heap, 0, buf);
            }
        }
    }
    g_CloseHandle(h);
    if(g_machineCode[0]) LogF(L"[QBoxHook] SAuth 已解析: machine_code=%s cookie长度=%u", g_machineCode, (UINT)my_wcslen(g_sauthCookie));
    else Log(L"[QBoxHook] SAuth cookie 已读但无 machine_code 字段");
}

// ---- chat injection via SendInput ----
static HWND g_foundHwnd = NULL;
static BOOL WINAPI EnumWndProc(HWND hwnd, LPARAM lParam){
    DWORD pid=0; if(g_GetWindowThreadProcessId) g_GetWindowThreadProcessId(hwnd,&pid);
    if(pid==g_pid){
        BOOL vis = g_IsWindowVisible ? g_IsWindowVisible(hwnd) : TRUE;
        if(vis){ g_foundHwnd = hwnd; return FALSE; }
    }
    return TRUE;
}
static void InjectChat(LPCWSTR text){
    if(!g_SendInput){ Log(L"[QBoxHook] chat: SendInput 不可用(user32 未解析)"); return; }
    g_foundHwnd = NULL;
    if(g_EnumWindows) g_EnumWindows((WNDENUMPROC)EnumWndProc, 0);
    if(!g_foundHwnd){ Log(L"[QBoxHook] chat: 未找到本进程的游戏窗口，跳过发送"); return; }
    if(g_GetForegroundWindow && g_SetForegroundWindow && g_AttachThreadInput && g_GetWindowThreadProcessId){
        HWND fg = g_GetForegroundWindow();
        if(fg!=g_foundHwnd){
            DWORD cur = g_GetCurrentThreadId ? g_GetCurrentThreadId() : 0;
            DWORD tp=0; g_GetWindowThreadProcessId(g_foundHwnd,&tp);
            if(cur&&tp) g_AttachThreadInput(cur,tp,TRUE);
            g_SetForegroundWindow(g_foundHwnd);
            if(cur&&tp) g_AttachThreadInput(cur,tp,FALSE);
        }
    }
    if(g_Sleep) g_Sleep(120);
    SIZE_T tlen = my_wcslen(text);
    UINT count = 2 + (UINT)tlen*2 + 2;
    HANDLE heap = g_GetProcessHeap ? g_GetProcessHeap() : NULL;
    MYINPUT* arr = (g_HeapAlloc && heap) ? (MYINPUT*)g_HeapAlloc(heap,0,count*sizeof(MYINPUT)) : NULL;
    if(!arr){ Log(L"[QBoxHook] chat: 内存分配失败"); return; }
    UINT idx=0;
    arr[idx].type=INPUT_KEYBOARD; arr[idx].ki.wVk=0x54; arr[idx].ki.wScan=0; arr[idx].ki.dwFlags=0; arr[idx].ki.time=0; arr[idx].ki.dwExtraInfo=0; idx++;
    arr[idx].type=INPUT_KEYBOARD; arr[idx].ki.wVk=0x54; arr[idx].ki.wScan=0; arr[idx].ki.dwFlags=KEYEVENTF_KEYUP; idx++;
    for(SIZE_T i=0;i<tlen;i++){
        WORD ch=(WORD)text[i];
        arr[idx].type=INPUT_KEYBOARD; arr[idx].ki.wVk=0; arr[idx].ki.wScan=ch; arr[idx].ki.dwFlags=KEYEVENTF_UNICODE; idx++;
        arr[idx].type=INPUT_KEYBOARD; arr[idx].ki.wVk=0; arr[idx].ki.wScan=ch; arr[idx].ki.dwFlags=KEYEVENTF_UNICODE|KEYEVENTF_KEYUP; idx++;
    }
    arr[idx].type=INPUT_KEYBOARD; arr[idx].ki.wVk=VK_RETURN; arr[idx].ki.wScan=0; arr[idx].ki.dwFlags=0; idx++;
    arr[idx].type=INPUT_KEYBOARD; arr[idx].ki.wVk=VK_RETURN; arr[idx].ki.wScan=0; arr[idx].ki.dwFlags=KEYEVENTF_KEYUP; idx++;
    UINT sent = g_SendInput(count, arr, (int)sizeof(MYINPUT));
    if(g_HeapFree && heap) g_HeapFree(heap, 0, arr);
    LogF(L"[QBoxHook] chat: 已向游戏窗口发送 %u 个按键事件 (文本=\"%s\")", sent, text);
}

// ---- command dispatch ----
static void DispatchCommand(const char* json, SIZE_T len){
    char* colon = my_strstr(json, "\"action\"");
    if(!colon) return;
    char* vq = my_strstr(colon, ":\""); if(!vq) return;
    char* vs = vq + 2;
    char* ve = my_strstr(vs, "\""); if(!ve) return;
    SIZE_T alen = (SIZE_T)(ve - vs);

    wchar_t wtext[1024]={0};
    char* t = my_strstr(json, "\"text\"");
    if(t){ char* cq = my_strstr(t, ":\""); if(cq){ char* tc = cq + 2; char* te = my_strstr(tc, "\""); if(te){ SIZE_T tl=(SIZE_T)(te-tc); utf8_to_wcs(tc,tl,wtext,1024); } } }

    if(alen==4 && my_stricmp_n(vs,"chat",4)==0){
        LogF(L"[QBoxHook] RECV chat text=\"%s\"", wtext);
        InjectChat(wtext);
    } else {
        wchar_t act[64]={0}; utf8_to_wcs(vs,alen,act,64);
        LogF(L"[QBoxHook] RECV action=\"%s\" (未实现载荷，仅记录)", act);
    }
}

// ---- pipe server thread ----
static DWORD WINAPI PipeServerThread(LPVOID){
    for(;;){
        HANDLE pipe = g_CreateNamedPipeW(L"\\\\.\\pipe\\QBoxMatrix",
            PIPE_ACCESS_INBOUND, PIPE_TYPE_BYTE|PIPE_READMODE_BYTE|PIPE_WAIT,
            PIPE_UNLIMITED_INSTANCES, 4096, 4096, 0, NULL);
        if(pipe==INVALID_HANDLE_VALUE){ if(g_Sleep) g_Sleep(1000); continue; }
        LogF(L"[QBoxHook] pipe \\\\.\\pipe\\QBoxMatrix 已创建，等待客户端 pid=%u", g_pid);
        if(g_ConnectNamedPipe(pipe, NULL) || g_GetLastError()==0){
            LogF(L"[QBoxHook] client connected pid=%u reading commands", g_pid);
            char buf[8192]; DWORD total=0;
            for(;;){
                DWORD rd=0;
                if(!g_ReadFile(pipe, buf+total, sizeof(buf)-1-(DWORD)total, &rd, NULL) || rd==0) break;
                total += rd;
                if(total>=sizeof(buf)-1) break;
                if(total>1 && buf[total-1]=='}' && buf[total-2]!='\\') break;
            }
            buf[total]=0;
            DispatchCommand(buf, total);
        }
        g_DisconnectNamedPipe(pipe);
        g_CloseHandle(pipe);
    }
    return 0;
}

// ---- DllMain ----
extern "C" BOOL WINAPI DllMain(HINSTANCE hinst, DWORD reason, LPVOID reserved){
    if(reason==1 /*DLL_PROCESS_ATTACH*/){
        ResolveApis();   // MUST run first: populates all g_ pointers (incl. g_GetEnvironmentVariableW)
        g_pid = g_GetCurrentProcessId ? g_GetCurrentProcessId() : 0;
        wchar_t la[520]={0};
        if(g_GetEnvironmentVariableW) g_GetEnvironmentVariableW(L"LOCALAPPDATA", la, 520);
        my_wcscpy(g_logPath, la); my_wcscpy(g_logPath+my_wcslen(g_logPath), L"\\QBoxHook.log");
        LogF(L"[QBoxHook] LOADED into target pid=%u", g_pid);
        ReadSessionCookie();
        DeriveSpoof();
        InstallHwidHooks();
        if(g_CreateThread) g_CreateThread(NULL, 0, (LPTHREAD_START_ROUTINE)PipeServerThread, NULL, 0, NULL);
    } else if(reason==0 /*DLL_PROCESS_DETACH*/){
        LogF(L"[QBoxHook] UNLOADED pid=%u", g_pid);
    }
    return TRUE;
}

// ---- CRT substitutes ----
extern "C" void* __cdecl memcpy(void* d, const void* s, SIZE_T n){ my_memcpy(d,s,n); return d; }
extern "C" void* __cdecl memset(void* d, int v, SIZE_T n){ my_memset(d,v,n); return d; }
extern "C" void __chkstk(void){ }
