# FabricLift native elevation bootstrap (Windows x64)

**Validation candidate only. Do not register or elevate this candidate.**
The hosted MSVC compile check and the ordinary-user runtime check are separate
gates. Neither one tests a live machine installation.

`fabriclift-elevation-bootstrap.exe --verify-install` answers one question:
does **this running native image**, in its fixed machine installation, match
the separately protected version manifest along with the entire fixed worker
payload? It takes no path or digest arguments. Run as an ordinary user.
**That switch never starts the worker**, even on success.

## Operator interface

| Single literal switch | Exit | Meaning |
| --- | ---: | --- |
| `--verify-install` | 0 | All local install checks passed at inspection time; worker not started. |
| `--verify-install` | 3 | Not verified. Fixed diagnostic identifies the failed gate; no action. |
| `--version` | 0 | `fabriclift-elevation-bootstrap/v1` (interface identity, not trust). |
| `--help` | 0 | List the three public diagnostic switches. |
| `-Embedding` | 3/4 or worker status | Private COM startup. Scratch and ordinary tokens refuse before COM registration. |
| Other input, including `execute`, digests, paths or extra arguments | 2 | Refused, no output. |

Diagnostic output is ASCII on stdout with a final LF; nothing on stderr. Exit 1
means diagnostic output failed. A failed DLL-search guard refuses all modes
(3, or 1 if its diagnostic could not be written). Missing
required OS imports can prevent entry altogether. Switches are case-sensitive
and unquoted; space/tab delimit tokens. The image-name token is skipped,
never used to locate or authenticate a file. Diagnostics never echo input.

For exit 3: check that the **installed copy** was inspected, then have the
trusted installer inspect layout, ownership, file sharing, inventory and
reviewed pins. Do not relax permissions or generate replacement pins from the
files being diagnosed. A scratch, checkout or package-cache copy should fail.

## Installation and manifest ABI v1

`<ProgramFiles64>` is the OS's native machine Program Files directory, read
from `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\ProgramFilesDir` in the
64-bit registry view. Only a literal `REG_SZ` is accepted, never environment
expansion, caller input or per-user registry state.

```text
<ProgramFiles64>\FabricLift\Elevation\
    17.0.1-preview.2.sha256
    17.0.1-preview.2\
        fabriclift-elevation-bootstrap.exe
        fabriclift-elevated.exe
        fabriclift-elevated.dll
        fabriclift-elevated.deps.json
        fabriclift-elevated.runtimeconfig.json
```

The last four names and version match `ElevationInstallIdentity`. The
**sibling** manifest, not a file supplied by the worker or located via an
argument, is the local trust root. Trusted machine setup must authenticate
the build through an independent channel and provision the five reviewed
artifacts and pins in a protected tree **from creation**. Do not adopt a
formerly user-writable tree. Review includes the apphost and managed
configuration, not just the DLL. The manifest is not a publisher signature.
Administrators, SYSTEM, TrustedInstaller, the OS, and its machine registry
are trusted. Checks do not defend against their compromise or an untrusted
installer. Do not inspect during servicing.

Manifest bytes: ASCII, no BOM, LF only, including the final LF. Exact header
`FabricLift.Install.SHA256/v1 17.0.1-preview.2`, then **five** records in the
order shown above. Each record is 64 lowercase hex digits (SHA-256 over all
primary file bytes), **two ASCII spaces**, then the exact basename. No
comments, duplicate/reordered records, alternate paths or trailing bytes.
Each payload must be nonempty and at most 64 MiB. No manifest-generation
switch exists in the product.

### What passes

1. An accepted PE must have no CLR, TLS or delay imports. Its dependent-load flags restrict
   static DLL search to System32 on supported Windows; native entry calls
   `SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32)` before options.
   The build checks every named OS import against the reviewed `.def` files.
2. The mapped executable name must equal the expected NT path. The mapped
   OS KnownDLL `ntdll.dll`, `GetSystemWindowsDirectoryW`, fixed drive type
   and direct `QueryDosDeviceW` mapping must agree on the physical system
   volume. This v1 supports local NTFS on Windows 10 (1607+) / 11 x64.
   Program Files and Windows must be distinct top-level directories on the
   same drive, in the supported ASCII path grammar. UNC, substituted drives,
   redirected layouts, aliases and overlong paths fail closed.
3. Open from volume root through version directory, using the physical
   device path, no reparse traversal. Check normalized name, type, owner
   and DACL **on each handle**. Only SYSTEM, built-in Administrators or
   TrustedInstaller may own objects or have effective modification grants.
   Absent/null DACLs and unsupported ACE forms fail. Conservative grant
   checks do not subtract denies. Inherit-only grants do not apply to an
   existing object; every child is checked. Only the volume root may grant
   creation of unrelated entries; even there untrusted delete-child,
   write-attributes, ACL or ownership changes fail.
4. Enumerate the pinned version directory: exactly the five names, no extras,
   directories or reparse points. Open manifest and files without write or
   delete sharing; reject hard links. Pin handles through the decision. Compare
   a read-only data mapping of the installed EXE with the running image section
   via `NtAreMappedFilesTheSame`, not argv, PID, basename or digest alone.
   Microsoft CNG hashes the bytes read from each inspected handle.
5. Construct startup data for the fixed version directory and OS `SystemRoot`.
   The diagnostic does not change current directory, apply the environment
   block, or load a CLR.

### Dedicated local server and caller binding

Only exact `-Embedding` reaches the startup gates. No command line supplies a
transaction, PID or worker choice. `--dedicated` returns 2 even with valid
arguments. Trusted future setup must register only FabricLift's HKLM class
`{9A1F6055-0E01-5B39-83F2-DA9EFE419174}` with fixed protected
`ServerExecutable`. STRINGTABLE 101 is its en-US display label. This EXE
neither registers machine configuration nor requests elevation. The approved
client must initiate ordinary visible UAC from the interactive medium token.
Silent admin consent policy is refused. A full token is not a receipt for a
particular click; OS policy, trusted setup and the client consent path matter.

The server verifies and retains the install and runtime, sanitizes cwd and
environment, checks enabled administrator membership, full/high token and its
linked limited/medium token in a nonzero interactive session, then initializes
an MTA. Its absolute COM access descriptor grants local execution only to the
linked user and SYSTEM. Calls require authenticated WinNT packet privacy;
the caller must permit at least identification. No custom marshaler is supplied;
`EOAC_NO_CUSTOM_MARSHAL` and `EOAC_DISABLE_AAA` restrict COM. One
`REGCLS_SINGLEUSE` local class and an independent one-create guard expose
only `IUnknown`/`IDispatch` on the instance, with no type library.

| Synchronous method | Arguments in client order | Result |
| --- | --- | --- |
| `Bind` (DISPID 2) | canonical nonzero 32-lowercase-hex `VT_BSTR`, positive PID `VT_I4` | fresh 64-lowercase-hex `VT_BSTR` challenge |
| `Begin` (DISPID 1) | same ID, PID, challenge (`VT_BSTR`) | actual native server PID `VT_I4` |

`Invoke` accepts only `IID_NULL`, `DISPATCH_METHOD`, positional arguments in
reverse `DISPPARAMS` order and exact types/counts. BSTR lengths are counted in
bytes. Bind queries the current local RPC, takes a query/synchronize process
handle and returns 256 bits of CNG randomness. It grants no authority.
Both methods require the process token **and** the authenticated COM call's
effective token to match the server's linked user, session, authentication
LUID, medium integrity and limited elevation. The server reverts impersonation
before inspecting the captured token or doing any work.

[`RPC_QUERY_CLIENT_PID`](https://learn.microsoft.com/windows/win32/api/rpcasync/ns-rpcasync-rpc_call_attributes_v2_w)
works only for `ncalrpc`; `ClientPID` is a number, not a handle. The server
queries it inline on the RPC dispatch thread and refuses missing context,
wrong interface/opnum, anonymous, remote or unsupported calls. Begin checks
the private challenge, then checks the **original held process** alive on
both sides of a fresh caller check. If Bind's PID raced exit before pinning,
the dead caller cannot receive and use the reply. A different live PID
cannot use a forwarded challenge. No second process open in native code.

**Client ordering:** copy the returned PID, release the proxy, then authenticate
the server and pipes. No third application call or GC rendezvous is required.
The MTA controller revokes the class and, if still connected, calls
[`CoDisconnectObject`](https://learn.microsoft.com/windows/win32/api/combaseapi/nf-combaseapi-codisconnectobject)
on its own static dispatch object. The standard marshaler defers disconnect
until pending calls have returned. Only the controller's reference may remain
before entering the CLR. No pipe wait on an RPC thread. The absolute
30-second registration window covers both calls and connection rundown;
calls cannot extend it. Missing proof or delayed rundown refuses. The original process
handle stays open through the sealed worker's independent live process and
both pipe endpoint checks ([Windows PID lifetime](https://devblogs.microsoft.com/oldnewthing/20110107-00/?p=11803)).
The challenge is neither a command nor an authorization independent of the
calling process. A compromised caller or trusted machine administrator is
outside this boundary.

### Fixed worker hosting

Trusted setup must separately authenticate and provision a private **Windows
x64 Microsoft.NETCore.App 10.0.15 runtime** as a flat regular-file copy of
that redistributable's `shared\Microsoft.NETCore.App\10.0.15` directory:

```text
<ProgramFiles64>\FabricLift\Elevation\17.0.1-preview.2.runtime-10.0.15\
    .version
    coreclr.dll
    clrjit.dll
    System.Private.CoreLib.dll
    System.Runtime.dll
    ...remaining files from the same runtime redistributable...
```

The bootstrap checks the exact runtime directory on the anchored physical
system volume, validates the redistributable's build/version marker, pins
the exact 189-file name inventory, and verifies each nonempty file's
canonical path, ownership, DACL, regular-file type and single link. It
rejects nested directories, reparse points and invalid names. It holds the
install and runtime handles without write/delete sharing
(except the existing OS ancestor exceptions) through process teardown.
Runtime ACL and layout checks do not authenticate redistributable bytes;
the trusted installer must independently authenticate them and build the
private directory with protected permissions from creation. Do not
populate it from a formerly user-writable source. Missing or unsupported
runtime does not fall back to another patch, architecture, root or host.

The preparation routine replaces the entire environment with `SystemRoot` and
`DOTNET_EnableDiagnostics=0` and sets its current directory to the verified
version directory before loading `coreclr.dll` by physical path. Its DLL
load uses only the verified runtime directory and System32. The CLR receives
explicit verified framework/worker assembly paths and the fixed runtime
native search directory. The host calls the sealed `fabriclift-elevated.dll`
entry with exactly `["--dedicated", "<id>", "<pid>"]`. It does not launch the apphost or muxer or evaluate a
runtimeconfig, deps resolver, SDK/global.json, user runtime, servicing
location, or shared package/dependency cache. The worker must need only the
fixed framework and its embedded assets; extra dependencies are unsupported.
The apphost, deps and runtimeconfig remain part of the five-file seal, not
runtime inputs. `Environment.ProcessPath` denotes the native bootstrap.

These are prerequisites, not instructions to install this candidate.
Compile/static inspection and pure fixtures cannot verify a live UAC or
DCOM configuration. Live testing requires separate approval.

## Offline producer build and checks

The local remediation used Zig 0.15.2's **normal x64 MinGW `crt2.obj` and
`libmingw32`**, compiler stack protection and subsystem 10.0. LLD returned
0 but warned `_load_config_used not found, /dependentloadflag will have no
effect`. The PE had no load-config directory, a 40-byte TLS directory and
additional UCRT imports. **Neither `--help` nor policy tests ran on this
candidate.** The earlier `0xC000007B` is not a runtime result for this build.
Do not synthesize load config, patch either PE or disable validation.

Next validation requires an **existing x64 Native Tools Command Prompt**
(MSVC and Windows SDK), Python 3.11 and an ordinary medium-integrity token.
From repository root, with a **new external scratch directory**, run:

```text
py -3.11 -I -B native\FabricLift.Elevation.Bootstrap\build.py "%TEMP%\fabriclift-crt-check"
```

The build copies native inputs to scratch, keeps `/MT /GS` and
`/DEPENDENTLOADFLAG:0x800`, and never installs tools. Its small entry point
calls Microsoft's [`__security_init_cookie`](https://learn.microsoft.com/en-us/cpp/c-runtime-library/reference/security-init-cookie)
before entering native `main`. Neither executable needs the full CRT
argument, console or environment initialization. The four additional
Kernel32 calls read the process ID, thread ID, system time and performance
counter to initialize the security cookie. The verifier still checks actual
imports, loader flags, security-cookie storage and `asInvoker`, then requires
exact status/stdout/stderr from product `--help` before building or running
the policy fixture. No later test masks startup failure. CRT imports are
**not** enrolled automatically: any new import stops validation for review.
No package or machine installation is built.

The product expects 85 named imports, including the four CRT calls. New
imports beyond the prior 52-import guarded worker are limited to:

- Ole32: MTA initialization/teardown, explicit security, fixed in-memory
  factory publication/revocation, own-instance disconnect, brief caller identification and reversion.
- OleAut32: counted BSTR byte length and allocation only. No `Invoke`,
  coercion, type-library loading or variant manipulation helpers.
- Rpcrt4: `RpcServerInqCallAttributesW` for the *current* local call and
  `RpcServerTestCancel(NULL)` to require an active, uncancelled call.
- BCrypt: `BCryptGenRandom` for the per-instance challenge.
- Advapi32: construct the local-only descriptor; inspect process, linked and
  call-thread tokens. Kernel32: open/identify/hold the limited process, wait
  on its state, serialize dispatch and bound the lifetime with event/clock.

Actual linked imports must equal the lists; nothing is enrolled automatically.
The fixture does not link the server translation units or accept COM/RPC DLLs.
It runs the same admission reducer against deterministic process objects,
RPC identities, clock and random data. Cases include death before pin with
lost reply, replacement before/during Begin, wrong token/PID, missing/changed
challenge, invalid grammar, replay, expiry and one successful commit.
The resource verifier requires the product's exact en-US string block
(#7, slot 5) and `asInvoker` manifest #1; the fixture has only the manifest.
Neither may declare `autoElevate`. Do not loosen either import or resource
checks to accommodate unexpected linker output.

The [PR compile check](../../.github/workflows/native-validation.yml) passes
`--compile-only` to the same script. It requires the same static checks on
both executables, but does not run them. For same-repository PRs, successful
builds retain only those two images as a short-lived CI artifact, separate
from NuGet release artifacts. A green compile check is **not** a passing
runtime test or authorization to install the helper.

Compile-only command from the x64 Native Tools prompt at repository root:

```text
py -3.11 -I -B native\FabricLift.Elevation.Bootstrap\build.py --compile-only "%TEMP%\fabriclift-consent-build"
```

To test a trusted CI build without installing MSVC locally, take the artifact
from the same repository and reviewed commit. Extract it into a new directory
outside the checkout and check both files' SHA-256 values against the compile
job log. Using the matching checkout and a **non-elevated** PowerShell, run:

```powershell
py -3.11 -I -B .\native\FabricLift.Elevation.Bootstrap\verify.py --with-policy-tests "$env:TEMP\fabriclift-crt-check\fabriclift-elevation-bootstrap.exe"
```

The verifier checks both images before running each in scratch. It neither
registers the helper nor requests UAC.

Tests cover fixed context and hostile paths, raw Windows ACL fixtures, exact
directory inventory, byte-identical but distinct backing files, strict
manifest parsing and CNG hashes. Interface checks include a false argv image
name and a correctly hashed user-owned layout with spoofed Program Files,
PATH and CLR variables. A passing test suite **does not verify a live
installation**. No admin token, protected directory creation, ACL changes,
registration, managed build, UAC, worker start or cluster operations needed.
