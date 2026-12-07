// Separate scratch-only test executable. No alternate root in the product.
#include "install.h"
#include <sddl.h>

#define CHECK(x) do { if (!(x)) ExitProcess(__LINE__); } while (0)

static HANDLE fixture(const WCHAR *path)
{
    HANDLE h = CreateFileW(path, GENERIC_READ, FILE_SHARE_READ, NULL, OPEN_EXISTING,
        FILE_FLAG_BACKUP_SEMANTICS | FILE_FLAG_OPEN_REPARSE_POINT, NULL);
    CHECK(h != INVALID_HANDLE_VALUE);
    return h;
}

static BOOL classify(const WCHAR *sddl, BOOL root, PSID installer)
{
    PSECURITY_DESCRIPTOR sd;
    CHECK(ConvertStringSecurityDescriptorToSecurityDescriptorW(sddl, SDDL_REVISION_1, &sd, NULL));
    BOOL safe = safe_descriptor(sd, root, installer);
    LocalFree(sd);
    return safe;
}

int main(void)
{
    CHECK(SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32));
    static StartupContext ctx;
    for (DWORD i = 0; i < PATH_CAP; ++i) ctx.environment[i] = L'!';
    CHECK(make_context(&ctx, L"C:\\Program Files", L"C:\\Windows"));
    CHECK(equals(ctx.directory, L"C:\\Program Files\\FabricLift\\Elevation\\17.0.1-preview.2"));
    CHECK(equals(ctx.worker, L"C:\\Program Files\\FabricLift\\Elevation\\17.0.1-preview.2\\fabriclift-elevated.exe"));
    CHECK(equals(ctx.environment, L"SystemRoot=C:\\Windows") && !ctx.environment[chars(ctx.environment)+1]);
    CHECK(!make_context(&ctx, L"D:\\Program Files", L"C:\\Windows"));
    CHECK(!make_context(&ctx, L"C:\\windows", L"C:\\Windows"));
    static const WCHAR *const bad[] = { L"", L"%ProgramFiles%", L"C:relative", L"\\\\server\\share",
        L"\\\\?\\C:\\Windows", L"C:\\PROGRA~1", L"C:\\.", L"C:\\a\\..", L"C:\\a:stream",
        L"C:\\a ", L"C:\\a\\sub", L"C:\\a\t", L"C:\\a=b", L"C:\\" };
    for (DWORD i = 0; i < ARRAYSIZE(bad); ++i) {
        CHECK(!make_context(&ctx, bad[i], L"C:\\Windows"));
        CHECK(!make_context(&ctx, L"C:\\Program Files", bad[i]));
    }
    PSID installer;
    CHECK(ConvertStringSidToSidW(L"S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", &installer));
    CHECK(classify(L"O:SYD:(A;;FA;;;BA)(A;;FRFX;;;BU)", FALSE, installer));
    CHECK(classify(L"O:BAD:(A;OICIIO;GA;;;CO)", FALSE, installer));
    CHECK(classify(L"O:S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464D:(A;;FA;;;SY)", FALSE, installer));
    CHECK(!classify(L"O:BUD:(A;;FA;;;BA)", FALSE, installer));
    CHECK(!classify(L"O:SY", FALSE, installer)); // absent DACL
    CHECK(!classify(L"O:SYD:NO_ACCESS_CONTROL", FALSE, installer)); // null DACL
    CHECK(!classify(L"O:SYD:(A;;GW;;;AU)", TRUE, installer));
    CHECK(!classify(L"O:SYD:(A;;WD;;;BU)", TRUE, installer)); // WRITE_DAC
    CHECK(!classify(L"O:SYD:(A;;0x40;;;BU)", TRUE, installer)); // delete child
    CHECK(!classify(L"O:SYD:(A;;0x6;;;BU)", FALSE, installer));
    CHECK(classify(L"O:SYD:(A;;0x6;;;BU)", TRUE, installer));
    CHECK(!classify(L"O:SYD:(OA;;FR;00000000-0000-0000-0000-000000000001;;BU)", FALSE, installer));
    static WCHAR nt[PATH_CAP];
    HANDLE single = fixture(L"abc");
    DWORD length = GetFinalPathNameByHandleW(single, nt, PATH_CAP, VOLUME_NAME_NT);
    CHECK(length && length < PATH_CAP);
    CHECK(disk_object(single, nt, FALSE));
    CHECK(!disk_object(single, nt, TRUE) && !disk_object(single, L"unrelated", FALSE));
    CHECK(!protected_acl(single, FALSE, installer)); // ordinary-user scratch, not a trust root
    CloseHandle(single);
    HANDLE linked = fixture(L"linked");
    length = GetFinalPathNameByHandleW(linked, nt, PATH_CAP, VOLUME_NAME_NT);
    CHECK(length && length < PATH_CAP && !disk_object(linked, nt, FALSE));
    CloseHandle(linked); LocalFree(installer);

    HANDLE h = fixture(L"exact");
    CHECK(exact_directory(h)); CloseHandle(h);
    h = fixture(L"extra"); CHECK(!exact_directory(h)); CloseHandle(h);
    h = fixture(L"missing"); CHECK(!exact_directory(h)); CloseHandle(h);
    h = fixture(L"wrong-case"); CHECK(!exact_directory(h)); CloseHandle(h);
    h = fixture(L"policy-tests.exe"); CHECK(backing_is_image(h)); CloseHandle(h);
    h = fixture(L"same-bytes.exe"); CHECK(!backing_is_image(h)); CloseHandle(h);

    static BYTE text[1024];
    Pins pins;
    DWORD n;
    h = fixture(L"example.sha256");
    CHECK(ReadFile(h, text, sizeof(text)-1, &n, NULL)); CloseHandle(h);
    CHECK(parse_manifest(text, n, pins));
    h = fixture(L"abc"); CHECK(matches_pin(h, pins[4])); CloseHandle(h);
    h = fixture(L"abc"); CHECK(!matches_pin(h, pins[0])); CloseHandle(h);
    h = fixture(L"empty"); CHECK(!matches_pin(h, pins[0])); CloseHandle(h);
    // Every single-byte NUL substitution, every truncated prefix, trailing junk,
    // noncanonical uppercase and wrong record names fail the real parser.
    for (DWORD i = 0; i < n; ++i) {
        CHECK(!parse_manifest(text, i, pins));
        BYTE saved = text[i]; text[i] = 0;
        CHECK(!parse_manifest(text, n, pins)); text[i] = saved;
    }
    CHECK(!parse_manifest(text, n + 1, pins));
    DWORD first = sizeof("FabricLift.Install.SHA256/v1 " INSTALL_VERSION "\n") - 1;
    text[first + 66] = 'x'; CHECK(!parse_manifest(text, n, pins)); text[first + 66] = 'f';
    text[first] = 'F'; CHECK(!parse_manifest(text, n, pins));
    ExitProcess(0);
}
