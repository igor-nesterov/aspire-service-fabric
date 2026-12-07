// Shared by the serialized server dispatcher and deterministic ordinary-token tests.
#ifndef FABRICLIFT_BEGIN_DATA_H
#define FABRICLIFT_BEGIN_DATA_H
#include <oaidl.h>
#include <oleauto.h>

enum Phase { FRESH, BOUND, COMMITTED, CLOSED };
typedef struct {
    enum Phase phase;
    ULONGLONG deadline;
    DWORD pid;
    char id[33];
    WCHAR challenge[64];
} Binding;

typedef struct {
    DISPID member;
    WORD flags;
    UINT count, named;
    VARTYPE pid_type, id_type, challenge_type;
    LONG pid;
    const WCHAR *id, *challenge;
    UINT id_bytes, challenge_bytes;
} Call;

// Only these fixed, process-private operations vary between product and fixture.
typedef struct {
    ULONGLONG (*now)(void);
    DWORD (*rpc_pid)(void);
    BOOL (*pin)(DWORD);
    BOOL (*alive)(void);
    BOOL (*same_flow)(void);
    BOOL (*random_hex)(WCHAR out[64]);
} BindingOps;

static BOOL refuse(Binding *b)
{
    b->phase = CLOSED;
    SecureZeroMemory(b->challenge, sizeof(b->challenge));
    return FALSE;
}

static BOOL admit(Binding *b, const Call *c, const BindingOps *ops)
{
    BOOL bind = c->member == 2;
    if (ops->now() >= b->deadline || c->flags != DISPATCH_METHOD || c->named ||
        (bind ? (b->phase != FRESH || c->count != 2) :
         (c->member != 1 || b->phase != BOUND || c->count != 3)) ||
        c->pid_type != VT_I4 || c->id_type != VT_BSTR || c->pid <= 0 ||
        !c->id || c->id_bytes != 32 * sizeof(WCHAR)) return refuse(b);

    BOOL nonzero = FALSE;
    for (DWORD i = 0; i < 32; ++i) {
        WCHAR x = c->id[i];
        if (!((x >= L'0' && x <= L'9') || (x >= L'a' && x <= L'f')) ||
            (!bind && x != (WCHAR)b->id[i])) return refuse(b);
        nonzero |= x != L'0';
    }
    if (!nonzero) return refuse(b);
    DWORD pid = (DWORD)c->pid;
    if (bind) {
        // This lookup can race process exit. Bind never grants authority.
        if (ops->rpc_pid() != pid || !ops->pin(pid) || !ops->alive() ||
            !ops->same_flow() || !ops->alive() || !ops->random_hex(b->challenge) ||
            ops->now() >= b->deadline) return refuse(b);
        for (DWORD i = 0; i < 32; ++i) b->id[i] = (char)c->id[i];
        b->id[32] = 0;
        b->pid = pid;
        b->phase = BOUND;
        return TRUE;
    }
    if (pid != b->pid || c->challenge_type != VT_BSTR || !c->challenge ||
        c->challenge_bytes != sizeof(b->challenge)) return refuse(b);
    volatile unsigned diff = 0;
    for (DWORD i = 0; i < 64; ++i) diff |= b->challenge[i] ^ c->challenge[i];
    // No second OpenProcess. Bracket THIS call's OS observation with liveness
    // of the exact process object held since before the challenge was returned.
    if (diff || !ops->alive() || ops->rpc_pid() != b->pid || !ops->same_flow() ||
        !ops->alive() || ops->now() >= b->deadline) return refuse(b);
    SecureZeroMemory(b->challenge, sizeof(b->challenge));
    b->phase = COMMITTED;
    return TRUE;
}
#endif
