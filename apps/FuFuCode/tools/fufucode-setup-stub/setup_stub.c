/* FuFuCode native Windows SFX Installer & Unlocked Uninstaller stub.
 *
 * Build roles:
 *   -DFUFUCODE_SETUP_SFX       Single-file installer (FuFuCode-Native-Setup.exe / Slim)
 *                              Format: [Stub PE] + [FuFuCodeNative.zip] + [SetupOverlay.zip] + [48B FFSFX001 Trailer]
 *   -DFUFUCODE_UNINSTALL_STUB  Unlocked uninstaller (<InstallDir>\Uninstall.exe)
 *                              Copies itself + setup/ + optional cli/dotnet/ to %TEMP% and relaunches
 *                              so <InstallDir> can be deleted cleanly with zero locked files.
 *
 * Compiles cleanly with both MSVC (cl.exe /W3 /WX) and MinGW (gcc -O2 -municode).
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

#ifdef FUFUCODE_SETUP_SFX
#include "zip_inflate.h"
#endif

typedef int32_t (__cdecl *hostfxr_main_startupinfo_fn)(
    int argc,
    const wchar_t **argv,
    const wchar_t *host_path,
    const wchar_t *dotnet_root,
    const wchar_t *app_path);

static int file_exists_w(const wchar_t *path) {
    DWORD a = GetFileAttributesW(path);
    return a != INVALID_FILE_ATTRIBUTES && !(a & FILE_ATTRIBUTE_DIRECTORY);
}

static int dir_exists_w(const wchar_t *path) {
    DWORD a = GetFileAttributesW(path);
    return a != INVALID_FILE_ATTRIBUTES && (a & FILE_ATTRIBUTE_DIRECTORY);
}

static int is_quiet_mode(int argc, const wchar_t **argv) {
    for (int i = 1; i < argc; i++) {
        if (_wcsicmp(argv[i], L"--silent") == 0 ||
            _wcsicmp(argv[i], L"/SILENT") == 0 ||
            _wcsicmp(argv[i], L"/VERYSILENT") == 0 ||
            _wcsicmp(argv[i], L"--very-silent") == 0 ||
            _wcsicmp(argv[i], L"--selftest-headless") == 0)
            return 1;
    }
    return 0;
}

static void report_error(int quiet, const wchar_t *msg) {
    if (quiet) {
        fwprintf(stderr, L"FuFuCode Setup: %ls\n", msg);
    } else {
        MessageBoxW(NULL, msg, L"FuFuCode Setup", MB_ICONERROR | MB_OK);
    }
}

/* ==================== hostfxr Discovery (shared logic with host.c) ==================== */

static void parse_semver_prefix(const wchar_t *s, int out[4]) {
    out[0] = out[1] = out[2] = out[3] = 0;
    int idx = 0;
    const wchar_t *p = s;
    while (*p && idx < 4) {
        if (*p < L'0' || *p > L'9') break;
        int val = 0;
        while (*p >= L'0' && *p <= L'9') { val = val * 10 + (*p - L'0'); p++; }
        out[idx++] = val;
        if (*p == L'.') p++; else break;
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

static int find_hostfxr_in_root(const wchar_t *dotnetRoot, wchar_t *hostfxrOut, size_t cap) {
    if (!dotnetRoot || !*dotnetRoot || !dir_exists_w(dotnetRoot)) return 0;
    wchar_t pattern[4096];
    if (_snwprintf(pattern, 4096, L"%ls\\host\\fxr\\*", dotnetRoot) <= 0) return 0;

    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pattern, &fd);
    if (h == INVALID_HANDLE_VALUE) return 0;

    wchar_t bestName[256] = {0};
    wchar_t bestPath[4096] = {0};
    do {
        if (!(fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY)) continue;
        if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;
        wchar_t cand[4096];
        if (_snwprintf(cand, 4096, L"%ls\\host\\fxr\\%ls\\hostfxr.dll", dotnetRoot, fd.cFileName) <= 0) continue;
        if (!file_exists_w(cand)) continue;
        if (!bestName[0] || compare_version_names(fd.cFileName, bestName) > 0) {
            wcsncpy(bestName, fd.cFileName, 255);
            wcsncpy(bestPath, cand, 4095);
        }
    } while (FindNextFileW(h, &fd));
    FindClose(h);

    if (!bestPath[0] || wcslen(bestPath) >= cap) return 0;
    wcscpy(hostfxrOut, bestPath);
    return 1;
}

static int try_root(const wchar_t *cand, wchar_t *rootOut, size_t rootCap, wchar_t *fxrOut, size_t fxrCap) {
    if (!cand || !*cand) return 0;
    if (!find_hostfxr_in_root(cand, fxrOut, fxrCap)) return 0;
    if (wcslen(cand) >= rootCap) return 0;
    wcscpy(rootOut, cand);
    return 1;
}

static int resolve_system_dotnet(wchar_t *rootOut, size_t rootCap, wchar_t *fxrOut, size_t fxrCap) {
    wchar_t buf[4096];
    if (GetEnvironmentVariableW(L"FUFUCODE_DOTNET_ROOT", buf, 4096) > 0 && try_root(buf, rootOut, rootCap, fxrOut, fxrCap)) return 1;
    if (GetEnvironmentVariableW(L"DOTNET_ROOT", buf, 4096) > 0 && try_root(buf, rootOut, rootCap, fxrOut, fxrCap)) return 1;
    if (GetEnvironmentVariableW(L"DOTNET_ROOT_X64", buf, 4096) > 0 && try_root(buf, rootOut, rootCap, fxrOut, fxrCap)) return 1;

    HKEY key = NULL;
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64", 0, KEY_READ | KEY_WOW64_32KEY, &key) == ERROR_SUCCESS ||
        RegOpenKeyExW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64", 0, KEY_READ | KEY_WOW64_64KEY, &key) == ERROR_SUCCESS) {
        DWORD type = 0, bytes = sizeof(buf);
        if (RegQueryValueExW(key, L"InstallLocation", NULL, &type, (LPBYTE)buf, &bytes) == ERROR_SUCCESS &&
            (type == REG_SZ || type == REG_EXPAND_SZ)) {
            RegCloseKey(key);
            if (try_root(buf, rootOut, rootCap, fxrOut, fxrCap)) return 1;
        } else {
            RegCloseKey(key);
        }
    }

    if (GetEnvironmentVariableW(L"ProgramFiles", buf, 4096) > 0) {
        wchar_t pf[4096];
        if (_snwprintf(pf, 4096, L"%ls\\dotnet", buf) > 0 && try_root(pf, rootOut, rootCap, fxrOut, fxrCap)) return 1;
    }
    return 0;
}

/* ==================== Filesystem & Command-Line Helpers ==================== */

static void delete_tree_w(const wchar_t *dirPath) {
    wchar_t pattern[4096];
    if (_snwprintf(pattern, 4096, L"%ls\\*", dirPath) <= 0) return;

    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pattern, &fd);
    if (h != INVALID_HANDLE_VALUE) {
        do {
            if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;
            wchar_t child[4096];
            if (_snwprintf(child, 4096, L"%ls\\%ls", dirPath, fd.cFileName) <= 0) continue;
            if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
                delete_tree_w(child);
            } else {
                SetFileAttributesW(child, FILE_ATTRIBUTE_NORMAL);
                DeleteFileW(child);
            }
        } while (FindNextFileW(h, &fd));
        FindClose(h);
    }
    SetFileAttributesW(dirPath, FILE_ATTRIBUTE_NORMAL);
    RemoveDirectoryW(dirPath);
}

#ifdef FUFUCODE_UNINSTALL_STUB
static int copy_tree_w(const wchar_t *srcDir, const wchar_t *dstDir) {
    CreateDirectoryW(dstDir, NULL);
    wchar_t pattern[4096];
    if (_snwprintf(pattern, 4096, L"%ls\\*", srcDir) <= 0) return 0;

    WIN32_FIND_DATAW fd;
    HANDLE h = FindFirstFileW(pattern, &fd);
    if (h == INVALID_HANDLE_VALUE) return 1;

    int ok = 1;
    do {
        if (wcscmp(fd.cFileName, L".") == 0 || wcscmp(fd.cFileName, L"..") == 0) continue;
        wchar_t s[4096], d[4096];
        if (_snwprintf(s, 4096, L"%ls\\%ls", srcDir, fd.cFileName) <= 0 ||
            _snwprintf(d, 4096, L"%ls\\%ls", dstDir, fd.cFileName) <= 0) { ok = 0; break; }
        if (fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) {
            if (!copy_tree_w(s, d)) { ok = 0; break; }
        } else {
            if (!CopyFileW(s, d, FALSE)) { ok = 0; break; }
        }
    } while (FindNextFileW(h, &fd));
    FindClose(h);
    return ok;
}
#endif

static void append_quoted_arg(wchar_t *dst, size_t cap, const wchar_t *arg) {
    size_t len = wcslen(dst);
    if (len > 0 && len + 1 < cap) { dst[len++] = L' '; dst[len] = L'\0'; }
    if (len + 1 < cap) { dst[len++] = L'"'; dst[len] = L'\0'; }

    size_t bsCount = 0;
    for (const wchar_t *p = arg; *p; p++) {
        if (*p == L'\\') {
            bsCount++;
        } else if (*p == L'"') {
            for (size_t k = 0; k < bsCount * 2 + 1 && len + 1 < cap; k++) dst[len++] = L'\\';
            if (len + 1 < cap) dst[len++] = L'"';
            bsCount = 0;
        } else {
            for (size_t k = 0; k < bsCount && len + 1 < cap; k++) dst[len++] = L'\\';
            bsCount = 0;
            if (len + 1 < cap) dst[len++] = *p;
        }
    }
    for (size_t k = 0; k < bsCount * 2 && len + 1 < cap; k++) dst[len++] = L'\\';
    if (len + 1 < cap) { dst[len++] = L'"'; dst[len] = L'\0'; }
}

static int run_managed_host(const wchar_t *exePath, const wchar_t *dotnetRoot, const wchar_t *appDll,
                            int appArgc, const wchar_t **appArgv, int quiet) {
    wchar_t fxrPath[4096];
    if (!find_hostfxr_in_root(dotnetRoot, fxrPath, 4096)) {
        report_error(quiet, L"Unable to locate hostfxr.dll inside the .NET 11 runtime.");
        return 1;
    }

    HMODULE lib = LoadLibraryExW(fxrPath, NULL, LOAD_WITH_ALTERED_SEARCH_PATH);
    if (!lib) {
        report_error(quiet, L"Failed to load hostfxr.dll.");
        return 1;
    }

    hostfxr_main_startupinfo_fn mainFn =
        (hostfxr_main_startupinfo_fn)GetProcAddress(lib, "hostfxr_main_startupinfo");
    if (!mainFn) {
        FreeLibrary(lib);
        report_error(quiet, L"hostfxr.dll does not export hostfxr_main_startupinfo.");
        return 1;
    }

    int totalArgc = appArgc + 2;
    const wchar_t **fxrArgv = (const wchar_t **)malloc((size_t)totalArgc * sizeof(wchar_t *));
    if (!fxrArgv) { FreeLibrary(lib); return 1; }
    fxrArgv[0] = exePath;
    fxrArgv[1] = appDll;
    for (int i = 0; i < appArgc; i++) fxrArgv[i + 2] = appArgv[i];

    int rc = mainFn(totalArgc, fxrArgv, exePath, dotnetRoot, appDll);
    free(fxrArgv);
    FreeLibrary(lib);
    return rc;
}

static int spawn_and_wait(const wchar_t *exePath, wchar_t *cmdLine, DWORD *exitCodeOut) {
    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    ZeroMemory(&pi, sizeof(pi));
    si.cb = sizeof(si);

    /* Inherit standard handles if redirected (enables silent/headless stdout capture). */
    HANDLE hOut = GetStdHandle(STD_OUTPUT_HANDLE);
    HANDLE hErr = GetStdHandle(STD_ERROR_HANDLE);
    BOOL inherit = (hOut != NULL && hOut != INVALID_HANDLE_VALUE) || (hErr != NULL && hErr != INVALID_HANDLE_VALUE);

    if (!CreateProcessW(exePath, cmdLine, NULL, NULL, inherit, 0, NULL, NULL, &si, &pi))
        return 0;

    WaitForSingleObject(pi.hProcess, INFINITE);
    DWORD code = 1;
    GetExitCodeProcess(pi.hProcess, &code);
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    if (exitCodeOut) *exitCodeOut = code;
    return 1;
}

#ifdef FUFUCODE_SETUP_SFX
/* ==================== Mode A: Single-File SFX Installer ==================== */

static int run_sfx_mode(const wchar_t *exePath, int argc, const wchar_t **argv, int quiet) {
    HANDLE hSelf = CreateFileW(exePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                               NULL, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, NULL);
    if (hSelf == INVALID_HANDLE_VALUE) {
        report_error(quiet, L"Failed to open installer executable.");
        return 1;
    }

    LARGE_INTEGER fileSizeLi;
    if (!GetFileSizeEx(hSelf, &fileSizeLi) || fileSizeLi.QuadPart < 48) {
        CloseHandle(hSelf);
        report_error(quiet, L"Installer package is truncated or missing its trailer.");
        return 1;
    }
    uint64_t totalSize = (uint64_t)fileSizeLi.QuadPart;

    uint8_t trailer[48];
    if (!ff_read_at(hSelf, totalSize - 48, trailer, 48)) {
        CloseHandle(hSelf);
        report_error(quiet, L"Failed to read installer trailer.");
        return 1;
    }

    if (memcmp(trailer, "FFSFX001", 8) != 0) {
        CloseHandle(hSelf);
        report_error(quiet, L"Invalid installer payload header (expected FFSFX001).");
        return 1;
    }

    uint32_t expectedCrc = ff_rd32(trailer + 44);
    uint32_t actualCrc = ff_crc32_update(0u, trailer, 44);
    if (expectedCrc != actualCrc) {
        CloseHandle(hSelf);
        report_error(quiet, L"Installer trailer checksum verification failed. Please re-download.");
        return 1;
    }

    uint64_t bootOffset = ff_rd64(trailer + 8);
    uint64_t bootSize = ff_rd64(trailer + 16);
    uint64_t payloadOffset = ff_rd64(trailer + 24);
    uint64_t payloadSize = ff_rd64(trailer + 32);
    uint32_t flags = ff_rd32(trailer + 40);
    uint64_t maxEnd = totalSize - 48;

    if (bootOffset > maxEnd || bootSize > maxEnd - bootOffset ||
        payloadOffset > maxEnd || payloadSize > maxEnd - payloadOffset) {
        CloseHandle(hSelf);
        report_error(quiet, L"Installer payload offsets are out of bounds.");
        return 1;
    }

    wchar_t tempBase[2048];
    if (GetTempPathW(2048, tempBase) == 0) {
        CloseHandle(hSelf);
        report_error(quiet, L"Failed to resolve %TEMP% directory.");
        return 1;
    }

    wchar_t workDir[4096];
    _snwprintf(workDir, 4096, L"%lsFuFuCode-Setup-%lu-%lu", tempBase, GetCurrentProcessId(), GetTickCount());
    CreateDirectoryW(workDir, NULL);

    wchar_t setupDir[4096];
    _snwprintf(setupDir, 4096, L"%ls\\setup", workDir);
    if (ff_extract_zip_slice(hSelf, bootOffset, bootSize, setupDir, NULL) < 0) {
        CloseHandle(hSelf);
        delete_tree_w(workDir);
        report_error(quiet, L"Failed to unpack setup overlay archive.");
        return 1;
    }

    wchar_t dotnetRoot[4096] = {0};
    wchar_t fxrPath[4096] = {0};
    if ((flags & 1u) != 0 && payloadSize > 0) {
        wchar_t runtimeDir[4096];
        _snwprintf(runtimeDir, 4096, L"%ls\\dotnet", workDir);
        int rtFiles = ff_extract_zip_slice(hSelf, payloadOffset, payloadSize, runtimeDir, "cli/dotnet/");
        if (rtFiles > 0 && try_root(runtimeDir, dotnetRoot, 4096, fxrPath, 4096)) {
            /* Ready using extracted shared .NET 11 runtime */
        }
    }
    CloseHandle(hSelf);

    if (!dotnetRoot[0] && !resolve_system_dotnet(dotnetRoot, 4096, fxrPath, 4096)) {
        delete_tree_w(workDir);
        report_error(quiet, L"Unable to locate .NET 11 runtime. Install .NET 11 Desktop Runtime or use the full offline setup.");
        return 1;
    }

    wchar_t setupDll[4096];
    _snwprintf(setupDll, 4096, L"%ls\\FuFuCode.Setup.dll", setupDir);
    if (!file_exists_w(setupDll)) {
        delete_tree_w(workDir);
        report_error(quiet, L"Extracted setup overlay is missing FuFuCode.Setup.dll.");
        return 1;
    }

    wchar_t *cmdLine = (wchar_t *)calloc(32768, sizeof(wchar_t));
    if (!cmdLine) { delete_tree_w(workDir); return 1; }

    wchar_t offBuf[64], szBuf[64];
    _snwprintf(offBuf, 64, L"%llu", (unsigned long long)payloadOffset);
    _snwprintf(szBuf, 64, L"%llu", (unsigned long long)payloadSize);

    append_quoted_arg(cmdLine, 32768, exePath);
    append_quoted_arg(cmdLine, 32768, L"--fufucode-run-host");
    append_quoted_arg(cmdLine, 32768, dotnetRoot);
    append_quoted_arg(cmdLine, 32768, setupDll);
    append_quoted_arg(cmdLine, 32768, L"--payload");
    append_quoted_arg(cmdLine, 32768, exePath);
    append_quoted_arg(cmdLine, 32768, L"--payload-offset");
    append_quoted_arg(cmdLine, 32768, offBuf);
    append_quoted_arg(cmdLine, 32768, L"--payload-size");
    append_quoted_arg(cmdLine, 32768, szBuf);
    for (int i = 1; i < argc; i++) {
        append_quoted_arg(cmdLine, 32768, argv[i]);
    }

    DWORD childExit = 1;
    int launched = spawn_and_wait(exePath, cmdLine, &childExit);
    free(cmdLine);

    /* Parent holds zero DLL handles into workDir, so full cleanup succeeds cleanly. */
    delete_tree_w(workDir);

    if (!launched) {
        report_error(quiet, L"Failed to launch FuFuCode Setup host process.");
        return 1;
    }
    return (int)childExit;
}
#endif

#ifdef FUFUCODE_UNINSTALL_STUB
/* ==================== Mode B: Unlocked Uninstaller Stub ==================== */

static void schedule_temp_folder_cleanup(const wchar_t *tempDir) {
    wchar_t cmd[4096];
    _snwprintf(cmd, 4096, L"cmd.exe /d /c \"ping -n 2 127.0.0.1 >nul & rmdir /s /q \"%ls\"\"", tempDir);
    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    ZeroMemory(&pi, sizeof(pi));
    si.cb = sizeof(si);
    if (CreateProcessW(NULL, cmd, NULL, NULL, FALSE, CREATE_NO_WINDOW, NULL, NULL, &si, &pi)) {
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
}

static int run_uninstall_stage(const wchar_t *exePath, const wchar_t *tempDir,
                               const wchar_t *installDir, DWORD parentPid,
                               int userArgc, const wchar_t **userArgv, int quiet) {
    /* Wait briefly for the original <InstallDir>\Uninstall.exe process to exit so <InstallDir> is unlocked. */
    if (parentPid != 0) {
        HANDLE hParent = OpenProcess(SYNCHRONIZE, FALSE, parentPid);
        if (hParent) {
            WaitForSingleObject(hParent, 4000);
            CloseHandle(hParent);
        }
    }

    wchar_t dotnetRoot[4096] = {0};
    wchar_t fxrPath[4096] = {0};
    wchar_t bundledDotnet[4096];
    _snwprintf(bundledDotnet, 4096, L"%ls\\dotnet", tempDir);
    if (!try_root(bundledDotnet, dotnetRoot, 4096, fxrPath, 4096)) {
        if (!resolve_system_dotnet(dotnetRoot, 4096, fxrPath, 4096)) {
            report_error(quiet, L"Unable to locate .NET 11 runtime for FuFuCode uninstaller.");
            schedule_temp_folder_cleanup(tempDir);
            return 1;
        }
    }

    wchar_t setupDll[4096];
    _snwprintf(setupDll, 4096, L"%ls\\setup\\FuFuCode.Setup.dll", tempDir);
    if (!file_exists_w(setupDll)) {
        report_error(quiet, L"Uninstall support files (setup\\FuFuCode.Setup.dll) are missing.");
        schedule_temp_folder_cleanup(tempDir);
        return 1;
    }

    wchar_t *cmdLine = (wchar_t *)calloc(32768, sizeof(wchar_t));
    if (!cmdLine) { schedule_temp_folder_cleanup(tempDir); return 1; }

    append_quoted_arg(cmdLine, 32768, exePath);
    append_quoted_arg(cmdLine, 32768, L"--fufucode-run-host");
    append_quoted_arg(cmdLine, 32768, dotnetRoot);
    append_quoted_arg(cmdLine, 32768, setupDll);
    append_quoted_arg(cmdLine, 32768, L"--uninstall");
    append_quoted_arg(cmdLine, 32768, L"--install-dir");
    append_quoted_arg(cmdLine, 32768, installDir);
    for (int i = 0; i < userArgc; i++) {
        append_quoted_arg(cmdLine, 32768, userArgv[i]);
    }

    DWORD childExit = 1;
    int launched = spawn_and_wait(exePath, cmdLine, &childExit);
    free(cmdLine);

    /* Remove extracted setup/ & dotnet/ immediately, then remove our own temp folder after exit. */
    wchar_t subSetup[4096];
    _snwprintf(subSetup, 4096, L"%ls\\setup", tempDir);
    delete_tree_w(subSetup);
    delete_tree_w(bundledDotnet);
    schedule_temp_folder_cleanup(tempDir);

    return launched ? (int)childExit : 1;
}

static int run_uninstall_bootstrap(const wchar_t *exePath, int argc, const wchar_t **argv, int quiet) {
    wchar_t installDir[4096];
    wcscpy(installDir, exePath);
    wchar_t *slash = wcsrchr(installDir, L'\\');
    if (!slash) return 1;
    *slash = L'\0';

    wchar_t srcSetup[4096];
    _snwprintf(srcSetup, 4096, L"%ls\\setup", installDir);
    if (!dir_exists_w(srcSetup)) {
        report_error(quiet, L"Uninstall files not found under setup\\.");
        return 1;
    }

    wchar_t tempBase[2048];
    if (GetTempPathW(2048, tempBase) == 0) return 1;
    wchar_t tempDir[4096];
    _snwprintf(tempDir, 4096, L"%lsFuFuCode-Uninstall-%lu-%lu", tempBase, GetCurrentProcessId(), GetTickCount());
    CreateDirectoryW(tempDir, NULL);

    wchar_t dstExe[4096], dstSetup[4096];
    _snwprintf(dstExe, 4096, L"%ls\\Uninstall.exe", tempDir);
    _snwprintf(dstSetup, 4096, L"%ls\\setup", tempDir);
    if (!CopyFileW(exePath, dstExe, FALSE) || !copy_tree_w(srcSetup, dstSetup)) {
        delete_tree_w(tempDir);
        report_error(quiet, L"Failed to stage uninstaller into %TEMP%.");
        return 1;
    }

    wchar_t srcDotnet[4096], dstDotnet[4096];
    _snwprintf(srcDotnet, 4096, L"%ls\\cli\\dotnet", installDir);
    _snwprintf(dstDotnet, 4096, L"%ls\\dotnet", tempDir);
    if (dir_exists_w(srcDotnet)) {
        copy_tree_w(srcDotnet, dstDotnet);
    }

    wchar_t *cmdLine = (wchar_t *)calloc(32768, sizeof(wchar_t));
    if (!cmdLine) { delete_tree_w(tempDir); return 1; }

    wchar_t pidBuf[32];
    _snwprintf(pidBuf, 32, L"%lu", GetCurrentProcessId());

    append_quoted_arg(cmdLine, 32768, dstExe);
    append_quoted_arg(cmdLine, 32768, L"--fufucode-uninstall-stage");
    append_quoted_arg(cmdLine, 32768, tempDir);
    append_quoted_arg(cmdLine, 32768, installDir);
    append_quoted_arg(cmdLine, 32768, pidBuf);
    for (int i = 1; i < argc; i++) {
        append_quoted_arg(cmdLine, 32768, argv[i]);
    }

    STARTUPINFOW si;
    PROCESS_INFORMATION pi;
    ZeroMemory(&si, sizeof(si));
    ZeroMemory(&pi, sizeof(pi));
    si.cb = sizeof(si);
    BOOL ok = CreateProcessW(dstExe, cmdLine, NULL, NULL, FALSE, 0, NULL, tempDir, &si, &pi);
    free(cmdLine);

    if (!ok) {
        delete_tree_w(tempDir);
        report_error(quiet, L"Failed to start staged uninstaller.");
        return 1;
    }

    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    /* Exit immediately so <InstallDir>\Uninstall.exe is completely unlocked for deletion. */
    return 0;
}
#endif

/* ==================== Entry Point ==================== */

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE hPrev, LPWSTR lpCmdLine, int nShow) {
    (void)hInst; (void)hPrev; (void)lpCmdLine; (void)nShow;

    int argc = 0;
    LPWSTR *wargv = CommandLineToArgvW(GetCommandLineW(), &argc);
    if (!wargv || argc <= 0) return 1;

    wchar_t exePath[4096];
    DWORD len = GetModuleFileNameW(NULL, exePath, 4096);
    if (len == 0 || len >= 4096) { LocalFree(wargv); return 1; }

    const wchar_t **argv = (const wchar_t **)wargv;
    int quiet = is_quiet_mode(argc, argv);
    int rc = 1;

    if (argc >= 4 && wcscmp(argv[1], L"--fufucode-run-host") == 0) {
        rc = run_managed_host(exePath, argv[2], argv[3], argc - 4, argv + 4, quiet);
    }
#ifdef FUFUCODE_SETUP_SFX
    else {
        rc = run_sfx_mode(exePath, argc, argv, quiet);
    }
#elif defined(FUFUCODE_UNINSTALL_STUB)
    else if (argc >= 5 && wcscmp(argv[1], L"--fufucode-uninstall-stage") == 0) {
        DWORD parentPid = (DWORD)wcstoul(argv[4], NULL, 10);
        rc = run_uninstall_stage(exePath, argv[2], argv[3], parentPid, argc - 5, argv + 5, quiet);
    } else {
        rc = run_uninstall_bootstrap(exePath, argc, argv, quiet);
    }
#endif

    LocalFree(wargv);
    return rc;
}
