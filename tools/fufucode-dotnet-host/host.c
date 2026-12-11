/* Fufucode shared-runtime .NET host (in-process via hostfxr_main_startupinfo).
 *
 * Layered layout: CLI (bottom layer) owns cli\dotnet; App and FUI share ..\cli\dotnet.
 * Runtime resolution priority:
 *   1. FUFUCODE_DOTNET_ROOT (explicit override, if it contains host\fxr)
 *   2. <exeDir>\dotnet       (CLI host under cli\)
 *   3. <parentDir>\cli\dotnet (App under app\ and FUI under fui\)
 *   4. DOTNET_ROOT / DOTNET_ROOT_X64 / Registry / %ProgramFiles%\dotnet (slim/dev fallback)
 *
 * Compile-time options:
 *   FUFUCODE_TARGET_DLL              wide literal, e.g. L"Fufucode.Cli.dll"
 *   FUFUCODE_GUI_HOST                WinMain GUI subsystem (Fufucode.App.exe)
 *   FUFUCODE_ALLOW_CURRENT_POINTER   read <exeDir>\current.txt -> versions\<id>\<target>.dll
 *
 * Compiles cleanly with both MSVC (cl.exe) and MinGW (gcc -municode).
 */
#define _CRT_SECURE_NO_WARNINGS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <wchar.h>

#ifndef FUFUCODE_TARGET_DLL
#define FUFUCODE_TARGET_DLL L"Fufucode.Cli.dll"
#endif

typedef int32_t (__cdecl *hostfxr_main_startupinfo_fn)(
    int argc,
    const wchar_t **argv,
    const wchar_t *host_path,
    const wchar_t *dotnet_root,
    const wchar_t *app_path);

static int file_exists_w(const wchar_t *path) {
    DWORD attr = GetFileAttributesW(path);
    return attr != INVALID_FILE_ATTRIBUTES && !(attr & FILE_ATTRIBUTE_DIRECTORY);
}

static int dir_exists_w(const wchar_t *path) {
    DWORD attr = GetFileAttributesW(path);
    return attr != INVALID_FILE_ATTRIBUTES && (attr & FILE_ATTRIBUTE_DIRECTORY);
}

static void show_error(const wchar_t *msg) {
#ifdef FUFUCODE_GUI_HOST
    MessageBoxW(NULL, msg, L"Fufucode", MB_ICONERROR | MB_OK);
#else
    fwprintf(stderr, L"fufucode: %ls\n", msg);
#endif
}

/* Optional install-root data-root.txt marker (used by side-by-side test channel installs). */
static void apply_package_data_root(const wchar_t *exeDir) {
    wchar_t existing[8];
    if (GetEnvironmentVariableW(L"FUFUCODE_DATA_ROOT", existing, 8) > 0) return;

    wchar_t parentDir[4096];
    wcsncpy(parentDir, exeDir, sizeof(parentDir) / sizeof(parentDir[0]) - 1);
    parentDir[sizeof(parentDir) / sizeof(parentDir[0]) - 1] = L'\0';
    wchar_t *slash = wcsrchr(parentDir, L'\\');
    if (!slash || slash <= parentDir + 2) return;
    *slash = L'\0';

    wchar_t marker[4096];
    if (_snwprintf(marker, sizeof(marker) / sizeof(marker[0]), L"%ls\\data-root.txt", parentDir) <= 0) return;
    FILE *file = _wfopen(marker, L"rb");
    if (!file) return;

    char value[1024];
    size_t read = fread(value, 1, sizeof(value) - 1, file);
    fclose(file);
    value[read] = '\0';

    char *start = value;
    if (read >= 3 && (unsigned char)start[0] == 0xEF && (unsigned char)start[1] == 0xBB && (unsigned char)start[2] == 0xBF)
        start += 3;
    while (*start == ' ' || *start == '\t' || *start == '\r' || *start == '\n') start++;
    char *end = start + strlen(start);
    while (end > start && (end[-1] == ' ' || end[-1] == '\t' || end[-1] == '\r' || end[-1] == '\n')) end--;
    *end = '\0';
    if (*start == '\0') return;

    wchar_t wval[1024];
    if (MultiByteToWideChar(CP_UTF8, 0, start, -1, wval, (int)(sizeof(wval) / sizeof(wval[0]))) <= 0) return;

    wchar_t expanded[4096];
    if (wval[1] != L':' && wval[0] != L'\\') {
        wchar_t localAppData[2048];
        DWORD n = GetEnvironmentVariableW(L"LOCALAPPDATA", localAppData, (DWORD)(sizeof(localAppData) / sizeof(localAppData[0])));
        if (n == 0 || n >= sizeof(localAppData) / sizeof(localAppData[0])) return;
        if (_snwprintf(expanded, sizeof(expanded) / sizeof(expanded[0]), L"%ls\\%ls", localAppData, wval) <= 0) return;
    } else {
        if (_snwprintf(expanded, sizeof(expanded) / sizeof(expanded[0]), L"%ls", wval) <= 0) return;
    }
    SetEnvironmentVariableW(L"FUFUCODE_DATA_ROOT", expanded);
}

static void parse_semver_prefix(const wchar_t *s, int out[4]) {
    out[0] = out[1] = out[2] = out[3] = 0;
    int idx = 0;
    const wchar_t *p = s;
    while (*p && idx < 4) {
        if (*p < L'0' || *p > L'9') break;
        int val = 0;
        while (*p >= L'0' && *p <= L'9') {
            val = val * 10 + (*p - L'0');
            p++;
        }
        out[idx++] = val;
        if (*p == L'.') p++;
        else break;
    }
}

static int compare_version_names(const wchar_t *a, const wchar_t *b) {
    int va[4], vb[4];
    parse_semver_prefix(a, va);
    parse_semver_prefix(b, vb);
    for (int i = 0; i < 4; i++) {
        if (va[i] != vb[i]) return va[i] > vb[i] ? 1 : -1;
    }
    int aPre = wcschr(a, L'-') != NULL;
    int bPre = wcschr(b, L'-') != NULL;
    if (aPre != bPre) return aPre ? -1 : 1;
    return wcscmp(a, b);
}

static int find_hostfxr_in_root(const wchar_t *dotnetRoot, wchar_t *hostfxrOut, size_t hostfxrCap) {
    if (!dotnetRoot || !*dotnetRoot || !dir_exists_w(dotnetRoot)) return 0;

    wchar_t pattern[4096];
    if (_snwprintf(pattern, sizeof(pattern) / sizeof(pattern[0]), L"%ls\\host\\fxr\\*", dotnetRoot) <= 0)
        return 0;

    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pattern, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;

    wchar_t bestName[256] = {0};
    wchar_t bestPath[4096] = {0};
    do {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) continue;
        if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;

        wchar_t candidate[4096];
        if (_snwprintf(candidate, sizeof(candidate) / sizeof(candidate[0]),
                       L"%ls\\host\\fxr\\%ls\\hostfxr.dll", dotnetRoot, fd.cFileName) <= 0)
            continue;
        if (!file_exists_w(candidate)) continue;

        if (!bestName[0] || compare_version_names(fd.cFileName, bestName) > 0) {
            wcsncpy(bestName, fd.cFileName, sizeof(bestName) / sizeof(bestName[0]) - 1);
            bestName[sizeof(bestName) / sizeof(bestName[0]) - 1] = L'\0';
            wcsncpy(bestPath, candidate, sizeof(bestPath) / sizeof(bestPath[0]) - 1);
            bestPath[sizeof(bestPath) / sizeof(bestPath[0]) - 1] = L'\0';
        }
    } while (FindNextFileW(h, &fd));
    FindClose(h);

    if (!bestPath[0]) return 0;
    if (wcslen(bestPath) >= hostfxrCap) return 0;
    wcscpy(hostfxrOut, bestPath);
    return 1;
}

static int try_candidate_root(const wchar_t *candidate,
                              wchar_t *dotnetRootOut, size_t rootCap,
                              wchar_t *hostfxrOut, size_t fxrCap) {
    if (!candidate || !*candidate) return 0;
    if (!find_hostfxr_in_root(candidate, hostfxrOut, fxrCap)) return 0;
    if (wcslen(candidate) >= rootCap) return 0;
    wcscpy(dotnetRootOut, candidate);
    return 1;
}

static int resolve_dotnet_runtime(const wchar_t *exeDir,
                                  wchar_t *dotnetRootOut, size_t rootCap,
                                  wchar_t *hostfxrOut, size_t fxrCap) {
    wchar_t buf[4096];

    /* 1. Explicit FUFUCODE_DOTNET_ROOT override */
    if (GetEnvironmentVariableW(L"FUFUCODE_DOTNET_ROOT", buf, (DWORD)(sizeof(buf) / sizeof(buf[0]))) > 0) {
        if (try_candidate_root(buf, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
    }

    /* 2. <exeDir>\dotnet (CLI owns its runtime under cli\dotnet) */
    if (_snwprintf(buf, sizeof(buf) / sizeof(buf[0]), L"%ls\\dotnet", exeDir) > 0) {
        if (try_candidate_root(buf, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
    }

    /* 3. <parentDir>\cli\dotnet (App and FUI share the CLI layer's runtime) */
    wchar_t parentDir[4096];
    wcsncpy(parentDir, exeDir, sizeof(parentDir) / sizeof(parentDir[0]) - 1);
    parentDir[sizeof(parentDir) / sizeof(parentDir[0]) - 1] = L'\0';
    wchar_t *slash = wcsrchr(parentDir, L'\\');
    if (slash && slash > parentDir + 2) {
        *slash = L'\0';
        if (_snwprintf(buf, sizeof(buf) / sizeof(buf[0]), L"%ls\\cli\\dotnet", parentDir) > 0) {
            if (try_candidate_root(buf, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
        }
    }

    /* 4. Slim / framework-dependent fallback */
    if (GetEnvironmentVariableW(L"DOTNET_ROOT", buf, (DWORD)(sizeof(buf) / sizeof(buf[0]))) > 0) {
        if (try_candidate_root(buf, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
    }
    if (GetEnvironmentVariableW(L"DOTNET_ROOT_X64", buf, (DWORD)(sizeof(buf) / sizeof(buf[0]))) > 0) {
        if (try_candidate_root(buf, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
    }

    HKEY key = NULL;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE,
                      L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64",
                      0, KEY_READ | KEY_WOW64_32KEY, &key) == ERROR_SUCCESS ||
        RegOpenKeyExW(HKEY_LOCAL_MACHINE,
                      L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64",
                      0, KEY_READ | KEY_WOW64_64KEY, &key) == ERROR_SUCCESS) {
        DWORD type = 0;
        DWORD bytes = sizeof(buf);
        if (RegQueryValueExW(key, L"InstallLocation", NULL, &type, (LPBYTE)buf, &bytes) == ERROR_SUCCESS &&
            (type == REG_SZ || type == REG_EXPAND_SZ)) {
            RegCloseKey(key);
            if (try_candidate_root(buf, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
        } else {
            RegCloseKey(key);
        }
    }

    if (GetEnvironmentVariableW(L"ProgramFiles", buf, (DWORD)(sizeof(buf) / sizeof(buf[0]))) > 0) {
        wchar_t pfDotnet[4096];
        if (_snwprintf(pfDotnet, sizeof(pfDotnet) / sizeof(pfDotnet[0]), L"%ls\\dotnet", buf) > 0) {
            if (try_candidate_root(pfDotnet, dotnetRootOut, rootCap, hostfxrOut, fxrCap)) return 1;
        }
    }

    return 0;
}

static int resolve_target_dll(const wchar_t *exeDir, wchar_t *dllOut, size_t dllCap) {
#ifdef FUFUCODE_ALLOW_CURRENT_POINTER
    wchar_t ptrPath[4096];
    if (_snwprintf(ptrPath, sizeof(ptrPath) / sizeof(ptrPath[0]), L"%ls\\current.txt", exeDir) > 0) {
        FILE *f = _wfopen(ptrPath, L"rb");
        if (f) {
            char raw[1024];
            size_t n = fread(raw, 1, sizeof(raw) - 1, f);
            fclose(f);
            raw[n] = '\0';
            char *s = raw;
            if (n >= 3 && (unsigned char)s[0] == 0xEF && (unsigned char)s[1] == 0xBB && (unsigned char)s[2] == 0xBF)
                s += 3;
            while (*s == ' ' || *s == '\t' || *s == '\r' || *s == '\n') s++;
            char *e = s + strlen(s);
            while (e > s && (e[-1] == ' ' || e[-1] == '\t' || e[-1] == '\r' || e[-1] == '\n')) e--;
            *e = '\0';
            /* Require a relative path inside exeDir with no traversal or drive spec. */
            if (*s && strstr(s, "..") == NULL && strchr(s, ':') == NULL && s[0] != '\\' && s[0] != '/') {
                wchar_t rel[1024];
                int wlen = MultiByteToWideChar(CP_UTF8, 0, s, -1, rel, (int)(sizeof(rel) / sizeof(rel[0])));
                if (wlen > 0) {
                    for (wchar_t *p = rel; *p; p++) if (*p == L'/') *p = L'\\';
                    if (_snwprintf(dllOut, dllCap, L"%ls\\%ls", exeDir, rel) > 0 && file_exists_w(dllOut)) {
                        return 1;
                    }
                }
            }
        }
    }
#endif
    if (_snwprintf(dllOut, dllCap, L"%ls\\%ls", exeDir, FUFUCODE_TARGET_DLL) <= 0) return 0;
    return file_exists_w(dllOut);
}

static int run_host(int argc, const wchar_t **argv) {
    wchar_t exePath[4096];
    DWORD len = GetModuleFileNameW(NULL, exePath, (DWORD)(sizeof(exePath) / sizeof(exePath[0])));
    if (len == 0 || len >= sizeof(exePath) / sizeof(exePath[0])) {
        show_error(L"Failed to resolve executable path.");
        return 1;
    }

    wchar_t exeDir[4096];
    wcscpy(exeDir, exePath);
    wchar_t *slash = wcsrchr(exeDir, L'\\');
    if (!slash) {
        show_error(L"Failed to resolve executable directory.");
        return 1;
    }
    *slash = L'\0';

    apply_package_data_root(exeDir);

    wchar_t appDll[4096];
    if (!resolve_target_dll(exeDir, appDll, sizeof(appDll) / sizeof(appDll[0]))) {
        wchar_t msg[4608];
        _snwprintf(msg, sizeof(msg) / sizeof(msg[0]),
                   L"Managed entry assembly not found next to %ls (%ls).", exePath, FUFUCODE_TARGET_DLL);
        show_error(msg);
        return 1;
    }

    wchar_t dotnetRoot[4096];
    wchar_t hostfxrPath[4096];
    if (!resolve_dotnet_runtime(exeDir, dotnetRoot, sizeof(dotnetRoot) / sizeof(dotnetRoot[0]),
                                hostfxrPath, sizeof(hostfxrPath) / sizeof(hostfxrPath[0]))) {
        show_error(L"Unable to locate the shared .NET 11 runtime (expected cli\\dotnet or a system .NET 11 install).");
        return 1;
    }

    HMODULE lib = LoadLibraryExW(hostfxrPath, NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!lib) {
        wchar_t msg[4608];
        _snwprintf(msg, sizeof(msg) / sizeof(msg[0]),
                   L"Failed to load hostfxr.dll from %ls (Win32 error %lu).", hostfxrPath, GetLastError());
        show_error(msg);
        return 1;
    }

    hostfxr_main_startupinfo_fn mainFn =
        (hostfxr_main_startupinfo_fn)GetProcAddress(lib, "hostfxr_main_startupinfo");
    if (!mainFn) {
        show_error(L"hostfxr.dll does not export hostfxr_main_startupinfo.");
        FreeLibrary(lib);
        return 1;
    }

    int rc = mainFn(argc, argv, exePath, dotnetRoot, appDll);
    FreeLibrary(lib);
    return rc;
}

#ifdef FUFUCODE_GUI_HOST
int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, LPWSTR lpCmdLine, int nShow) {
    (void)hInst; (void)hPrev; (void)lpCmdLine; (void)nShow;
    int argc = 0;
    LPWSTR *wargv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!wargv) return 1;
    int rc = run_host(argc, (const wchar_t **)wargv);
    LocalFree(wargv);
    return rc;
}
#else
int wmain(int argc, wchar_t **argv) {
    return run_host(argc, (const wchar_t **)argv);
}
#endif
