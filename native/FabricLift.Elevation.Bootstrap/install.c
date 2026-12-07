#include "install.h"
#include <aclapi.h>
#include <bcrypt.h>
#include <psapi.h>
#include <sddl.h>
#include <stddef.h>

// User-mode counterpart of WDK ZwAreMappedFilesTheSame. No syscall numbers,
// private structures, or executable mapping of inspected bytes.
__declspec(dllimport) LONG NTAPI NtAreMappedFilesTheSame(void *image, void *data);

BOOL backing_is_image(HANDLE file)
{
    HANDLE mapping = CreateFileMappingW(file, NULL, PAGE_READONLY, 0, 0, NULL);
    if (!mapping) return FALSE;
    void *data = MapViewOfFile(mapping, FILE_MAP_READ, 0, 0, 1);
    BOOL same = data && NtAreMappedFilesTheSame(GetModuleHandleW(NULL), data) == 0;
    if (data) UnmapViewOfFile(data);
    CloseHandle(mapping);
    return same;
}

BOOL matches_pin(HANDLE file, const BYTE pin[DIGEST_BYTES])
{
    LARGE_INTEGER size;
    if (!GetFileSizeEx(file, &size) || size.QuadPart <= 0 ||
        size.QuadPart > 64 * 1024 * 1024) return FALSE;
    BCRYPT_HASH_HANDLE hash;
    if (!BCRYPT_SUCCESS(BCryptCreateHash(BCRYPT_SHA256_ALG_HANDLE, &hash, NULL,
                                          0, NULL, 0, 0))) return FALSE;
    static BYTE buffer[32768];
    DWORD remaining = size.LowPart;
    BYTE digest[DIGEST_BYTES];
    BOOL ok = FALSE;
    while (remaining) {
        DWORD got, want = remaining < sizeof(buffer) ? remaining : sizeof(buffer);
        if (!ReadFile(file, buffer, want, &got, NULL) || !got || got > want ||
            !BCRYPT_SUCCESS(BCryptHashData(hash, buffer, got, 0))) goto done;
        remaining -= got;
    }
    if (!BCRYPT_SUCCESS(BCryptFinishHash(hash, digest, sizeof(digest), 0))) goto done;
    for (DWORD i = 0; i < sizeof(digest); ++i)
        if (digest[i] != pin[i]) goto done;
    ok = TRUE;
done:
    BCryptDestroyHash(hash);
    return ok;
}

typedef BOOL (*DirectoryCheck)(const FILE_ID_BOTH_DIR_INFO *, DWORD, void *);

// Enumerate the pinned directory, not a second path lookup.
static BOOL visit_directory(HANDLE dir, DirectoryCheck check, void *state)
{
    static union { FILE_ID_BOTH_DIR_INFO align; BYTE bytes[8192]; } page;
    FILE_INFO_BY_HANDLE_CLASS query = FileIdBothDirectoryRestartInfo;
    while (GetFileInformationByHandleEx(dir, query, &page, sizeof(page))) {
        query = FileIdBothDirectoryInfo;
        DWORD off = 0;
        for (;;) {
            const DWORD header = offsetof(FILE_ID_BOTH_DIR_INFO, FileName);
            if (off > sizeof(page) - header) return FALSE;
            FILE_ID_BOTH_DIR_INFO *e = (void *)(page.bytes + off);
            DWORD n = e->FileNameLength / sizeof(WCHAR);
            if ((e->FileNameLength % sizeof(WCHAR)) || !n ||
                e->FileNameLength > sizeof(page) - off - header) return FALSE;
            const WCHAR *s = e->FileName;
            if (!((n == 1 || (n == 2 && s[1] == L'.')) && s[0] == L'.') &&
                ((e->FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT)) ||
                 !check(e, n, state))) return FALSE;
            DWORD next = e->NextEntryOffset;
            if (!next) break;
            if ((next & 7) || next < header + e->FileNameLength ||
                next > sizeof(page) - off) return FALSE;
            off += next;
        }
    }
    return GetLastError() == ERROR_NO_MORE_FILES;
}

static BOOL check_constituent(const FILE_ID_BOTH_DIR_INFO *entry, DWORD n, void *state)
{
    unsigned *seen = state;
    for (DWORD i = 0; i < CONSTITUENTS; ++i) {
        if (chars(files[i]) != n ||
            CompareStringOrdinal(entry->FileName, (int)n, files[i], (int)n, FALSE) != CSTR_EQUAL)
            continue;
        if (*seen & (1u << i)) return FALSE;
        *seen |= 1u << i;
        return TRUE;
    }
    return FALSE;
}

BOOL exact_directory(HANDLE dir)
{
    unsigned seen = 0;
    return visit_directory(dir, check_constituent, &seen) && seen == (1u << CONSTITUENTS) - 1;
}

static BOOL mapped_name(HMODULE module, WCHAR path[PATH_CAP])
{
    DWORD n = module ? GetMappedFileNameW(GetCurrentProcess(), module, path, PATH_CAP) : 0;
    return n && n < PATH_CAP;
}

static BOOL ends_with(const WCHAR *s, const WCHAR *tail)
{
    DWORD n = chars(s), k = chars(tail);
    return n >= k && equals(s + n - k, tail);
}

// Derive the physical system volume from an OS KnownDLL's mapped section.
// A per-logon drive mapping or ProgramFiles/SystemRoot environment value is
// not an anchor. Only the native 64-bit, fixed system-volume layout is v1.
static BOOL machine_layout(StartupContext *ctx, WCHAR volume[PATH_CAP], WCHAR pf[PATH_CAP])
{
    static WCHAR windows[PATH_CAP], ntdll[PATH_CAP], suffix[PATH_CAP], device[PATH_CAP];
    DWORD size = PATH_CAP * sizeof(WCHAR);
    if (RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion",
            L"ProgramFilesDir", RRF_RT_REG_SZ | RRF_NOEXPAND | RRF_SUBKEY_WOW6464KEY,
            NULL, pf, &size) != ERROR_SUCCESS || size < sizeof(WCHAR) ||
            size > PATH_CAP * sizeof(WCHAR) || size % sizeof(WCHAR) ||
            pf[size / sizeof(WCHAR) - 1] || size != (chars(pf) + 1) * sizeof(WCHAR))
        return FALSE;
    UINT n = GetSystemWindowsDirectoryW(windows, PATH_CAP);
    if (!n || n >= PATH_CAP || !make_context(ctx, pf, windows) ||
        !mapped_name(GetModuleHandleW(L"ntdll.dll"), ntdll) ||
        !join(suffix, PATH_CAP, windows + 2, L"\\System32\\ntdll.dll"))
        return FALSE;
    WCHAR drive[] = { pf[0], L':', L'\\', 0 };
    if (GetDriveTypeW(drive) != DRIVE_FIXED) return FALSE;
    drive[2] = 0;
    if (!QueryDosDeviceW(drive, device, PATH_CAP)) return FALSE;
    static const WCHAR prefix[] = L"\\Device\\HarddiskVolume";
    DWORD digits = ARRAYSIZE(prefix) - 1, k = chars(device);
    if (k <= digits || CompareStringOrdinal(device, digits, prefix, digits, FALSE) != CSTR_EQUAL)
        return FALSE;
    for (DWORD i = digits; i < k; ++i)
        if (device[i] < L'0' || device[i] > L'9') return FALSE;
    return chars(ntdll) > k && CompareStringOrdinal(ntdll, k, device, k, FALSE) == CSTR_EQUAL &&
           CompareStringOrdinal(ntdll + k, -1, suffix, -1, TRUE) == CSTR_EQUAL &&
           join(volume, PATH_CAP, device, L"");
}

enum Kind { VOLUME, OS_DIRECTORY, DIRECTORY, PAYLOAD };
static const WCHAR trusted_installer_sid[] =
    L"S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464";

static BOOL physical_path(WCHAR out[PATH_CAP], const WCHAR *volume, const WCHAR *dos)
{
    return join(out, PATH_CAP, L"\\\\?\\GLOBALROOT", volume) &&
           join(out, PATH_CAP, out, dos + 2);
}

BOOL disk_object(HANDLE h, const WCHAR *expected, BOOL directory)
{
    WCHAR actual[PATH_CAP];
    BY_HANDLE_FILE_INFORMATION info;
    DWORD n = GetFinalPathNameByHandleW(h, actual, PATH_CAP, VOLUME_NAME_NT | FILE_NAME_NORMALIZED);
    return n && n < PATH_CAP && equals(actual, expected) && GetFileType(h) == FILE_TYPE_DISK &&
           GetFileInformationByHandle(h, &info) && !(info.dwFileAttributes & FILE_ATTRIBUTE_REPARSE_POINT) &&
           !!(info.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == directory &&
           (directory || info.nNumberOfLinks == 1);
}

BOOL protected_acl(HANDLE h, BOOL volume_root, PSID installer)
{
    PSECURITY_DESCRIPTOR sd = NULL;
    DWORD error = GetSecurityInfo(h, SE_FILE_OBJECT,
        OWNER_SECURITY_INFORMATION | DACL_SECURITY_INFORMATION, NULL, NULL, NULL, NULL, &sd);
    BOOL ok = error == ERROR_SUCCESS && safe_descriptor(sd, volume_root, installer);
    if (sd) LocalFree(sd);
    return ok;
}

// Walk top down. Never follow the last component. Parents have already passed
// the same checks and remain held without delete sharing. Hash and inspect
// security on this exact file handle; do not reopen by name.
static HANDLE open_protected(const WCHAR *volume, const WCHAR *dos, enum Kind kind, PSID installer)
{
    static WCHAR nt[PATH_CAP], path[PATH_CAP];
    if (!join(nt, PATH_CAP, volume, dos + 2) || !physical_path(path, volume, dos)) return NULL;
    DWORD share = FILE_SHARE_READ | (kind == VOLUME || kind == OS_DIRECTORY ? FILE_SHARE_WRITE : 0);
    HANDLE h = CreateFileW(path, GENERIC_READ, share, NULL, OPEN_EXISTING,
        FILE_FLAG_OPEN_REPARSE_POINT | FILE_FLAG_BACKUP_SEMANTICS, NULL);
    if (h == INVALID_HANDLE_VALUE) return NULL;
    if (!disk_object(h, nt, kind != PAYLOAD)) goto reject;
    if (kind == VOLUME) {
        WCHAR fs[16];
        DWORD flags;
        if (!GetVolumeInformationByHandleW(h, NULL, 0, NULL, NULL, &flags, fs, ARRAYSIZE(fs)) ||
            !equals(fs, L"NTFS") || !(flags & FILE_PERSISTENT_ACLS)) goto reject;
    }
    if (protected_acl(h, kind == VOLUME, installer)) return h;
reject:
    CloseHandle(h);
    return NULL;
}

static BOOL read_pins(HANDLE h, Pins pins)
{
    static BYTE data[1024];
    LARGE_INTEGER size;
    DWORD got;
    return GetFileSizeEx(h, &size) && size.QuadPart > 0 && size.QuadPart <= (LONGLONG)sizeof(data) &&
           ReadFile(h, data, size.LowPart, &got, NULL) && got == size.LowPart &&
           parse_manifest(data, got, pins);
}

void close_verified_install(VerifiedInstall *install)
{
    while (install->count) CloseHandle(install->held[--install->count]);
}

InstallResult open_verified_install(VerifiedInstall *install)
{
    if (install->count) return UNSAFE_CHAIN;
    StartupContext *ctx = &install->context;
    static WCHAR image[PATH_CAP], pf[PATH_CAP], path[PATH_CAP], expected[PATH_CAP];
    WCHAR *volume = install->volume;
    if (!mapped_name(GetModuleHandleW(NULL), image) ||
        !ends_with(image, INSTALL_SUFFIX L"\\" ENTRY_NAME)) return NOT_INSTALLED_IMAGE;
    if (!machine_layout(ctx, volume, pf)) return LOCATION_UNPROVEN;
    if (!join(expected, PATH_CAP, volume, ctx->directory + 2) ||
        !join(expected, PATH_CAP, expected, L"\\" ENTRY_NAME) || !equals(image, expected))
        return NOT_INSTALLED_IMAGE;

    PSID installer;
    if (!ConvertStringSidToSidW(trusted_installer_sid, &installer)) return UNSAFE_CHAIN;
    InstallResult result = UNSAFE_CHAIN;
    // Fixed five directories: volume, Program Files, FabricLift, Elevation, version.
    static const WCHAR *const tails[] = { L"", NULL, L"\\FabricLift", L"\\Elevation", L"\\" VERSION_W };
    WCHAR root[] = { pf[0], L':', L'\\', 0 };
    if (!join(path, PATH_CAP, root, L"")) goto done;
    for (DWORD i = 0; i < ARRAYSIZE(tails); ++i) {
        if (!join(path, PATH_CAP, path, i == 1 ? pf + 3 : tails[i])) goto done;
        enum Kind kind = i == 0 ? VOLUME : i == 1 ? OS_DIRECTORY : DIRECTORY;
        HANDLE h = open_protected(volume, path, kind, installer);
        if (!h) goto done;
        install->held[install->count++] = h;
    }
    if (!equals(path, ctx->directory) || !exact_directory(install->held[install->count - 1])) {
        result = BAD_CONTENTS; goto done;
    }
    result = BAD_MANIFEST;
    if (!join(path, PATH_CAP, pf, INSTALL_SUFFIX L".sha256")) goto done;
    HANDLE manifest = open_protected(volume, path, PAYLOAD, installer);
    if (!manifest) goto done;
    install->held[install->count++] = manifest;
    Pins pins;
    if (!read_pins(manifest, pins)) goto done;
    for (DWORD i = 0; i < CONSTITUENTS; ++i) {
        result = UNSAFE_FILE;
        if (!join(path, PATH_CAP, ctx->directory, L"\\") ||
            !join(path, PATH_CAP, path, files[i]) || (i == 1 && !equals(path, ctx->worker)))
            goto done;
        HANDLE h = open_protected(volume, path, PAYLOAD, installer);
        if (!h) goto done;
        install->held[install->count++] = h;
        if (!i && !backing_is_image(h)) { result = WRONG_BACKING; goto done; }
        if (!matches_pin(h, pins[i])) { result = WRONG_DIGEST; goto done; }
    }
    result = VERIFIED;
done:
    if (result != VERIFIED) close_verified_install(install);
    LocalFree(installer);
    return result;
}

// Private, flat Windows x64 runtime redistributable, separate from the five-file
// worker seal. No muxer, hostfxr, hostpolicy, SDK or framework roll-forward.
#define CLR_VERSION "10.0.15"
#define RUNTIME_TAIL L".runtime-" WIDEN(CLR_VERSION)
#define RUNTIME_FILES 189

typedef struct {
    const WCHAR *volume;
    PSID installer;
    WCHAR dos[PATH_CAP];
    HANDLE directory;
    HANDLE held[RUNTIME_FILES];
    WCHAR names[RUNTIME_FILES][128];
    DWORD count, tpa_length;
    char tpa[65536];
} Runtime;

static BOOL append_ascii(char *out, DWORD cap, DWORD *length, const WCHAR *input)
{
    while (*input) {
        if (*length >= cap - 1 || *input > 0x7f) return FALSE;
        out[(*length)++] = (char)*input++;
    }
    out[*length] = 0;
    return TRUE;
}

static BOOL add_tpa(Runtime *rt, const WCHAR *path)
{
    return (!rt->tpa_length ||
            append_ascii(rt->tpa, ARRAYSIZE(rt->tpa), &rt->tpa_length, L";")) &&
           append_ascii(rt->tpa, ARRAYSIZE(rt->tpa), &rt->tpa_length, path);
}

static BOOL ascii_path(char out[PATH_CAP], const WCHAR *path)
{
    DWORD length = 0;
    return append_ascii(out, PATH_CAP, &length, path);
}

static BOOL runtime_marker(HANDLE h)
{
    static const char marker[] = "8e0f8ed2312954727f8919d7d1c2f78b483b4ee7\r\n" CLR_VERSION "\r\n";
    char data[sizeof(marker)];
    DWORD got;
    if (!ReadFile(h, data, sizeof(data), &got, NULL) || got != sizeof(marker) - 1) return FALSE;
    for (DWORD i = 0; i < got; ++i)
        if (data[i] != marker[i]) return FALSE;
    return TRUE;
}

// This fixed framework has managed DLLs only in these name families. Native
// libraries stay on the separately bounded native search path, not in the TPA.
static BOOL framework_assembly(const WCHAR *name, DWORD n)
{
    return ends_with(name, L".dll") &&
        ((n > 7 && CompareStringOrdinal(name, 7, L"System.", 7, FALSE) == CSTR_EQUAL &&
          !equals(name, L"System.IO.Compression.Native.dll")) ||
         (n > 10 && CompareStringOrdinal(name, 10, L"Microsoft.", 10, FALSE) == CSTR_EQUAL &&
          !equals(name, L"Microsoft.DiaSymReader.Native.amd64.dll")) ||
         equals(name, L"mscorlib.dll") || equals(name, L"netstandard.dll") ||
         equals(name, L"WindowsBase.dll"));
}

static BOOL check_runtime_file(const FILE_ID_BOTH_DIR_INFO *entry, DWORD n, void *state)
{
    Runtime *rt = state;
    WCHAR dos[PATH_CAP], physical[PATH_CAP];
    if (rt->count == RUNTIME_FILES || n >= ARRAYSIZE(rt->names[0]) || entry->FileName[n - 1] == L'.')
        return FALSE;
    WCHAR *name = rt->names[rt->count];
    for (DWORD i = 0; i < n; ++i) {
        WCHAR c = entry->FileName[i];
        if (!((c >= L'A' && c <= L'Z') || (c >= L'a' && c <= L'z') ||
              (c >= L'0' && c <= L'9') || c == L'.' || c == L'_' || c == L'-'))
            return FALSE;
        name[i] = c;
    }
    name[n] = 0;
    if (!join(dos, PATH_CAP, rt->dos, L"\\") || !join(dos, PATH_CAP, dos, name) ||
        !physical_path(physical, rt->volume, dos)) return FALSE;
    HANDLE h = open_protected(rt->volume, dos, PAYLOAD, rt->installer);
    if (!h) return FALSE;
    rt->held[rt->count++] = h;
    LARGE_INTEGER size;
    if (!GetFileSizeEx(h, &size) || size.QuadPart <= 0) return FALSE;

    if (equals(name, L".version") && !runtime_marker(h)) return FALSE;
    return !framework_assembly(name, n) || add_tpa(rt, physical);
}

static BOOL exact_runtime_inventory(const Runtime *rt)
{
    // SHA-256 of case-sensitive ordinal-sorted ASCII basenames, each with LF.
    // A filename pin only; the installer's authenticated source supplies byte trust.
    static const BYTE expected[DIGEST_BYTES] = {
        0x96, 0x82, 0xc2, 0xa6, 0xd0, 0x2b, 0xc8, 0x12, 0x26, 0x62, 0x6b, 0xc7, 0xd6, 0xce, 0x3a, 0x32,
        0x39, 0x4f, 0xa8, 0x34, 0xcf, 0x90, 0x62, 0xd6, 0xcd, 0x05, 0xc5, 0x62, 0x93, 0x35, 0xeb, 0xcf
    };
    const WCHAR *ordered[RUNTIME_FILES];
    if (rt->count != RUNTIME_FILES) return FALSE;
    for (DWORD i = 0; i < rt->count; ++i) {
        DWORD j = i;
        const WCHAR *name = rt->names[i];
        while (j && CompareStringOrdinal(name, -1, ordered[j - 1], -1, FALSE) == CSTR_LESS_THAN) {
            ordered[j] = ordered[j - 1];
            --j;
        }
        ordered[j] = name;
    }

    BCRYPT_HASH_HANDLE hash;
    if (!BCRYPT_SUCCESS(BCryptCreateHash(BCRYPT_SHA256_ALG_HANDLE, &hash, NULL, 0, NULL, 0, 0)))
        return FALSE;
    BOOL ok = FALSE;
    BYTE digest[DIGEST_BYTES];
    for (DWORD i = 0; i < rt->count; ++i) {
        char line[ARRAYSIZE(rt->names[0]) + 1];
        DWORD n = 0;
        if (!append_ascii(line, ARRAYSIZE(line), &n, ordered[i])) goto done;
        line[n++] = '\n';
        if (!BCRYPT_SUCCESS(BCryptHashData(hash, (BYTE *)line, n, 0))) goto done;
    }
    if (!BCRYPT_SUCCESS(BCryptFinishHash(hash, digest, sizeof(digest), 0))) goto done;
    for (DWORD i = 0; i < sizeof(digest); ++i)
        if (digest[i] != expected[i]) goto done;
    ok = TRUE;
done:
    BCryptDestroyHash(hash);
    return ok;
}

static BOOL open_runtime(Runtime *rt, const VerifiedInstall *install)
{
    rt->volume = install->volume;
    if (!join(rt->dos, PATH_CAP, install->context.directory, RUNTIME_TAIL) ||
        !ConvertStringSidToSidW(trusted_installer_sid, &rt->installer)) return FALSE;
    rt->directory = open_protected(rt->volume, rt->dos, DIRECTORY, rt->installer);
    BOOL ok = rt->directory && visit_directory(rt->directory, check_runtime_file, rt) &&
              exact_runtime_inventory(rt);
    LocalFree(rt->installer);
    rt->installer = NULL;
    return ok;
}

static BOOL administrator(void)
{
    PSID sid;
    BOOL member = FALSE;
    if (!ConvertStringSidToSidW(L"S-1-5-32-544", &sid)) return FALSE;
    BOOL ok = CheckTokenMembership(NULL, sid, &member) && member;
    LocalFree(sid);
    return ok;
}

static BOOL set_worker_context(const StartupContext *ctx, const WCHAR *directory)
{
    static const WCHAR diagnostics[] = L"DOTNET_EnableDiagnostics=0";
    WCHAR environment[ARRAYSIZE(diagnostics) + PATH_CAP];
    const DWORD offset = ARRAYSIZE(diagnostics);
    if (!join(environment, offset, diagnostics, L"") ||
        !join(environment + offset, PATH_CAP - 1, ctx->environment, L"")) return FALSE;
    environment[offset + chars(ctx->environment) + 1] = 0;
    return SetCurrentDirectoryW(directory) && SetEnvironmentStringsW(environment);
}

typedef HRESULT (WINAPI *ClrInitialize)(const char *, const char *, int,
                                        const char **, const char **, void **, unsigned int *);
typedef HRESULT (WINAPI *ClrExecute)(void *, unsigned int, int,
                                     const char **, const char *, unsigned int *);
typedef HRESULT (WINAPI *ClrShutdown)(void *, unsigned int, int *);

// One process, one install/runtime seal. Never release pins before process exit.
static Runtime rt;
static WCHAR clr[PATH_CAP], sealed_cwd[PATH_CAP];
static const StartupContext *prepared;
static char app_base[PATH_CAP], assembly[PATH_CAP], native_dirs[PATH_CAP], host[PATH_CAP];

DWORD prepare_verified_dedicated(const VerifiedInstall *install)
{
    WCHAR *cwd = sealed_cwd;
    static WCHAR worker[PATH_CAP], native[PATH_CAP], image[PATH_CAP];
    if (!administrator()) return 3;
    if (!open_runtime(&rt, install) ||
        !physical_path(cwd, install->volume, install->context.directory) ||
        !join(worker, PATH_CAP, cwd, L"\\" WORKER_DLL) || !add_tpa(&rt, worker) ||
        !join(image, PATH_CAP, cwd, L"\\" ENTRY_NAME) ||
        !join(cwd, PATH_CAP, cwd, L"\\") ||
        !physical_path(native, rt.volume, rt.dos) || !join(native, PATH_CAP, native, L"\\") ||
        !join(clr, PATH_CAP, native, L"coreclr.dll") ||
        !join(native, PATH_CAP, native, L";") ||
        !ascii_path(app_base, cwd) || !ascii_path(assembly, worker) ||
        !ascii_path(native_dirs, native) || !ascii_path(host, image) ||
        !set_worker_context(&install->context, cwd)) return 4;
    prepared = &install->context;
    return 0;
}

DWORD run_prepared_dedicated(const char *id, const char *pid)
{
    if (!prepared || !administrator() || !set_worker_context(prepared, sealed_cwd)) return 4;
    prepared = NULL;
    HMODULE module = LoadLibraryExW(clr, NULL, LOAD_LIBRARY_SEARCH_DLL_LOAD_DIR | LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!module) return 4;
    ClrInitialize initialize = (ClrInitialize)GetProcAddress(module, "coreclr_initialize");
    ClrExecute execute = (ClrExecute)GetProcAddress(module, "coreclr_execute_assembly");
    ClrShutdown shutdown = (ClrShutdown)GetProcAddress(module, "coreclr_shutdown_2");
    if (!initialize || !execute || !shutdown) return 4;

    // The DLL is an explicit assembly (not an apphost application), with no
    // application probing path, runtimeconfig evaluation or deps/store resolver.
    const char *keys[] = { "TRUSTED_PLATFORM_ASSEMBLIES", "NATIVE_DLL_SEARCH_DIRECTORIES",
        "APP_CONTEXT_BASE_DIRECTORY", "RUNTIME_IDENTIFIER",
        "System.Reflection.Metadata.MetadataUpdater.IsSupported",
        "System.Runtime.Serialization.EnableUnsafeBinaryFormatterSerialization" };
    const char *values[] = { rt.tpa, native_dirs, app_base, "win-x64", "false", "false" };
    const char *argv[] = { "--dedicated", id, pid };
    void *handle;
    unsigned int domain, code = 0;
    if (FAILED(initialize(host, "FabricLiftDedicated", ARRAYSIZE(keys), keys, values, &handle, &domain)))
        return 4;
    HRESULT result = execute(handle, domain, ARRAYSIZE(argv), argv, assembly, &code);
    int latched = (int)code;
    HRESULT stopped = shutdown(handle, domain, &latched);
    return FAILED(result) || FAILED(stopped) ? 4 : (DWORD)latched;
}
