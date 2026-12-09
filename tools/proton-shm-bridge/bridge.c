#ifndef UNICODE
#define UNICODE
#endif
#ifndef _UNICODE
#define _UNICODE
#endif
#define _WIN32_WINNT 0x0601
#include <windows.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <wchar.h>

#define MAX_BYTES (64u * 1024u * 1024u)
#define MAPS 9
typedef struct { const wchar_t *source, *leaf, *group; BYTE *first, *second; SIZE_T capacity; ULONGLONG last_frame; } Map;
static Map maps[MAPS] = {
    { L"$pcars2$", L"$pcars2$", L"ams2", NULL, NULL, 0, 0 },
    { L"Local\\acpmf_physics", L"acpmf_physics", L"ac", NULL, NULL, 0, 0 },
    { L"Local\\acpmf_graphics", L"acpmf_graphics", L"ac", NULL, NULL, 0, 0 },
    { L"Local\\acpmf_static", L"acpmf_static", L"ac", NULL, NULL, 0, 0 },
    { L"Local\\acevo_pmf_physics", L"acevo_pmf_physics", L"acevo", NULL, NULL, 0, 0 },
    { L"Local\\acevo_pmf_graphics", L"acevo_pmf_graphics", L"acevo", NULL, NULL, 0, 0 },
    { L"Local\\acevo_pmf_static", L"acevo_pmf_static", L"acevo", NULL, NULL, 0, 0 },
    { L"LMU_Data", L"LMU_Data", L"lmu", NULL, NULL, 0, 0 },
    { L"$R3E", L"$R3E", L"rr", NULL, NULL, 0, 0 }
};
static wchar_t state_dir[MAX_PATH];
static wchar_t owner_key[65];
static volatile LONG stopping;
static ULONGLONG sequence;
typedef struct { HANDLE map, event; volatile LONG *words; BOOL held; } GameLock;

static void release_game_lock(GameLock *lock) {
    if (lock->held) {
        InterlockedExchange(&lock->words[1], 0);
        if (InterlockedCompareExchange(&lock->words[0], 0, 0) > 0) SetEvent(lock->event);
    }
    if (lock->words) UnmapViewOfFile((const void *)lock->words);
    if (lock->event) CloseHandle(lock->event);
    if (lock->map) CloseHandle(lock->map);
    memset(lock, 0, sizeof(*lock));
}

/* Studio397's existing reader protocol: waiters/busy LONGs plus its wake event.
   Holding it only across copying avoids mixing two LMU updates. Never wait indefinitely. */
static BOOL enter_game_lock(GameLock *lock) {
    lock->map = OpenFileMappingW(FILE_MAP_READ | FILE_MAP_WRITE, FALSE, L"LMU_SharedMemoryLockData");
    if (!lock->map) return TRUE; /* Older layouts without a lock still use the stable double-copy. */
    lock->words = MapViewOfFile(lock->map, FILE_MAP_READ | FILE_MAP_WRITE, 0, 0, 8);
    lock->event = OpenEventW(SYNCHRONIZE | EVENT_MODIFY_STATE, FALSE, L"LMU_SharedMemoryLockEvent");
    if (!lock->words || !lock->event) { release_game_lock(lock); return TRUE; }
    for (int spin = 0; spin < 4000; spin++) {
        if (InterlockedCompareExchange(&lock->words[1], 1, 0) == 0) { lock->held = TRUE; return TRUE; }
        YieldProcessor();
    }
    InterlockedIncrement(&lock->words[0]);
    ULONGLONG until = GetTickCount64() + 5;
    while (GetTickCount64() < until) {
        if (InterlockedCompareExchange(&lock->words[1], 1, 0) == 0) { lock->held = TRUE; break; }
        DWORD remaining = (DWORD)(until - GetTickCount64());
        if (remaining > 5) break;
        WaitForSingleObject(lock->event, remaining);
    }
    InterlockedDecrement(&lock->words[0]);
    if (!lock->held) { release_game_lock(lock); return FALSE; }
    return TRUE;
}

static BOOL WINAPI on_console(DWORD event) {
    if (event == CTRL_C_EVENT || event == CTRL_BREAK_EVENT || event == CTRL_CLOSE_EVENT || event == CTRL_SHUTDOWN_EVENT) {
        InterlockedExchange(&stopping, 1); return TRUE;
    }
    return FALSE;
}

static BOOL identity(const wchar_t *path, BY_HANDLE_FILE_INFORMATION *information) {
    HANDLE file = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
        NULL, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;
    BOOL okay = GetFileInformationByHandle(file, information);
    CloseHandle(file);
    return okay && !(information->dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT));
}

static BOOL same_file(const BY_HANDLE_FILE_INFORMATION *a, const BY_HANDLE_FILE_INFORMATION *b) {
    return a->dwVolumeSerialNumber == b->dwVolumeSerialNumber && a->nFileIndexHigh == b->nFileIndexHigh && a->nFileIndexLow == b->nFileIndexLow;
}

static void public_path(int index, wchar_t *path) { swprintf(path, MAX_PATH, L"Z:\\dev\\shm\\%ls", maps[index].leaf); }
static void heartbeat_path(int index, wchar_t *path) { swprintf(path, MAX_PATH, L"Z:\\dev\\shm\\.pitcrew-owned-heartbeat.%ls", maps[index].leaf); }

/* A private hardlink survives a crash and proves which public inode we created.
   Never infer ownership merely from a familiar filename or an old PID. */
static BOOL owns_file(int index, const wchar_t *path, const wchar_t *kind) {
    BY_HANDLE_FILE_INFORMATION target, candidate;
    if (!identity(path, &target)) return FALSE;
    wchar_t pattern[MAX_PATH], private_path[MAX_PATH];
    swprintf(pattern, MAX_PATH, L"%ls\\%ls-%d-*.bin", state_dir, kind, index);
    WIN32_FIND_DATAW entry;
    HANDLE search = FindFirstFileW(pattern, &entry);
    if (search == INVALID_HANDLE_VALUE) return FALSE;
    BOOL owned = FALSE;
    do {
        if (entry.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
        swprintf(private_path, MAX_PATH, L"%ls\\%ls", state_dir, entry.cFileName);
        if (identity(private_path, &candidate) && same_file(&target, &candidate)) { owned = TRUE; break; }
    } while (FindNextFileW(search, &entry));
    FindClose(search);
    return owned;
}

static void remove_private(int index, const wchar_t *kind, const wchar_t *keep) {
    wchar_t pattern[MAX_PATH], path[MAX_PATH];
    swprintf(pattern, MAX_PATH, L"%ls\\%ls-%d-*.bin", state_dir, kind, index);
    WIN32_FIND_DATAW entry;
    HANDLE search = FindFirstFileW(pattern, &entry);
    if (search == INVALID_HANDLE_VALUE) return;
    do {
        if (entry.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
        swprintf(path, MAX_PATH, L"%ls\\%ls", state_dir, entry.cFileName);
        if (!keep || wcscmp(path, keep) != 0) DeleteFileW(path);
    } while (FindNextFileW(search, &entry));
    FindClose(search);
}

static void remove_owned(int index) {
    wchar_t path[MAX_PATH]; public_path(index, path);
    if (owns_file(index, path, L"frame")) DeleteFileW(path);
    heartbeat_path(index, path);
    if (owns_file(index, path, L"beat")) DeleteFileW(path);
    remove_private(index, L"frame", NULL); remove_private(index, L"beat", NULL);
}

static void remove_temporaries(void) {
    wchar_t pattern[MAX_PATH], path[MAX_PATH];
    swprintf(pattern, MAX_PATH, L"%ls\\publish*.tmp", state_dir);
    WIN32_FIND_DATAW entry;
    HANDLE search = FindFirstFileW(pattern, &entry);
    if (search == INVALID_HANDLE_VALUE) return;
    do {
        if (entry.dwFileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) continue;
        swprintf(path, MAX_PATH, L"%ls\\%ls", state_dir, entry.cFileName); DeleteFileW(path);
    } while (FindNextFileW(search, &entry));
    FindClose(search);
}

static BOOL write_complete(const wchar_t *path, const BYTE *bytes, SIZE_T size) {
    HANDLE file = CreateFileW(path, GENERIC_WRITE, FILE_SHARE_READ, NULL, CREATE_NEW, FILE_ATTRIBUTE_TEMPORARY, NULL);
    if (file == INVALID_HANDLE_VALUE) return FALSE;
    SIZE_T offset = 0; BOOL okay = TRUE;
    while (offset < size) {
        DWORD written = 0;
        if (!WriteFile(file, bytes + offset, (DWORD)(size - offset), &written, NULL) || !written) { okay = FALSE; break; }
        offset += written;
    }
    if (okay) okay = FlushFileBuffers(file);
    CloseHandle(file); return okay;
}

static BOOL publish(int index, const BYTE *bytes, SIZE_T size) {
    wchar_t target[MAX_PATH], private_path[MAX_PATH], temporary[MAX_PATH], beat[MAX_PATH], private_beat[MAX_PATH], temporary_beat[MAX_PATH];
    public_path(index, target);
    BOOL exists = GetFileAttributesW(target) != INVALID_FILE_ATTRIBUTES;
    if (exists && !owns_file(index, target, L"frame")) {
        fwprintf(stderr, L"Refusing to replace an unowned bridge file: %ls\n", target); return FALSE;
    }
    sequence++;
    heartbeat_path(index, beat);
    BOOL beat_exists = GetFileAttributesW(beat) != INVALID_FILE_ATTRIBUTES;
    if (beat_exists && !owns_file(index, beat, L"beat")) { fwprintf(stderr, L"Refusing an unowned heartbeat: %ls\n", beat); return FALSE; }
    swprintf(private_path, MAX_PATH, L"%ls\\frame-%d-%lu-%llu.bin", state_dir, index, (unsigned long)GetCurrentProcessId(), (unsigned long long)sequence);
    swprintf(temporary, MAX_PATH, L"%ls\\publish-%d-%lu.tmp", state_dir, index, (unsigned long)GetCurrentProcessId());
    swprintf(private_beat, MAX_PATH, L"%ls\\beat-%d-%lu-%llu.bin", state_dir, index, (unsigned long)GetCurrentProcessId(), (unsigned long long)sequence);
    swprintf(temporary_beat, MAX_PATH, L"%ls\\publishbeat-%d-%lu.tmp", state_dir, index, (unsigned long)GetCurrentProcessId());
    BOOL okay = write_complete(private_path, bytes, size);
    BY_HANDLE_FILE_INFORMATION information;
    if (okay) okay = identity(private_path, &information);
    if (okay) {
        ULONGLONG stamp = ((ULONGLONG)information.ftLastWriteTime.dwHighDateTime << 32) | information.ftLastWriteTime.dwLowDateTime;
        char marker[256];
        int length = snprintf(marker, sizeof(marker), "PITCREW-BRIDGE-1\n%ls\n%llu\n%llu\n", owner_key, (unsigned long long)stamp, (unsigned long long)size);
        okay = length > 0 && (size_t)length < sizeof(marker) && write_complete(private_beat, (const BYTE *)marker, (SIZE_T)length);
    }
    /* Publish the opt-in marker first. A crash cannot leave our raw file without a TTL;
       readers briefly retry mismatched pairs instead of accepting them as legacy data. */
    if (okay) okay = CreateHardLinkW(temporary_beat, private_beat, NULL);
    if (okay) okay = MoveFileExW(temporary_beat, beat, MOVEFILE_WRITE_THROUGH | (beat_exists ? MOVEFILE_REPLACE_EXISTING : 0));
    /* Both paths are on /dev/shm. The raw public file is always a complete atomic snapshot. */
    if (okay) okay = CreateHardLinkW(temporary, private_path, NULL);
    if (okay) okay = MoveFileExW(temporary, target, MOVEFILE_WRITE_THROUGH | (exists ? MOVEFILE_REPLACE_EXISTING : 0));
    if (!okay) {
        DWORD error = GetLastError();
        if (owns_file(index, beat, L"beat")) DeleteFileW(beat);
        DeleteFileW(temporary); DeleteFileW(temporary_beat); DeleteFileW(private_path); DeleteFileW(private_beat); SetLastError(error); return FALSE;
    }
    remove_private(index, L"frame", private_path); remove_private(index, L"beat", private_beat);
    return TRUE;
}

static SIZE_T mapped_bytes(const void *view) {
    SIZE_T total = 0;
    for (;;) {
        MEMORY_BASIC_INFORMATION information;
        if (VirtualQuery((const BYTE *)view + total, &information, sizeof(information)) != sizeof(information)) return 0;
        if (information.AllocationBase != view) return total;
        DWORD readable = PAGE_READONLY | PAGE_READWRITE | PAGE_WRITECOPY | PAGE_EXECUTE_READ | PAGE_EXECUTE_READWRITE | PAGE_EXECUTE_WRITECOPY;
        if (information.State != MEM_COMMIT || !(information.Protect & readable) || (information.Protect & (PAGE_GUARD | PAGE_NOACCESS))) return 0;
        if (!information.RegionSize || information.RegionSize > MAX_BYTES - total) return 0;
        total += information.RegionSize;
        if (total == MAX_BYTES) return total;
    }
}

static int copy_map(int index) {
    Map *map = &maps[index];
    HANDLE source = OpenFileMappingW(FILE_MAP_READ, FALSE, map->source);
    if (!source) { remove_owned(index); return 0; }
    const void *view = MapViewOfFile(source, FILE_MAP_READ, 0, 0, 0);
    if (!view) { CloseHandle(source); remove_owned(index); return 0; }
    SIZE_T size = mapped_bytes(view), received;
    BOOL stable = FALSE;
    if (size && size > map->capacity) {
        BYTE *first = realloc(map->first, size);
        if (!first) { UnmapViewOfFile(view); CloseHandle(source); return -1; }
        map->first = first;
        BYTE *second = realloc(map->second, size);
        if (!second) { UnmapViewOfFile(view); CloseHandle(source); return -1; }
        map->second = second; map->capacity = size;
    }
    GameLock lock = { 0 };
    BOOL acquired = wcscmp(map->group, L"lmu") != 0 || enter_game_lock(&lock);
    for (int attempt = 0; size && acquired && attempt < 4; attempt++) {
        if (!ReadProcessMemory(GetCurrentProcess(), view, map->first, size, &received) || received != size) break;
        MemoryBarrier();
        if (!ReadProcessMemory(GetCurrentProcess(), view, map->second, size, &received) || received != size) break;
        if (memcmp(map->first, map->second, size) == 0) { stable = TRUE; break; }
    }
    release_game_lock(&lock);
    /* Do not retain a game's mapping: otherwise the bridge itself keeps the named map
       alive after the game exits and can never detect that its producer disappeared. */
    UnmapViewOfFile(view); CloseHandle(source);
    if (!stable) {
        if (!map->last_frame || GetTickCount64() - map->last_frame > 2000) remove_owned(index);
        return 0;
    }
    if (!publish(index, map->first, size)) return -1;
    map->last_frame = GetTickCount64();
    return 0;
}

int wmain(int argc, wchar_t **argv) {
    const wchar_t *group = L"all", *owner = NULL, *stop_file = NULL;
    BOOL cleanup_only = FALSE;
    DWORD interval = 20;
    for (int i = 1; i < argc; i++) {
        if (i + 1 < argc && wcscmp(argv[i], L"--group") == 0) group = argv[++i];
        else if (i + 1 < argc && wcscmp(argv[i], L"--owner") == 0) owner = argv[++i];
        else if (i + 1 < argc && wcscmp(argv[i], L"--stop-file") == 0) stop_file = argv[++i];
        else if (i + 1 < argc && wcscmp(argv[i], L"--interval-ms") == 0) {
            wchar_t *end = NULL; unsigned long value = wcstoul(argv[++i], &end, 10);
            if (!end || *end || value < 10 || value > 1000) { fputs("Interval must be 10..1000ms.\n", stderr); return 2; }
            interval = (DWORD)value;
        }
        else if (wcscmp(argv[i], L"--cleanup-only") == 0) cleanup_only = TRUE;
        else { fputs("Usage: pitcrew-proton-bridge.exe --owner OWNER_SHA256 [--group all|ams2|ac|acr|acevo|lmu|rr] [--stop-file PATH] [--interval-ms 20] [--cleanup-only]\n", stderr); return 2; }
    }
    if (!owner || wcslen(owner) != 64) { fputs("A stable 64-hex owner key is required.\n", stderr); return 2; }
    for (int i = 0; i < 64; i++) if (!((owner[i] >= L'0' && owner[i] <= L'9') || (owner[i] >= L'a' && owner[i] <= L'f'))) return 2;
    wcscpy(owner_key, owner);
    if (wcscmp(group, L"acr") == 0) group = L"ac";
    BOOL known = wcscmp(group, L"all") == 0;
    for (int i = 0; i < MAPS; i++) if (wcscmp(group, maps[i].group) == 0) known = TRUE;
    if (!known) return 2;
    wchar_t mutex_name[120]; swprintf(mutex_name, 120, L"Local\\PitCrewTelemetryBridge-%ls", owner);
    HANDLE mutex = CreateMutexW(NULL, FALSE, mutex_name);
    if (!mutex) return 3;
    DWORD acquired = WaitForSingleObject(mutex, 0);
    if (acquired != WAIT_OBJECT_0 && acquired != WAIT_ABANDONED) { CloseHandle(mutex); fputs("This prefix already has a bridge.\n", stderr); return 3; }
    swprintf(state_dir, MAX_PATH, L"Z:\\dev\\shm\\.pitcrew-bridge-%ls", owner);
    if (!CreateDirectoryW(state_dir, NULL) && GetLastError() != ERROR_ALREADY_EXISTS) { CloseHandle(mutex); return 3; }
    DWORD attributes = GetFileAttributesW(state_dir);
    if (attributes == INVALID_FILE_ATTRIBUTES || !(attributes & FILE_ATTRIBUTE_DIRECTORY) || (attributes & FILE_ATTRIBUTE_REPARSE_POINT)) { CloseHandle(mutex); return 3; }
    SetConsoleCtrlHandler(on_console, TRUE);
    remove_temporaries();
    for (int i = 0; i < MAPS; i++) remove_owned(i);
    fputs("PitCrew telemetry bridge ready; waiting for mappings in this Wine prefix.\n", stdout); fflush(stdout);
    int result = 0;
    while (!cleanup_only && !InterlockedCompareExchange(&stopping, 0, 0) && (!stop_file || GetFileAttributesW(stop_file) == INVALID_FILE_ATTRIBUTES)) {
        for (int i = 0; i < MAPS; i++) {
            if (wcscmp(group, L"all") != 0 && wcscmp(group, maps[i].group) != 0) continue;
            if (copy_map(i) < 0) { fprintf(stderr, "Bridge publish failed (Win32 error %lu).\n", (unsigned long)GetLastError()); result = 4; break; }
        }
        if (result) break;
        Sleep(interval);
    }
    for (int i = 0; i < MAPS; i++) { remove_owned(i); free(maps[i].first); free(maps[i].second); }
    remove_temporaries();
    RemoveDirectoryW(state_dir);
    ReleaseMutex(mutex); CloseHandle(mutex);
    return result;
}
