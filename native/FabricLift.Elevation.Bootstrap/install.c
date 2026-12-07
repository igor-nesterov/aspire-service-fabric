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

// Enumerate the pinned directory, not a second path lookup. No extras (even
// directories, runtimeconfig.dev.json, app-local loader files, or hidden files).
BOOL exact_directory(HANDLE dir)
{
    static union { FILE_ID_BOTH_DIR_INFO align; BYTE bytes[8192]; } page;
    FILE_INFO_BY_HANDLE_CLASS query = FileIdBothDirectoryRestartInfo;
    unsigned seen = 0;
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
            if (!((n == 1 || (n == 2 && s[1] == L'.')) && s[0] == L'.')) {
                if (e->FileAttributes & (FILE_ATTRIBUTE_DIRECTORY | FILE_ATTRIBUTE_REPARSE_POINT))
                    return FALSE;
                DWORD i = 0;
                for (; i < CONSTITUENTS; ++i) {
                    if (chars(files[i]) == n &&
                        CompareStringOrdinal(s, (int)n, files[i], (int)n, FALSE) == CSTR_EQUAL)
                        break;
                }
                if (i == CONSTITUENTS || (seen & (1u << i))) return FALSE;
                seen |= 1u << i;
            }
            DWORD next = e->NextEntryOffset;
            if (!next) break;
            if ((next & 7) || next < header + e->FileNameLength ||
                next > sizeof(page) - off) return FALSE;
            off += next;
        }
    }
    return GetLastError() == ERROR_NO_MORE_FILES && seen == (1u << CONSTITUENTS) - 1;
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
    if (!join(nt, PATH_CAP, volume, dos + 2) ||
        !join(path, PATH_CAP, L"\\\\?\\GLOBALROOT", nt)) return NULL;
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

InstallResult verify_install(void)
{
    static StartupContext ctx;
    static WCHAR image[PATH_CAP], pf[PATH_CAP], volume[PATH_CAP], path[PATH_CAP], expected[PATH_CAP];
    if (!mapped_name(GetModuleHandleW(NULL), image) ||
        !ends_with(image, INSTALL_SUFFIX L"\\" ENTRY_NAME)) return NOT_INSTALLED_IMAGE;
    if (!machine_layout(&ctx, volume, pf)) return LOCATION_UNPROVEN;
    if (!join(expected, PATH_CAP, volume, ctx.directory + 2) ||
        !join(expected, PATH_CAP, expected, L"\\" ENTRY_NAME) || !equals(image, expected))
        return NOT_INSTALLED_IMAGE;

    PSID installer;
    if (!ConvertStringSidToSidW(L"S-1-5-80-956008885-3418061346-2774149203-2601054507-3209781239",
                                 &installer)) return UNSAFE_CHAIN;
    HANDLE held[5 + 1 + CONSTITUENTS];
    DWORD count = 0;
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
        held[count++] = h;
    }
    if (!equals(path, ctx.directory) || !exact_directory(held[count-1])) {
        result = BAD_CONTENTS; goto done;
    }
    result = BAD_MANIFEST;
    if (!join(path, PATH_CAP, pf, INSTALL_SUFFIX L".sha256")) goto done;
    HANDLE manifest = open_protected(volume, path, PAYLOAD, installer);
    if (!manifest) goto done;
    held[count++] = manifest;
    Pins pins;
    if (!read_pins(manifest, pins)) goto done;
    for (DWORD i = 0; i < CONSTITUENTS; ++i) {
        result = UNSAFE_FILE;
        if (!join(path, PATH_CAP, ctx.directory, L"\\") ||
            !join(path, PATH_CAP, path, files[i]) || (i == 1 && !equals(path, ctx.worker)))
            goto done;
        HANDLE h = open_protected(volume, path, PAYLOAD, installer);
        if (!h) goto done;
        held[count++] = h;
        if (!i && !backing_is_image(h)) { result = WRONG_BACKING; goto done; }
        if (!matches_pin(h, pins[i])) { result = WRONG_DIGEST; goto done; }
    }
    result = VERIFIED;
done:
    while (count) CloseHandle(held[--count]);
    LocalFree(installer);
    return result;
}
