// dcpcapture.dll (x86): loaded into the running official GoXLR App to record the DCP
// traffic it sends through TC-Helicon's driver API. Calls are passed through unchanged.
//
// It finds the resolved addresses of TUSBAUDIO_ClassVendorRequestOut/In in goxlr_audioapi.dll
// and swaps the copies the app keeps in its function table (FUN_00622280) for logging
// wrappers. Nothing on disk is modified; unloading the app restores everything.
//
// Log: %LOCALAPPDATA%\GoXLRControl\capture\official.log
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>

typedef int(__stdcall *VendorFn)(void *handle, int recipient, int type, unsigned char request,
                                 unsigned short value, unsigned short index, unsigned int length,
                                 void *buffer, unsigned int *transferred, unsigned int timeout);

static VendorFn g_out, g_in;
static HMODULE g_self;
static CRITICAL_SECTION g_lock;
static FILE *g_log;

static void hex(const unsigned char *p, unsigned int n)
{
    for (unsigned int i = 0; i < n; i++) fprintf(g_log, "%02X", p[i]);
}

static void log_call(const char *dir, unsigned char request, unsigned short value, unsigned short index,
                     const void *buf, unsigned int len, int status)
{
    SYSTEMTIME t;
    GetLocalTime(&t);
    EnterCriticalSection(&g_lock);
    if (g_log)
    {
        fprintf(g_log, "%02d:%02d:%02d.%03d %s req=%u val=%u idx=%u len=%u st=%08X ", t.wHour, t.wMinute, t.wSecond,
                t.wMilliseconds, dir, request, value, index, len, (unsigned)status);
        if (buf && len) hex((const unsigned char *)buf, len);
        fputc('\n', g_log);
        fflush(g_log);
    }
    LeaveCriticalSection(&g_lock);
}

static int __stdcall hook_out(void *h, int rcp, int type, unsigned char req, unsigned short val, unsigned short idx,
                              unsigned int len, void *buf, unsigned int *xfer, unsigned int timeout)
{
    int st = g_out(h, rcp, type, req, val, idx, len, buf, xfer, timeout);
    log_call("OUT", req, val, idx, buf, len, st);
    return st;
}

static int __stdcall hook_in(void *h, int rcp, int type, unsigned char req, unsigned short val, unsigned short idx,
                             unsigned int len, void *buf, unsigned int *xfer, unsigned int timeout)
{
    int st = g_in(h, rcp, type, req, val, idx, len, buf, xfer, timeout);
    log_call("IN ", req, val, idx, buf, (st == 0 && xfer) ? *xfer : 0, st);
    return st;
}

// Replace every pointer-sized copy of `from` in writable private/image memory with `to`.
static int patch_pointers(void *from, void *to)
{
    int n = 0;
    SYSTEM_INFO si;
    GetSystemInfo(&si);
    unsigned char *p = (unsigned char *)si.lpMinimumApplicationAddress;
    MEMORY_BASIC_INFORMATION mbi;
    while (p < (unsigned char *)si.lpMaximumApplicationAddress && VirtualQuery(p, &mbi, sizeof mbi))
    {
        DWORD prot = mbi.Protect & 0xff;
        if (mbi.State == MEM_COMMIT && !(mbi.Protect & PAGE_GUARD) &&
            (prot == PAGE_READWRITE || prot == PAGE_EXECUTE_READWRITE) &&
            (mbi.Type == MEM_PRIVATE || mbi.Type == MEM_IMAGE) &&
            mbi.AllocationBase != (void *)g_self)   // never patch our own saved originals
        {
            void **q = (void **)mbi.BaseAddress;
            void **end = (void **)((unsigned char *)mbi.BaseAddress + mbi.RegionSize);
            for (; q < end; q++)
                if (*q == from) { *q = to; n++; }
        }
        p = (unsigned char *)mbi.BaseAddress + mbi.RegionSize;
    }
    return n;
}

static DWORD WINAPI install(LPVOID unused)
{
    (void)unused;
    char path[MAX_PATH];
    if (!GetEnvironmentVariableA("LOCALAPPDATA", path, MAX_PATH)) return 1;
    char dir[MAX_PATH];
    snprintf(dir, MAX_PATH, "%s\\GoXLRControl", path);
    CreateDirectoryA(dir, NULL);
    snprintf(dir, MAX_PATH, "%s\\GoXLRControl\\capture", path);
    CreateDirectoryA(dir, NULL);
    char file[MAX_PATH];
    snprintf(file, MAX_PATH, "%s\\official.log", dir);
    g_log = fopen(file, "a");
    if (!g_log) return 1;

    // Loaded at app start: wait for the driver API and for the app to resolve its function table.
    int a = 0, b = 0;
    for (int tries = 0; tries < 60000 && (a == 0 || b == 0); tries++)
    {
        HMODULE api = GetModuleHandleA("goxlr_audioapi.dll");
        if (api)
        {
            g_out = (VendorFn)GetProcAddress(api, "TUSBAUDIO_ClassVendorRequestOut");
            g_in = (VendorFn)GetProcAddress(api, "TUSBAUDIO_ClassVendorRequestIn");
            if (!a) a = patch_pointers((void *)g_out, (void *)hook_out);
            if (!b) b = patch_pointers((void *)g_in, (void *)hook_in);
        }
        if (a == 0 || b == 0) Sleep(1);
    }
    fprintf(g_log, "# capture started: patched %d OUT and %d IN pointers\n", a, b);
    fflush(g_log);
    return 0;
}

BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
    (void)reserved;
    if (reason == DLL_PROCESS_ATTACH)
    {
        DisableThreadLibraryCalls(inst);
        InitializeCriticalSection(&g_lock);
        // Pin the DLL: the wrappers must outlive any unload attempt.
        GetModuleHandleExA(GET_MODULE_HANDLE_EX_FLAG_FROM_ADDRESS | GET_MODULE_HANDLE_EX_FLAG_PIN, (LPCSTR)&install, &g_self);
        CloseHandle(CreateThread(NULL, 0, install, NULL, 0, NULL));
    }
    return TRUE;
}
