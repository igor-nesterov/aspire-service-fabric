// Native install diagnostic and private, fixed dedicated-worker entry.
#include "install.h"

static int separator(WCHAR c)
{
    return c == L' ' || c == L'\t';
}

// Skip one image-name token, never resolve or use it as identity.
// Accept only an unquoted token, or one nonempty, fully quoted token.
static const WCHAR *option_tail(const WCHAR *p)
{
    if (*p == L'"') {
        ++p;
        if (!*p || *p == L'"')
            return NULL;
        while (*p && *p != L'"')
            ++p;
        if (!*p)
            return NULL;
        ++p;
    } else {
        if (!*p || separator(*p))
            return NULL;
        while (*p && !separator(*p)) {
            if (*p == L'"')
                return NULL;
            ++p;
        }
    }
    if (!separator(*p))
        return NULL;
    do { ++p; } while (separator(*p));
    return p;
}

static int only_option(const WCHAR *p, const WCHAR *literal)
{
    while (*literal) {
        if (*p++ != *literal++)
            return 0;
    }
    while (separator(*p))
        ++p;
    return !*p;
}

static int dedicated_arguments(const WCHAR *p, char id[33], char pid[11])
{
    for (const WCHAR *verb = L"--dedicated"; *verb; ++verb)
        if (*p++ != *verb) return 0;
    if (!separator(*p)) return 0;
    do { ++p; } while (separator(*p));
    for (DWORD i = 0; i < 32; ++i) {
        WCHAR c = *p++;
        if (!((c >= L'0' && c <= L'9') || (c >= L'a' && c <= L'f'))) return 0;
        id[i] = (char)c;
    }
    id[32] = 0;
    if (!separator(*p)) return 0;
    do { ++p; } while (separator(*p));
    DWORD value = 0, digits = 0;
    while (*p >= L'0' && *p <= L'9') {
        DWORD digit = (DWORD)(*p - L'0');
        if (digits == 10 || value > (MAXDWORD - digit) / 10) return 0;
        value = value * 10 + digit;
        pid[digits++] = (char)*p++;
    }
    pid[digits] = 0;
    while (separator(*p)) ++p;
    return value && !*p;
}

static DWORD write_fixed(const char *text, DWORD length)
{
    DWORD written;
    return WriteFile(GetStdHandle(STD_OUTPUT_HANDLE), text, length,
                     &written, NULL) && written == length ? 0 : 1;
}

static DWORD report(InstallResult r)
{
    const char *text;
    switch (r) {
    case VERIFIED: text = "Verified: installed files and fixed startup context only; worker not started.\n"; break;
    case NOT_INSTALLED_IMAGE: text = "Not verified: not the fixed installed image; no action.\n"; break;
    case LOCATION_UNPROVEN: text = "Not verified: unsupported machine paths or system volume; no action.\n"; break;
    case UNSAFE_CHAIN: text = "Not verified: install directory chain missing, unsafe or unreadable; no action.\n"; break;
    case BAD_CONTENTS: text = "Not verified: expected exactly five fixed files in version directory; no action.\n"; break;
    case BAD_MANIFEST: text = "Not verified: protected version manifest missing, unsafe or malformed; no action.\n"; break;
    case UNSAFE_FILE: text = "Not verified: fixed file missing, unsafe or unreadable; no action.\n"; break;
    case WRONG_BACKING: text = "Not verified: installed file is not the running image backing file; no action.\n"; break;
    default: text = "Not verified: constituent hash failed or mismatched; no action.\n"; break;
    }
    DWORD n = 0;
    while (text[n]) ++n;
    if (write_fixed(text, n)) return 1;
    return r == VERIFIED ? 0 : 3;
}

int main(void)
{
    static const char identity[] = "fabriclift-elevation-bootstrap/v1\n";
    static const char usage[] =
        "fabriclift-elevation-bootstrap.exe --help | --version | --verify-install\n";
    if (!SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)) {
        static const char message[] = "Not verified: System32-only DLL search unavailable; no action.\n";
        ExitProcess(write_fixed(message, sizeof(message) - 1) ? 1 : 3);
    }
    const WCHAR *option = option_tail(GetCommandLineW());
    static VerifiedInstall install;
    DWORD status = 2;
    if (option && only_option(option, L"--version"))
        status = write_fixed(identity, sizeof(identity) - 1);
    else if (option && only_option(option, L"--help"))
        status = write_fixed(usage, sizeof(usage) - 1);
    else if (option && only_option(option, L"--verify-install")) {
        status = report(open_verified_install(&install));
        close_verified_install(&install);
    } else if (option) {
        char id[33], pid[11];
        if (dedicated_arguments(option, id, pid)) {
            if (open_verified_install(&install) != VERIFIED)
                status = 3;
            else
                status = run_verified_dedicated(&install, id, pid);
            // Dedicated mode holds the install and runtime through process teardown.
        }
    }
    ExitProcess(status);
}
