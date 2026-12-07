#include "install.h"
#include <stddef.h>

const WCHAR *const files[CONSTITUENTS] = {
    ENTRY_NAME, WORKER_NAME, L"fabriclift-elevated.dll",
    L"fabriclift-elevated.deps.json", L"fabriclift-elevated.runtimeconfig.json"
};

DWORD chars(const WCHAR *s)
{
    DWORD i = 0;
    while (s[i]) ++i;
    return i;
}

BOOL equals(const WCHAR *s, const WCHAR *t)
{
    while (*s && *s == *t) { ++s; ++t; }
    return *s == *t;
}

// Also permits out == a. Inputs are always NUL-terminated, not manifest bytes.
BOOL join(WCHAR *out, DWORD cap, const WCHAR *a, const WCHAR *b)
{
    DWORD i = 0;
    while (*a && i < cap) out[i++] = *a++;
    while (*b && i < cap) out[i++] = *b++;
    if (i == cap) return FALSE;
    out[i] = 0;
    return TRUE;
}

// Narrow Windows v1 layout: two top-level OS directories on the same drive.
// Excludes alternate namespaces, aliases (~), ADS, separators and dot segments.
static BOOL os_directory(const WCHAR *s)
{
    if (s[0] < L'A' || s[0] > L'Z' || s[1] != L':' || s[2] != L'\\')
        return FALSE;
    DWORD i = 3;
    for (; s[i]; ++i) {
        WCHAR c = s[i];
        if (!((c >= L'A' && c <= L'Z') || (c >= L'a' && c <= L'z') ||
              (c >= L'0' && c <= L'9') || c == L' ' || c == L'-' || c == L'_'))
            return FALSE;
    }
    return i > 3 && s[3] != L' ' && s[i-1] != L' ';
}

BOOL make_context(StartupContext *ctx, const WCHAR *pf, const WCHAR *windows)
{
    if (!os_directory(pf) || !os_directory(windows) || pf[0] != windows[0])
        return FALSE;
    int order = CompareStringOrdinal(pf, -1, windows, -1, TRUE);
    if (order != CSTR_LESS_THAN && order != CSTR_GREATER_THAN) return FALSE;
    if (!join(ctx->directory, PATH_CAP, pf, INSTALL_SUFFIX) ||
        !join(ctx->worker, PATH_CAP, ctx->directory, L"\\" WORKER_NAME) ||
        !join(ctx->environment, PATH_CAP - 1, L"SystemRoot=", windows))
        return FALSE;
    ctx->environment[chars(ctx->environment) + 1] = 0;
    return TRUE;
}

static BOOL consume(const BYTE **p, DWORD *left, const char *literal)
{
    while (*literal) {
        if (!*left || **p != (BYTE)*literal++) return FALSE;
        ++*p; --*left;
    }
    return TRUE;
}

static int nibble(BYTE c)
{
    if (c >= '0' && c <= '9') return c - '0';
    if (c >= 'a' && c <= 'f') return c - 'a' + 10;
    return -1;
}

BOOL parse_manifest(const BYTE *p, DWORD left, Pins pins)
{
    if (!consume(&p, &left, "FabricLift.Install.SHA256/v1 " INSTALL_VERSION "\n"))
        return FALSE;
    for (DWORD f = 0; f < CONSTITUENTS; ++f) {
        if (left < 2 * DIGEST_BYTES) return FALSE;
        for (DWORD i = 0; i < DIGEST_BYTES; ++i) {
            int high = nibble(*p++), low = nibble(*p++);
            if (high < 0 || low < 0) return FALSE;
            pins[f][i] = (BYTE)((high << 4) | low);
        }
        left -= 2 * DIGEST_BYTES;
        if (!consume(&p, &left, "  ")) return FALSE;
        for (const WCHAR *name = files[f]; *name; ++name) {
            if (!left || *p++ != *name) return FALSE;
            --left;
        }
        if (!consume(&p, &left, "\n")) return FALSE;
    }
    return !left;
}

static BOOL trusted(PSID sid, PSID installer)
{
    return IsWellKnownSid(sid, WinLocalSystemSid) ||
           IsWellKnownSid(sid, WinBuiltinAdministratorsSid) || EqualSid(sid, installer);
}

BOOL safe_descriptor(PSECURITY_DESCRIPTOR sd, BOOL volume_root, PSID installer)
{
    PSID owner;
    PACL acl;
    BOOL present, defaulted;
    if (!sd || !IsValidSecurityDescriptor(sd) ||
        !GetSecurityDescriptorOwner(sd, &owner, &defaulted) || !owner ||
        !IsValidSid(owner) || !trusted(owner, installer) ||
        !GetSecurityDescriptorDacl(sd, &present, &acl, &defaulted) || !present ||
        !acl || !IsValidAcl(acl) ||
        (acl->AclRevision != ACL_REVISION && acl->AclRevision != ACL_REVISION_DS))
        return FALSE;

    DWORD allowed = FILE_GENERIC_READ | FILE_GENERIC_EXECUTE | GENERIC_READ | GENERIC_EXECUTE;
    if (volume_root) allowed |= FILE_ADD_FILE | FILE_ADD_SUBDIRECTORY;
    for (DWORD i = 0; i < acl->AceCount; ++i) {
        ACCESS_ALLOWED_ACE *ace; // Simple allow/deny ACEs have identical layouts.
        if (!GetAce(acl, i, (void **)&ace) ||
            (ace->Header.AceFlags & ~(VALID_INHERIT_FLAGS | INHERITED_ACE)) ||
            (ace->Header.AceType != ACCESS_ALLOWED_ACE_TYPE &&
             ace->Header.AceType != ACCESS_DENIED_ACE_TYPE) ||
            ace->Header.AceSize < offsetof(ACCESS_ALLOWED_ACE, SidStart) + sizeof(SID) - sizeof(DWORD))
            return FALSE;
        PSID sid = (PSID)&ace->SidStart;
        if (GetSidLengthRequired(((SID *)sid)->SubAuthorityCount) >
            ace->Header.AceSize - offsetof(ACCESS_ALLOWED_ACE, SidStart) || !IsValidSid(sid))
            return FALSE;
        // No new object is created. Each existing child is checked independently.
        if (ace->Header.AceType == ACCESS_ALLOWED_ACE_TYPE &&
            !(ace->Header.AceFlags & INHERIT_ONLY_ACE) && (ace->Mask & ~allowed) &&
            !trusted(sid, installer))
            return FALSE;
    }
    return TRUE;
}
