# FabricLift native installation diagnostic (Windows x64)

**Validation candidate only. No verified installation or privileged execution.**
The hosted MSVC compile check and the ordinary-user runtime check are separate
gates. Neither one tests a live machine installation.

`fabriclift-elevation-bootstrap.exe --verify-install` answers one question:
does **this running native image**, in its fixed machine installation, match
the separately protected version manifest along with the entire fixed worker
payload? It takes no path or digest arguments. Run as an ordinary user.
**It never starts the worker or enables execution**, even on success.

## Operator interface

| Single literal switch | Exit | Meaning |
| --- | ---: | --- |
| `--verify-install` | 0 | All local install checks passed at inspection time; no execution mode. |
| `--verify-install` | 3 | Not verified. Fixed diagnostic identifies the failed gate; no action. |
| `--version` | 0 | `fabriclift-elevation-bootstrap/v1` (interface identity, not trust). |
| `--help` | 0 | List the three switches. |
| Other input, including `execute`, IDs, digests, paths or extra arguments | 2 | Refused, no output. |

Output is ASCII on stdout with a final LF; nothing on stderr. Exit 1 means
output failed. A failed DLL-search guard refuses all modes (3). Missing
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
   Only allowlisted Kernel32, Advapi32, BCrypt and Ntdll functions are imported.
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
5. Construct startup **data only**: absolute worker is the fixed
   `fabriclift-elevated.exe`; working directory is the verified version
   directory; Unicode environment block is exactly `SystemRoot=<OS Windows
   directory>\0\0`. No inherited entries, `PATH`, CLR hooks, profiling flags,
   current-directory probes or tool-cache fallback. Nothing changes the
   current directory, applies this block, or starts a CLR.

### What does not pass from this check to a future run

Success describes a read-only snapshot; it is not a capability, receipt,
proof of runtime selection or workload authorization. Handles close before
return. Output from a different/untrusted program is not an attestation.
There is no new registration, publisher validation, protected manifest
provisioning, framework/runtime proof, caller or policy check, transaction
reservation, launch or lifecycle operation here. Existing managed setup does
not install this layout. **Do not register or elevate this candidate.**

Any future protected entry would need separately approved trusted setup and
activation, repeat checks within its own protected lifetime, bind the exact
worker and machine runtime, and consume only a fixed verified startup context.
It must not treat a prior diagnostic, transaction ID or request digest as
permission. The existing dedicated lifecycle owner remains the only intended
operation owner; the CLI/shim is not a launcher.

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
before entering the diagnostic. Neither executable needs the full CRT
argument, console or environment initialization. The four additional
Kernel32 calls read the process ID, thread ID, system time and performance
counter to initialize the security cookie. The verifier still checks actual
imports, loader flags, security-cookie storage and `asInvoker`, then requires
exact status/stdout/stderr from product `--help` before building or running
the policy fixture. No later test masks startup failure. CRT imports are
**not** enrolled automatically: any new import stops validation for review.
No package or machine installation is built.

The [PR compile check](../../.github/workflows/native-validation.yml) passes
`--compile-only` to the same script. It requires the same static checks on
both executables, but does not run them. For same-repository PRs, successful
builds retain only those two images as a short-lived CI artifact, separate
from NuGet release artifacts. A green compile check is **not** a passing
runtime test or authorization to install the helper.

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
