#ifndef FABRICLIFT_INSTALL_H
#define FABRICLIFT_INSTALL_H
#define WIN32_LEAN_AND_MEAN
#include <windows.h>

#define INSTALL_VERSION "17.0.1-preview.2"
#define WIDEN_(x) L##x
#define WIDEN(x) WIDEN_(x)
#define VERSION_W WIDEN(INSTALL_VERSION)
#define ENTRY_NAME L"fabriclift-elevation-bootstrap.exe"
#define WORKER_NAME L"fabriclift-elevated.exe"
#define WORKER_DLL L"fabriclift-elevated.dll"
#define INSTALL_SUFFIX L"\\FabricLift\\Elevation\\" VERSION_W
#define CONSTITUENTS 5
#define PATH_CAP 512
#define DIGEST_BYTES 32
typedef BYTE Pins[CONSTITUENTS][DIGEST_BYTES];
extern const WCHAR *const files[CONSTITUENTS];

// Data only. No token, argv, executable selector, or inherited environment.
typedef struct {
    WCHAR directory[PATH_CAP];
    WCHAR worker[PATH_CAP];
    WCHAR environment[PATH_CAP]; // double-NUL terminated
} StartupContext;

DWORD chars(const WCHAR *s);
BOOL equals(const WCHAR *s, const WCHAR *t);
BOOL join(WCHAR *out, DWORD cap, const WCHAR *a, const WCHAR *b);
BOOL make_context(StartupContext *ctx, const WCHAR *program_files, const WCHAR *windows);
BOOL parse_manifest(const BYTE *data, DWORD length, Pins pins);
BOOL matches_pin(HANDLE file, const BYTE pin[DIGEST_BYTES]);
BOOL backing_is_image(HANDLE file);
BOOL exact_directory(HANDLE dir);
BOOL safe_descriptor(PSECURITY_DESCRIPTOR sd, BOOL volume_root, PSID installer);
BOOL protected_acl(HANDLE h, BOOL volume_root, PSID installer);
BOOL disk_object(HANDLE h, const WCHAR *expected, BOOL directory);

typedef enum {
    VERIFIED, NOT_INSTALLED_IMAGE, LOCATION_UNPROVEN, UNSAFE_CHAIN,
    BAD_CONTENTS, BAD_MANIFEST, UNSAFE_FILE, WRONG_BACKING, WRONG_DIGEST
} InstallResult;

// Install seal alone is not a CLR/runtime trust proof or workload authorization.
typedef struct {
    StartupContext context;
    WCHAR volume[PATH_CAP];
    HANDLE held[5 + 1 + CONSTITUENTS];
    DWORD count;
} VerifiedInstall;

InstallResult open_verified_install(VerifiedInstall *install);
void close_verified_install(VerifiedInstall *install);
DWORD prepare_verified_dedicated(const VerifiedInstall *install);
DWORD run_prepared_dedicated(const char *id, const char *pid);
DWORD serve_dedicated(void);
#endif
