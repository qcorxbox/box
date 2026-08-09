// TestHost.cpp - verifies the Q盒 inject -> pipe -> DLL loop (no CRT, kernel32 only).
// It LoadLibrary's QBoxHook.dll (exactly what ProcessInjector.InjectDll does via the
// remote thread's LoadLibraryW), then connects to \\.\pipe\QBoxMatrix as a client and
// sends the same JSON Q盒 sends (ProcessInjector.NotifyInjectionSuccess), and finally
// checks that the DLL logged the received text to %LOCALAPPDATA%/QBoxHook.log.

typedef int                 BOOL;
typedef unsigned long       DWORD;
typedef void*               HANDLE;
typedef void*               PVOID;
typedef void*               LPVOID;
typedef wchar_t*            LPWSTR;
typedef const wchar_t*      LPCWSTR;
typedef char*               LPSTR;
typedef const char*         LPCSTR;
typedef unsigned int        UINT;
typedef long                LONG;
typedef long long           LONG_PTR;
typedef void*               HMODULE;
typedef unsigned long long  ULONG_PTR;
typedef DWORD*              LPDWORD;
typedef const void*         LPCVOID;
typedef union _LI { struct { DWORD LowPart; LONG HighPart; } u; long long QuadPart; } LARGE_INTEGER, *PLARGE_INTEGER;
typedef ULONG_PTR           SIZE_T;

#define WINAPI
#define TRUE 1
#define FALSE 0
#define NULL 0
#define INVALID_HANDLE_VALUE ((HANDLE)(LONG_PTR)-1)
#define GENERIC_READ 0x80000000UL
#define GENERIC_WRITE 0x40000000UL
#define FILE_SHARE_READ 0x00000001
#define FILE_SHARE_WRITE 0x00000002
#define OPEN_EXISTING 3
#define OPEN_ALWAYS 4
#define FILE_APPEND_DATA 0x00000004
#define FILE_ATTRIBUTE_NORMAL 0x80
#define ERROR_FILE_NOT_FOUND 2
#define ERROR_PIPE_BUSY 231
#define CP_UTF8 65001

extern "C" {
    HANDLE WINAPI CreateFileW(LPCWSTR, DWORD, DWORD, PVOID, DWORD, DWORD, HANDLE);
    BOOL WINAPI ReadFile(HANDLE, LPVOID, DWORD, LPDWORD, PVOID);
    BOOL WINAPI WriteFile(HANDLE, LPCVOID, DWORD, LPDWORD, PVOID);
    BOOL WINAPI CloseHandle(HANDLE);
    BOOL WINAPI GetFileSizeEx(HANDLE, PLARGE_INTEGER);
    DWORD WINAPI GetEnvironmentVariableW(LPCWSTR, LPWSTR, DWORD);
    void WINAPI Sleep(DWORD);
    DWORD WINAPI GetLastError(void);
    void WINAPI OutputDebugStringW(LPCWSTR);
    HMODULE WINAPI LoadLibraryW(LPCWSTR);
    BOOL WINAPI FreeLibrary(HMODULE);
    int WINAPI lstrlenW(LPCWSTR);
    int WINAPI MultiByteToWideChar(UINT, DWORD, LPCSTR, int, LPWSTR, int);
    LPVOID WINAPI HeapAlloc(HANDLE, DWORD, SIZE_T);
    LPVOID WINAPI HeapFree(HANDLE, DWORD, LPVOID);
    HANDLE WINAPI GetProcessHeap(void);
}

static void WcsCat(LPWSTR d, LPCWSTR s){ while(*d) d++; while(*s){ *d++ = *s++; } *d = 0; }
static void WriteResult(LPCWSTR msg){
    wchar_t path[512];
    DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", path, 512);
    if(n == 0 || n > 512){ return; }
    WcsCat(path, L"\\QBoxHook.test.txt");
    HANDLE h = CreateFileW(path, FILE_APPEND_DATA, FILE_SHARE_READ | FILE_SHARE_WRITE, NULL, OPEN_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if(h != INVALID_HANDLE_VALUE){
        DWORD w = 0; wchar_t crlf[3] = { L'\r', L'\n', 0 };
        WriteFile(h, msg, (DWORD)(lstrlenW(msg) * 2), &w, NULL);
        WriteFile(h, crlf, 4, &w, NULL);
        CloseHandle(h);
    }
    OutputDebugStringW(msg); OutputDebugStringW(L"\r\n");
}
// wide-char substring search
static const wchar_t* WcsStr(LPCWSTR hay, LPCWSTR needle){
    int nlen = lstrlenW(needle); if(nlen == 0) return hay;
    for(int i = 0; hay[i]; i++){
        int j = 0; while(j < nlen && hay[i + j] == needle[j]) j++;
        if(j == nlen) return hay + i;
    }
    return NULL;
}

extern "C" int main(void){
    // 1) Load the DLL (== Q盒 InjectDll -> LoadLibraryW in target)
    HMODULE hMod = LoadLibraryW(L"E:\\托盒\\MatrixNative\\QBoxHook.dll");
    if(hMod == NULL){
        WriteResult(L"FAIL: LoadLibraryW(QBoxHook.dll) returned NULL");
        return 1;
    }
    Sleep(600); // let DllMain spawn the pipe server thread

    // 2) Connect to the pipe (client) - retry a few times
    HANDLE hPipe = INVALID_HANDLE_VALUE;
    for(int i = 0; i < 30; i++){
        hPipe = CreateFileW(L"\\\\.\\pipe\\QBoxMatrix",
            GENERIC_READ | GENERIC_WRITE, 0, NULL, OPEN_EXISTING, 0, NULL);
        if(hPipe != INVALID_HANDLE_VALUE) break;
        DWORD e = GetLastError();
        if(e != ERROR_FILE_NOT_FOUND && e != ERROR_PIPE_BUSY){ break; }
        Sleep(100);
    }
    if(hPipe == INVALID_HANDLE_VALUE){
        WriteResult(L"FAIL: CreateFileW to \\\\.\\pipe\\QBoxMatrix failed");
        FreeLibrary(hMod);
        return 1;
    }

    // 3) Send the same JSON Q盒 sends
    const char* json = "{\"action\":\"chat\",\"text\":\"Hello from QBox test\"}";
    DWORD len = 0; while(json[len]) len++;
    DWORD written = 0;
    BOOL ok = WriteFile(hPipe, json, len, &written, NULL);
    CloseHandle(hPipe);
    if(!ok){
        WriteResult(L"FAIL: WriteFile to pipe failed");
        FreeLibrary(hMod);
        return 1;
    }
    Sleep(400); // let the DLL process + log

    // 4) Read the DLL's log and verify it received the text
    wchar_t logpath[512];
    GetEnvironmentVariableW(L"LOCALAPPDATA", logpath, 512);
    WcsCat(logpath, L"\\QBoxHook.log");
    HANDLE hl = CreateFileW(logpath, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING, 0, NULL);
    BOOL received = FALSE;
    if(hl != INVALID_HANDLE_VALUE){
        LARGE_INTEGER sz; sz.QuadPart = 0;
        if(GetFileSizeEx(hl, &sz) && sz.QuadPart > 0){
            int nb = (int)sz.QuadPart;
            char* buf = (char*)HeapAlloc(GetProcessHeap(), 0, (SIZE_T)(nb + 2));
            if(buf){
                DWORD rd = 0, total = 0;
                while(total < nb){ DWORD c = 0; if(!ReadFile(hl, buf + total, (DWORD)(nb - total), &c, NULL) || c == 0) break; total += (int)c; }
                buf[total] = 0;
                // convert UTF-16? log is UTF-16; search as bytes for ASCII "Hello from QBox test"
                char* p = buf;
                while(*p){ if(p[0]=='H'&&p[1]=='e'&&p[2]=='l'&&p[3]=='l'&&p[4]=='o'&&p[5]==' '&&p[6]=='f'&&p[7]=='r'&&p[8]=='o'&&p[9]=='m'&&p[10]==' '&&p[11]=='Q'&&p[12]=='B'&&p[13]=='o'&&p[14]=='x'&&p[15]==' '&&p[16]=='t'&&p[17]=='e'&&p[18]=='s'&&p[19]=='t'){ received = TRUE; break; }
                    p++; }
                HeapFree(GetProcessHeap(), 0, buf);
            }
        }
        CloseHandle(hl);
    }

    if(received){
        WriteResult(L"PASS: DLL received chat text via \\.\\pipe\\QBoxMatrix (inject->pipe->DLL loop verified)");
    } else {
        WriteResult(L"FAIL: DLL did not log the received text (see QBoxHook.log)");
    }
    FreeLibrary(hMod);
    return received ? 0 : 1;
}
