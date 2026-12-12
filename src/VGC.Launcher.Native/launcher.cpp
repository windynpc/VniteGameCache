#define WIN32_LEAN_AND_MEAN
#define UNICODE
#define _WIN32_WINNT 0x0A00
#include <windows.h>
#include <strsafe.h>

namespace {
constexpr size_t cap = 32768;
wchar_t root[cap], directory[cap], image[cap], commandLine[cap];

bool hex(wchar_t c) { return (c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f'); }

bool canonical(const wchar_t* id) {
    if (lstrlenW(id) != 36) return false;
    for (int i = 0; i < 36; ++i) {
        if (i == 8 || i == 13 || i == 18 || i == 23) {
            if (id[i] != L'-') return false;
        } else if (!hex(id[i])) return false;
    }
    return lstrcmpW(id, L"00000000-0000-0000-0000-000000000000") != 0;
}

bool regular(const wchar_t* name, bool folder) {
    const DWORD flags = GetFileAttributesW(name);
    return flags != INVALID_FILE_ATTRIBUTES && !(flags & FILE_ATTRIBUTE_REPARSE_POINT) &&
        ((flags & FILE_ATTRIBUTE_DIRECTORY) != 0) == folder;
}

// Only compact ASCII {"build":"<sha256>"} can select a release under this installation.
bool resolve() {
    const DWORD length = GetModuleFileNameW(nullptr, root, ARRAYSIZE(root));
    if (!length || length >= cap) return false;
    auto file = wcsrchr(root, L'\\');
    if (!file) return false;
    *file = 0;
    auto parent = wcsrchr(root, L'\\');
    if (!parent || !canonical(parent + 1) || !regular(root, true)) return false;
    wchar_t id[37];
    if (FAILED(StringCchCopyW(id, ARRAYSIZE(id), parent + 1))) return false;
    *parent = 0;
    auto launchers = wcsrchr(root, L'\\');
    if (!launchers || lstrcmpiW(launchers + 1, L"launchers-v2") || !regular(root, true)) return false;
    *launchers = 0;
    if (!regular(root, true) || FAILED(StringCchCatW(root, cap, L"\\runtime")) || !regular(root, true)) return false;
    if (FAILED(StringCchPrintfW(image, cap, L"%s\\current.json", root)) || !regular(image, false)) return false;
    HANDLE pointer = CreateFileW(image, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_DELETE,
        nullptr, OPEN_EXISTING, FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    if (pointer == INVALID_HANDLE_VALUE) return false;
    char data[77]{};
    DWORD count = 0;
    const BOOL read = ReadFile(pointer, data, sizeof(data), &count, nullptr);
    CloseHandle(pointer);
    if (!read || count != 76 || memcmp(data, "{\"build\":\"", 10) || memcmp(data + 74, "\"}", 2)) return false;
    wchar_t build[65]{};
    for (int i = 0; i < 64; ++i) {
        if (!hex(data[10 + i])) return false;
        build[i] = data[10 + i];
    }
    if (FAILED(StringCchCatW(root, cap, L"\\releases")) || !regular(root, true) ||
        FAILED(StringCchPrintfW(directory, cap, L"%s\\%s", root, build)) || !regular(directory, true) ||
        FAILED(StringCchPrintfW(image, cap, L"%s\\VniteGameCache.Wrapper.exe", directory)) ||
        !regular(image, false)) return false;
    return SUCCEEDED(StringCchPrintfW(commandLine, cap, L"\"%s\" --game-id=%s", image, id));
}

DWORD supervise(HANDLE job) {
    JOBOBJECT_EXTENDED_LIMIT_INFORMATION limits{};
    limits.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
    if (!SetInformationJobObject(job, JobObjectExtendedLimitInformation, &limits, sizeof(limits))) return GetLastError();
    SIZE_T size = 0;
    InitializeProcThreadAttributeList(nullptr, 1, 0, &size);
    auto attrs = static_cast<LPPROC_THREAD_ATTRIBUTE_LIST>(HeapAlloc(GetProcessHeap(), 0, size));
    if (!attrs) return ERROR_NOT_ENOUGH_MEMORY;
    DWORD result = ERROR_GEN_FAILURE;
    if (InitializeProcThreadAttributeList(attrs, 1, 0, &size)) {
        // Atomic assignment prevents orphaning a child even if the launcher dies during creation.
        if (UpdateProcThreadAttribute(attrs, 0, PROC_THREAD_ATTRIBUTE_JOB_LIST, &job, sizeof(job), nullptr, nullptr)) {
            STARTUPINFOEXW startup{};
            startup.StartupInfo.cb = sizeof(startup);
            startup.lpAttributeList = attrs;
            PROCESS_INFORMATION child{};
            if (CreateProcessW(image, commandLine, nullptr, nullptr, FALSE,
                    EXTENDED_STARTUPINFO_PRESENT | CREATE_NO_WINDOW, nullptr, directory, &startup.StartupInfo, &child)) {
                CloseHandle(child.hThread);
                if (WaitForSingleObject(child.hProcess, INFINITE) != WAIT_OBJECT_0 ||
                    !GetExitCodeProcess(child.hProcess, &result)) result = GetLastError();
                CloseHandle(child.hProcess);
            } else result = GetLastError();
        } else result = GetLastError();
        DeleteProcThreadAttributeList(attrs);
    } else result = GetLastError();
    HeapFree(GetProcessHeap(), 0, attrs);
    return result;
}
}

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    if (!resolve()) return ERROR_INVALID_DATA;
    HANDLE job = CreateJobObjectW(nullptr, nullptr);
    if (!job) return static_cast<int>(GetLastError());
    const DWORD result = supervise(job);
    CloseHandle(job);
    return static_cast<int>(result);
}
