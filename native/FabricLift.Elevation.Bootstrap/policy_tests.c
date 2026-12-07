// Separate scratch-only test executable. No alternate root in the product.
#include "install.h"
#include "begin-data.h"
#include <sddl.h>

#define CHECK(x) do { if (!(x)) ExitProcess(__LINE__); } while (0)

typedef struct {
    DWORD pid, current, pinned, opens, queries, ticks;
    BOOL wrong_token, kill_in_query, expire_in_query, rng_fails, swap_on_open;
} Fake;
static Fake fake;
static ULONGLONG fake_now(void) { return fake.ticks; }
static DWORD fake_rpc(void)
{
    ++fake.queries;
    if (fake.kill_in_query) ++fake.current; // Same PID, different process.
    if (fake.expire_in_query) fake.ticks = 10;
    return fake.pid;
}
static BOOL fake_pin(DWORD pid)
{
    ++fake.opens;
    if (fake.swap_on_open) ++fake.current;
    fake.pinned = fake.current;
    return pid == fake.pid;
}
static BOOL fake_alive(void) { return fake.pinned && fake.pinned == fake.current; }
static BOOL fake_flow(void) { return !fake.wrong_token; }
static BOOL fake_random(WCHAR out[64])
{
    for (DWORD i = 0; i < 64; ++i) out[i] = L"0123456789abcdef"[i % 16];
    return !fake.rng_fails;
}
static const BindingOps fake_ops = {fake_now, fake_rpc, fake_pin, fake_alive, fake_flow, fake_random};

static void begin_data_tests(void)
{
    WCHAR id[] = L"0123456789abcdef0123456789abcdef";
    Call bind = { .member = 2, .flags = DISPATCH_METHOD, .count = 2, .pid_type = VT_I4,
        .id_type = VT_BSTR, .pid = 17, .id = id, .id_bytes = 64 };
    for (int test = 0; test <= 28; ++test) {
        Binding b = { .deadline = 10 };
        fake = (Fake){ .pid = 17, .current = 1 };
        Call c = bind;
        switch (test) {
        case 0: c.member = 1; break; // No Bind.
        case 1: c.count = 3; break;
        case 2: c.flags |= DISPATCH_PROPERTYGET; break;
        case 3: c.named = 1; break;
        case 4: c.pid_type |= VT_BYREF; break;
        case 5: c.id_type = VT_DISPATCH; break;
        case 6: c.pid = 0; break;
        case 7: c.id_bytes = 65; break;
        case 8: c.id = L"00000000000000000000000000000000"; break;
        case 9: c.id = L"0123456789abcdef\0" L"123456789abcdef"; break;
        case 10: c.id = L"0123456789abcdeF0123456789abcdef"; break;
        case 11: fake.pid = 18; break;
        case 12: fake.rng_fails = TRUE; break;
        case 13: fake.ticks = 10; break;
        case 28: fake.swap_on_open = TRUE; break;
        }
        if (test <= 13) {
            CHECK(!admit(&b, &c, &fake_ops) && b.phase == CLOSED);
            continue;
        }
        CHECK(admit(&b, &c, &fake_ops) && b.phase == BOUND && fake.opens == 1 && fake.queries == 1);
        WCHAR answer[64];
        for (DWORD i = 0; i < 64; ++i) answer[i] = b.challenge[i];
        c.member = 1; c.count = 3; c.challenge_type = VT_BSTR;
        c.challenge = answer; c.challenge_bytes = sizeof(answer);
        switch (test) {
        case 14: c = bind; break; // No rebinding, even by original client.
        case 15: c.challenge = NULL; c.challenge_bytes = 0; break; // Lost Bind reply.
        case 16: answer[63] ^= 1; break;
        case 17: c.challenge_bytes--; break;
        case 18: c.challenge_type |= VT_BYREF; break;
        case 19: c.id = L"1123456789abcdef0123456789abcdef"; break;
        case 20: c.pid++; break;
        case 21: fake.pid++; break; // Fresh RPC caller differs.
        case 22: fake.current = 0; break; // Held process terminated.
        case 23: fake.current++; break; // Replacement before Begin.
        case 24: fake.kill_in_query = TRUE; break; // Replacement between liveness checks.
        case 25: fake.wrong_token = TRUE; break;
        case 26: fake.expire_in_query = TRUE; break;
        case 28: // Original died before the pin; replacement did not receive Bind's reply.
            for (DWORD i = 0; i < 64; ++i) answer[i] = L'0';
            break;
        }
        if (test == 27) {
            CHECK(admit(&b, &c, &fake_ops) && b.phase == COMMITTED && fake.queries == 2);
            CHECK(b.pid == 17 && b.id[32] == 0);
            for (DWORD i = 0; i < 32; ++i) CHECK(b.id[i] == id[i]);
        }
        CHECK(!admit(&b, &c, &fake_ops) && b.phase == CLOSED && fake.opens == 1);
        for (DWORD i = 0; i < 64; ++i) CHECK(!b.challenge[i]);
    }
}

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
    begin_data_tests();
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
