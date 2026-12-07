// One MTA local server, one class, one dispatch object. No persistent registration.
#include "install.h"
#include <objbase.h>
#include "begin-data.h"
#include "peer.h"

static const CLSID clsid = {0x9a1f6055,0x0e01,0x5b39,{0x83,0xf2,0xda,0x9e,0xfe,0x41,0x91,0x74}};
static Binding binding;
static SRWLOCK lock = SRWLOCK_INIT;
static HANDLE finished, drained;
// Controller owns one reference to each static object until process teardown.
static LONG created, references = 1, factory_references = 1;

static ULONGLONG clock_ms(void) { return GetTickCount64(); }
static const BindingOps ops = { clock_ms, rpc_dispatch_pid, pin_peer, peer_alive, same_split_flow, random_challenge };

static ULONG STDMETHODCALLTYPE add_ref(IDispatch *self)
{
    (void)self;
    return (ULONG)InterlockedIncrement(&references);
}

static ULONG STDMETHODCALLTYPE release(IDispatch *self)
{
    (void)self;
    ULONG count = (ULONG)InterlockedDecrement(&references);
    if (count == 1) {
        SetEvent(drained);
        SetEvent(finished); // Includes abandoning the object before commit.
    }
    return count;
}

static HRESULT STDMETHODCALLTYPE query(IDispatch *self, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!IsEqualIID(iid, &IID_IUnknown) && !IsEqualIID(iid, &IID_IDispatch)) return E_NOINTERFACE;
    add_ref(self);
    *out = self;
    return S_OK;
}

static HRESULT STDMETHODCALLTYPE type_count(IDispatch *self, UINT *count)
{
    (void)self;
    if (!count) return E_POINTER;
    *count = 0;
    return S_OK;
}

static HRESULT STDMETHODCALLTYPE type_info(IDispatch *self, UINT index, LCID locale, ITypeInfo **out)
{
    (void)self; (void)index; (void)locale;
    if (!out) return E_POINTER;
    *out = NULL;
    return DISP_E_BADINDEX;
}

static HRESULT STDMETHODCALLTYPE names(IDispatch *self, REFIID iid, LPOLESTR *strings,
                                       UINT count, LCID locale, DISPID *out)
{
    (void)self; (void)locale;
    if (!out) return E_POINTER;
    for (UINT i = 0; i < count; ++i) out[i] = DISPID_UNKNOWN;
    if (!iid || !IsEqualIID(iid, &IID_NULL)) return DISP_E_UNKNOWNINTERFACE;
    if (!strings || count != 1 || !strings[0]) return E_INVALIDARG;
    *out = equals(strings[0], L"Bind") ? 2 : equals(strings[0], L"Begin") ? 1 : DISPID_UNKNOWN;
    return *out == DISPID_UNKNOWN ? DISP_E_UNKNOWNNAME : S_OK;
}

static HRESULT STDMETHODCALLTYPE invoke(IDispatch *self, DISPID member, REFIID iid, LCID locale,
    WORD flags, DISPPARAMS *params, VARIANT *result, EXCEPINFO *exception, UINT *argument)
{
    (void)self; (void)locale;
    HRESULT hr = E_ACCESSDENIED;
    if (result) *result = (VARIANT){0};
    if (exception) *exception = (EXCEPINFO){0};
    if (argument) *argument = 0;
    AcquireSRWLockExclusive(&lock);
    BOOL bind = member == 2;
    if (!result || !params || !iid || !IsEqualIID(iid, &IID_NULL) ||
        (!bind && member != 1) || flags != DISPATCH_METHOD || params->cNamedArgs ||
        !params->rgvarg || params->cArgs != (bind ? 2u : 3u)) goto reject;
    // Arguments are reversed. Never coerce, clear, invoke or retain input VARIANTs.
    const VARIANTARG *v = params->rgvarg;
    const VARIANTARG *pid = &v[bind ? 0 : 1], *id = &v[bind ? 1 : 2];
    if (V_VT(pid) != VT_I4 || V_VT(id) != VT_BSTR || (!bind && V_VT(v) != VT_BSTR)) goto reject;
    Call c = { .member = member, .flags = flags, .count = params->cArgs,
        .pid_type = V_VT(pid), .id_type = V_VT(id), .pid = V_I4(pid), .id = V_BSTR(id),
        .id_bytes = SysStringByteLen(V_BSTR(id)) };
    if (!bind) {
        c.challenge_type = V_VT(v);
        c.challenge = V_BSTR(v);
        c.challenge_bytes = SysStringByteLen(V_BSTR(v));
    }
    if (!admit(&binding, &c, &ops)) goto reject;
    if (bind) {
        BSTR answer = SysAllocStringLen(binding.challenge, ARRAYSIZE(binding.challenge));
        if (!answer) goto reject;
        V_BSTR(result) = answer;
        V_VT(result) = VT_BSTR;
    } else {
        DWORD server = GetCurrentProcessId();
        if (!server || server > MAXLONG) goto reject;
        V_I4(result) = (LONG)server;
        V_VT(result) = VT_I4;
    }
    hr = S_OK;
    goto done;
reject:
    refuse(&binding);
done:
    ReleaseSRWLockExclusive(&lock);
    if (FAILED(hr) || !bind) SetEvent(finished);
    return hr;
}

static IDispatchVtbl dispatch_methods = {query, add_ref, release, type_count, type_info, names, invoke};
static IDispatch dispatch = { &dispatch_methods };

static ULONG STDMETHODCALLTYPE factory_add(IClassFactory *self)
{
    (void)self;
    return (ULONG)InterlockedIncrement(&factory_references);
}

static ULONG STDMETHODCALLTYPE factory_release(IClassFactory *self)
{
    (void)self;
    return (ULONG)InterlockedDecrement(&factory_references);
}

static HRESULT STDMETHODCALLTYPE factory_query(IClassFactory *self, REFIID iid, void **out)
{
    if (!out) return E_POINTER;
    *out = NULL;
    if (!IsEqualIID(iid, &IID_IUnknown) && !IsEqualIID(iid, &IID_IClassFactory)) return E_NOINTERFACE;
    factory_add(self);
    *out = self;
    return S_OK;
}

static HRESULT STDMETHODCALLTYPE create(IClassFactory *self, IUnknown *outer, REFIID iid, void **out)
{
    (void)self;
    if (!out) return E_POINTER;
    *out = NULL;
    if (outer) return CLASS_E_NOAGGREGATION;
    if (InterlockedCompareExchange(&created, 1, 0) || clock_ms() >= binding.deadline) return CLASS_E_CLASSNOTAVAILABLE;
    HRESULT hr = query(&dispatch, iid, out);
    if (FAILED(hr)) SetEvent(finished);
    return hr;
}

static HRESULT STDMETHODCALLTYPE lock_server(IClassFactory *self, BOOL hold)
{
    (void)self; (void)hold;
    return S_OK; // COM's implicit factory locks cannot extend this process's absolute deadline.
}

static IClassFactoryVtbl factory_methods = {factory_query, factory_add, factory_release, create, lock_server};
static IClassFactory factory = { &factory_methods };

static BOOL wait_in_budget(HANDLE event)
{
    ULONGLONG now = clock_ms();
    return now < binding.deadline &&
        WaitForSingleObject(event, (DWORD)(binding.deadline - now)) == WAIT_OBJECT_0 &&
        clock_ms() < binding.deadline;
}

DWORD serve_dedicated(void)
{
    if (!prepare_peer_security() || FAILED(CoInitializeEx(NULL, COINIT_MULTITHREADED))) return 3;
    DWORD cookie;
    if (FAILED(initialize_com_security()) ||
        !(finished = CreateEventW(NULL, TRUE, FALSE, NULL)) ||
        !(drained = CreateEventW(NULL, TRUE, FALSE, NULL))) goto shutdown;
    binding.deadline = clock_ms() + 30000;
    if (FAILED(CoRegisterClassObject(&clsid, (IUnknown *)&factory, CLSCTX_LOCAL_SERVER,
                                     REGCLS_SINGLEUSE, &cookie))) goto shutdown;
    BOOL ready = wait_in_budget(finished);
    // Never block the controlling thread indefinitely behind an RPC thread. On
    // timeout/contended rundown, process exit releases all pins and registrations.
    if (!TryAcquireSRWLockExclusive(&lock)) ExitProcess(3);
    ready = ready && binding.phase == COMMITTED && peer_alive();
    if (!ready) refuse(&binding);
    ReleaseSRWLockExclusive(&lock);
    if (CoRevokeClassObject(cookie) != S_OK || !ready) ExitProcess(3);
    // Disconnect this object only. The standard marshaler defers disconnection
    // until pending calls have returned. Its final Release is our reply barrier;
    // neither the RPC thread nor a client retaining its proxy waits on a pipe here.
    if (InterlockedCompareExchange(&references, 0, 0) != 1 &&
        CoDisconnectObject((IUnknown *)&dispatch, 0) != S_OK) ExitProcess(3);
    if (!wait_in_budget(drained) || !TryAcquireSRWLockExclusive(&lock)) ExitProcess(3);
    ready = binding.phase == COMMITTED && InterlockedCompareExchange(&references, 0, 0) == 1 && peer_alive();
    refuse(&binding);
    ReleaseSRWLockExclusive(&lock);
    if (!ready) ExitProcess(3);
    char digits[11], *p = digits + sizeof(digits) - 1;
    DWORD value = binding.pid;
    *p = 0;
    do { *--p = (char)('0' + value % 10); value /= 10; } while (value);
    CoUninitialize();
    return peer_alive() ? run_prepared_dedicated(binding.id, p) : 3;
shutdown:
    CoUninitialize();
    return 3;
}
