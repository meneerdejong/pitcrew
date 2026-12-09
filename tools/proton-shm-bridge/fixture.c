#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define _WIN32_WINNT 0x0601
#include <windows.h>
#include <stdio.h>
#include <stdint.h>
#include <string.h>
#include <wchar.h>

static wchar_t control[MAX_PATH];
static BOOL marker(const wchar_t *name) { wchar_t path[MAX_PATH]; swprintf(path, MAX_PATH, L"%ls\\%ls", control, name); return GetFileAttributesW(path) != INVALID_FILE_ATTRIBUTES; }
static void announce(const wchar_t *name) {
    wchar_t path[MAX_PATH]; swprintf(path, MAX_PATH, L"%ls\\%ls", control, name);
    HANDLE file = CreateFileW(path, GENERIC_WRITE, FILE_SHARE_READ, NULL, CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, NULL);
    if (file != INVALID_HANDLE_VALUE) CloseHandle(file);
    fwprintf(stdout, L"fixture %ls\n", name); fflush(stdout);
}
static void number(BYTE *bytes, int offset, float value) { memcpy(bytes + offset, &value, sizeof(value)); }
static BYTE *open_mapping(HANDLE *handle, float speed) {
    *handle = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, 40000, L"$pcars2$");
    if (!*handle) return NULL;
    BYTE *bytes = MapViewOfFile(*handle, FILE_MAP_ALL_ACCESS, 0, 0, 0);
    if (!bytes) { CloseHandle(*handle); *handle = NULL; return NULL; }
    memset(bytes, 0, 40000);
    uint32_t version = 14, state = 2;
    memcpy(bytes, &version, 4); memcpy(bytes + 8, &state, 4); memcpy(bytes + 12, &state, 4); memcpy(bytes + 16, &state, 4);
    bytes[28] = 1; memcpy(bytes + 29, "Wine fixture driver", 19);
    memcpy(bytes + 6444, "Wine fixture car", 16); memcpy(bytes + 6576, "Wine fixture circuit", 20);
    number(bytes, 6704, 3000); number(bytes, 6848, speed); number(bytes, 6428, .7f);
    MemoryBarrier();
    return bytes;
}
int wmain(int argc, wchar_t **argv) {
    if (argc != 2 || wcslen(argv[1]) > 180) return 2;
    wcscpy(control, argv[1]);
    HANDLE handle = NULL; BYTE *bytes = open_mapping(&handle, 30);
    if (!bytes) return 3;
    HANDLE rr_map = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, 4096, L"$R3E");
    DWORD *rr = rr_map ? MapViewOfFile(rr_map, FILE_MAP_ALL_ACCESS, 0, 0, 4096) : NULL;
    if (!rr) return 6;
    rr[0] = 36;
    HANDLE lmu_map = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, 4096, L"LMU_Data");
    HANDLE lock_map = CreateFileMappingW(INVALID_HANDLE_VALUE, NULL, PAGE_READWRITE, 0, 8, L"LMU_SharedMemoryLockData");
    HANDLE lock_event = CreateEventW(NULL, FALSE, FALSE, L"LMU_SharedMemoryLockEvent");
    DWORD *lmu = lmu_map ? MapViewOfFile(lmu_map, FILE_MAP_ALL_ACCESS, 0, 0, 4096) : NULL;
    volatile LONG *words = lock_map ? MapViewOfFile(lock_map, FILE_MAP_ALL_ACCESS, 0, 0, 8) : NULL;
    if (!lmu || !words || !lock_event) return 5;
    lmu[0] = 42; words[0] = 0; words[1] = 1;
    announce(L"ready"); BOOL updated = FALSE, closed = FALSE, reopened = FALSE, updated_again = FALSE;
    BOOL lmu_released = FALSE;
    ULONGLONG until = GetTickCount64() + 120000;
    while (!marker(L"finish") && GetTickCount64() < until) {
        if (!updated && bytes && marker(L"update")) { number(bytes, 6848, 45); rr[0] = 45; MemoryBarrier(); announce(L"updated"); updated = TRUE; }
        if (!closed && marker(L"close")) { UnmapViewOfFile(bytes); CloseHandle(handle); bytes = NULL; handle = NULL; closed = TRUE; announce(L"closed"); }
        if (closed && !reopened && marker(L"reopen")) { bytes = open_mapping(&handle, 60); if (!bytes) return 4; reopened = TRUE; announce(L"reopened"); }
        if (reopened && !updated_again && marker(L"update-again")) { number(bytes, 6848, 75); MemoryBarrier(); updated_again = TRUE; announce(L"updated-again"); }
        if (!lmu_released && marker(L"check-waiters") && InterlockedCompareExchange(&words[0], 0, 0) == 0) announce(L"waiters-clean");
        if (!lmu_released && marker(L"release-lmu")) {
            /* Release during a real waiter, not between attempts where a later CAS could
               conceal a broken timeout/event path. The producer owns busy until here. */
            if (InterlockedCompareExchange(&words[0], 0, 0) > 0) {
                lmu[0] = 84; MemoryBarrier(); InterlockedExchange(&words[1], 0); SetEvent(lock_event);
                lmu_released = TRUE; announce(L"lmu-released-with-waiter");
            }
            else { Sleep(1); continue; }
        }
        Sleep(10);
    }
    if (bytes) UnmapViewOfFile(bytes);
    if (handle) CloseHandle(handle);
    UnmapViewOfFile(lmu); UnmapViewOfFile((const void *)words); CloseHandle(lmu_map); CloseHandle(lock_map); CloseHandle(lock_event);
    UnmapViewOfFile(rr); CloseHandle(rr_map);
    announce(L"finished");
    return 0;
}
