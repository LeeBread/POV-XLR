// inject.exe (x86): loads dcpcapture.dll into the running "GoXLR App.exe".
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <tlhelp32.h>
#include <stdio.h>
#include <wchar.h>

int wmain(void)
{
    wchar_t dll[MAX_PATH];
    GetModuleFileNameW(NULL, dll, MAX_PATH);
    wcscpy(wcsrchr(dll, L'\\') + 1, L"dcpcapture.dll");

    // Waits up to 2 minutes for the app to start, so it can be launched right after this.
    DWORD pid = 0;
    for (int wait = 0; wait < 120000 && !pid; wait += 2)
    {
        HANDLE snap = CreateToolhelp32Snapshot(TH32CS_SNAPPROCESS, 0);
        PROCESSENTRY32W pe = { sizeof pe };
        for (BOOL ok = Process32FirstW(snap, &pe); ok; ok = Process32NextW(snap, &pe))
            if (_wcsicmp(pe.szExeFile, L"GoXLR App.exe") == 0) { pid = pe.th32ProcessID; break; }
        CloseHandle(snap);
        if (!pid) Sleep(2);
    }
    if (!pid) { wprintf(L"GoXLR App did not start\n"); return 1; }
    Sleep(300);   // let the process finish its loader start-up before injecting

    HANDLE proc = OpenProcess(PROCESS_CREATE_THREAD | PROCESS_VM_OPERATION | PROCESS_VM_WRITE | PROCESS_QUERY_INFORMATION, FALSE, pid);
    if (!proc) { wprintf(L"OpenProcess failed: %lu\n", GetLastError()); return 1; }
    SIZE_T bytes = (wcslen(dll) + 1) * sizeof(wchar_t);
    void *remote = VirtualAllocEx(proc, NULL, bytes, MEM_COMMIT | MEM_RESERVE, PAGE_READWRITE);
    WriteProcessMemory(proc, remote, dll, bytes, NULL);
    HANDLE th = CreateRemoteThread(proc, NULL, 0,
        (LPTHREAD_START_ROUTINE)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "LoadLibraryW"), remote, 0, NULL);
    if (!th) { wprintf(L"CreateRemoteThread failed: %lu\n", GetLastError()); return 1; }
    WaitForSingleObject(th, 10000);
    DWORD code = 0;
    GetExitCodeThread(th, &code);
    wprintf(code ? L"loaded into pid %lu\n" : L"LoadLibrary failed in pid %lu\n", pid);
    VirtualFreeEx(proc, remote, 0, MEM_RELEASE);
    CloseHandle(th);
    CloseHandle(proc);
    return code ? 0 : 1;
}
