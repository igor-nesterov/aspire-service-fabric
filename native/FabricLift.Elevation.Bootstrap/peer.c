// Process-local identity and COM admission for the sealed FabricLift server.
#include "install.h"
#include <objbase.h>
#include <oaidl.h>
#include <rpc.h>
#include <rpcasync.h>
#include <bcrypt.h>
#include "peer.h"

typedef union {
    TOKEN_USER user;
    TOKEN_MANDATORY_LABEL label;
    BYTE bytes[sizeof(TOKEN_USER) + SECURITY_MAX_SID_SIZE];
} SidBuffer;

typedef struct {
    SidBuffer user;
    DWORD session;
    LUID logon;
} Identity;

static Identity medium;
static HANDLE held; // Intentionally retained through CLR execution and process teardown.
static DWORD held_pid;
static SECURITY_DESCRIPTOR descriptor;
static union { ACL align; BYTE bytes[512]; } access_acl;
static union { SID align; BYTE bytes[SECURITY_MAX_SID_SIZE]; } system_sid;

static BOOL identity(HANDLE token, TOKEN_ELEVATION_TYPE elevation,
                     WELL_KNOWN_SID_TYPE integrity, Identity *out)
{
    DWORD n;
    TOKEN_ELEVATION_TYPE type;
    TOKEN_STATISTICS stats;
    SidBuffer label;
    if (!GetTokenInformation(token, TokenUser, &out->user, sizeof(out->user), &n) ||
        !IsValidSid(out->user.user.User.Sid) ||
        !GetTokenInformation(token, TokenElevationType, &type, sizeof(type), &n) || type != elevation ||
        !GetTokenInformation(token, TokenIntegrityLevel, &label, sizeof(label), &n) ||
        !IsWellKnownSid(label.label.Label.Sid, integrity) ||
        !GetTokenInformation(token, TokenSessionId, &out->session, sizeof(out->session), &n) ||
        !out->session ||
        !GetTokenInformation(token, TokenStatistics, &stats, sizeof(stats), &n)) return FALSE;
    out->logon = stats.AuthenticationId;
    return TRUE;
}

static BOOL prompt_policy(const WCHAR *name, DWORD *value)
{
    DWORD size = sizeof(*value);
    return RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System",
                        name, RRF_RT_REG_DWORD | RRF_SUBKEY_WOW6464KEY,
                        NULL, value, &size) == ERROR_SUCCESS && size == sizeof(*value);
}

BOOL prepare_peer_security(void)
{
    DWORD lua, prompt, n;
    HANDLE own;
    TOKEN_LINKED_TOKEN linked = {0};
    Identity high;
    if (!prompt_policy(L"EnableLUA", &lua) || lua != 1 ||
        !prompt_policy(L"ConsentPromptBehaviorAdmin", &prompt) || prompt < 1 || prompt > 5 ||
        !OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &own)) return FALSE;
    BOOL ok = identity(own, TokenElevationTypeFull, WinHighLabelSid, &high) &&
        GetTokenInformation(own, TokenLinkedToken, &linked, sizeof(linked), &n) &&
        identity(linked.LinkedToken, TokenElevationTypeLimited, WinMediumLabelSid, &medium) &&
        high.session == medium.session && EqualSid(high.user.user.User.Sid, medium.user.user.User.Sid);
    if (linked.LinkedToken) CloseHandle(linked.LinkedToken);
    CloseHandle(own);
    if (!ok) return FALSE;

    SidBuffer interactive;
    BOOL member = FALSE;
    n = sizeof(interactive);
    if (!CreateWellKnownSid(WinInteractiveSid, NULL, &interactive, &n) ||
        !CheckTokenMembership(NULL, &interactive, &member) || !member) return FALSE;
    n = sizeof(system_sid);
    const DWORD local = COM_RIGHTS_EXECUTE | COM_RIGHTS_EXECUTE_LOCAL;
    return CreateWellKnownSid(WinLocalSystemSid, NULL, &system_sid, &n) &&
        InitializeSecurityDescriptor(&descriptor, SECURITY_DESCRIPTOR_REVISION) &&
        SetSecurityDescriptorOwner(&descriptor, &system_sid, FALSE) &&
        SetSecurityDescriptorGroup(&descriptor, &system_sid, FALSE) &&
        InitializeAcl(&access_acl.align, sizeof(access_acl), ACL_REVISION) &&
        AddAccessAllowedAce(&access_acl.align, ACL_REVISION, local, &system_sid) &&
        AddAccessAllowedAce(&access_acl.align, ACL_REVISION, local, medium.user.user.User.Sid) &&
        SetSecurityDescriptorDacl(&descriptor, TRUE, &access_acl.align, FALSE) &&
        IsValidSecurityDescriptor(&descriptor);
}

HRESULT initialize_com_security(void)
{
    SOLE_AUTHENTICATION_SERVICE service = { RPC_C_AUTHN_WINNT, RPC_C_AUTHZ_NONE, NULL, E_FAIL };
    HRESULT hr = CoInitializeSecurity(&descriptor, 1, &service, NULL,
        RPC_C_AUTHN_LEVEL_PKT_PRIVACY, RPC_C_IMP_LEVEL_IDENTIFY, NULL,
        EOAC_NO_CUSTOM_MARSHAL | EOAC_DISABLE_AAA, NULL);
    return FAILED(hr) ? hr : service.hr;
}

DWORD rpc_dispatch_pid(void)
{
    RPC_CALL_ATTRIBUTES_V2_W a = {0};
    a.Version = 2;
    a.Flags = RPC_QUERY_CLIENT_PID | RPC_QUERY_IS_CLIENT_LOCAL;
    // Called inline, in IDispatch::Invoke on the MTA RPC thread. The documented
    // PID flag is supported only on ncalrpc. No STA hop, proxy callback or fallback.
    if (RpcServerInqCallAttributesW(NULL, &a) != RPC_S_OK ||
        a.IsClientLocal != rcclLocal || a.NullSession || a.KernelModeCaller ||
        a.AuthenticationService != RPC_C_AUTHN_WINNT || a.AuthenticationLevel < RPC_C_AUTHN_LEVEL_PKT_PRIVACY ||
        RpcServerTestCancel(NULL) != RPC_S_CALL_IN_PROGRESS ||
        !IsEqualGUID(&a.InterfaceUuid, &IID_IDispatch) || a.OpNum != 6 ||
        (ULONG_PTR)a.ClientPID > MAXLONG) return 0;
    return (DWORD)(ULONG_PTR)a.ClientPID;
}

BOOL pin_peer(DWORD pid)
{
    if (held || !pid) return FALSE;
    held = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION | SYNCHRONIZE, FALSE, pid);
    if (!held || GetProcessId(held) != pid) return FALSE;
    held_pid = pid;
    return TRUE;
}

BOOL peer_alive(void)
{
    return held && held_pid && WaitForSingleObject(held, 0) == WAIT_TIMEOUT;
}

static BOOL matches_medium(HANDLE token)
{
    Identity client;
    return identity(token, TokenElevationTypeLimited, WinMediumLabelSid, &client) &&
        client.session == medium.session && EqualSid(client.user.user.User.Sid, medium.user.user.User.Sid) &&
        client.logon.HighPart == medium.logon.HighPart && client.logon.LowPart == medium.logon.LowPart;
}

BOOL same_split_flow(void)
{
    HANDLE token;
    if (!held || !OpenProcessToken(held, TOKEN_QUERY, &token)) return FALSE;
    BOOL ok = matches_medium(token);
    CloseHandle(token);
    if (!ok || CoImpersonateClient() != S_OK) return FALSE;
    // Only query effective credentials. No privileged action while impersonating.
    ok = OpenThreadToken(GetCurrentThread(), TOKEN_QUERY, TRUE, &token);
    if (CoRevertToSelf() != S_OK) ExitProcess(3);
    if (!ok) return FALSE;
    ok = matches_medium(token);
    CloseHandle(token);
    return ok;
}

BOOL random_challenge(WCHAR out[64])
{
    static const WCHAR hex[] = L"0123456789abcdef";
    BYTE bytes[32] = {0};
    BOOL ok = BCRYPT_SUCCESS(BCryptGenRandom(NULL, bytes, sizeof(bytes), BCRYPT_USE_SYSTEM_PREFERRED_RNG));
    if (ok) {
        for (DWORD i = 0; i < sizeof(bytes); ++i) {
            out[2*i] = hex[bytes[i] >> 4];
            out[2*i+1] = hex[bytes[i] & 15];
        }
    }
    SecureZeroMemory(bytes, sizeof(bytes));
    return ok;
}
