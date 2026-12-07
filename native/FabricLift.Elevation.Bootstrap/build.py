"""Build and inspect with x64 MSVC. Run the fixtures only on an ordinary user token."""
import argparse
import hashlib
import os
from pathlib import Path
import shutil
import subprocess
import sys

SOURCE = Path(__file__).resolve().parent
sys.path.insert(0, str(SOURCE))
from verify import NAME, check_pe, help_gate, medium_system_root, policy_tests, require, smoke


def main():
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--compile-only", action="store_true",
                        help="inspect both images without executing either one")
    parser.add_argument("scratch", type=Path, help="new directory outside the checkout")
    args = parser.parse_args()
    require(os.name == "nt", "Windows required")
    if not args.compile_only:
        medium_system_root()
    require(os.environ.get("VSCMD_ARG_TGT_ARCH") == "x64", "existing x64 Native Tools prompt required")
    cl, lib, rc = (shutil.which(tool) for tool in ("cl.exe", "lib.exe", "rc.exe"))
    require(cl and lib and rc and os.environ.get("WindowsSdkDir"), "MSVC and Windows SDK required")
    out = args.scratch.resolve()
    require(not out.is_relative_to(SOURCE.parents[1]) and not out.exists(), "new external scratch required")
    out.mkdir()
    env = {**os.environ, "TEMP": str(out), "TMP": str(out)}
    for key in ("CL", "_CL_", "LINK", "_LINK_"):
        env.pop(key, None)
    for name in ("install.h", "install.c", "policy.c", "bootstrap.c", "policy_tests.c", "startup.c",
                 "ntdll.def", "display-name.rc", "begin-data.h", "peer.h", "peer.c", "consent.c", "oleaut32.def"):
        shutil.copyfile(SOURCE / name, out / name)

    def run(*args):
        subprocess.run(args, cwd=out, env=env, check=True)

    # One native system symbol; do not depend on private WDK import libraries.
    run(lib, "/nologo", "/machine:x64", "/def:ntdll.def", "/out:nt-readonly.lib")
    # Import these two documented Automation exports by name, never opaque ordinal.
    run(lib, "/nologo", "/machine:x64", "/def:oleaut32.def", "/out:bstr-named.lib")
    run(rc, "/nologo", "/fodisplay-name.res", "display-name.rc")

    def compile_image(main_file, name):
        # Use the toolchain's load config and /GS support, not its general-purpose mainCRTStartup.
        sources = [main_file, "policy.c", "install.c", "startup.c"]
        if main_file == "bootstrap.c":
            sources += ["peer.c", "consent.c"]
        command = [cl, "/nologo", "/TC", "/std:c17", "/O2", "/W4", "/MT", "/GS",
            "/D_WIN32_WINNT=0x0A00", "/DPSAPI_VERSION=2", *sources,
            "/Fe" + name, "/link", "/machine:x64", "/subsystem:console,10.0", "/incremental:no",
            "/entry:FabricLiftNativeStartup", "/include:_load_config_used", "/opt:ref",
            "/fixed:no", "/dynamicbase", "/highentropyva", "/nxcompat", "/dependentloadflag:0x800",
            "/manifest:embed", "/manifestuac:level='asInvoker' uiAccess='false'",
            "kernel32.lib", "advapi32.lib", "bcrypt.lib", "nt-readonly.lib", "libvcruntime.lib"]
        if main_file == "bootstrap.c":
            command.extend(["display-name.res", "ole32.lib", "bstr-named.lib",
                            "/nodefaultlib:oleaut32.lib", "rpcrt4.lib", "uuid.lib"])
        if args.compile_only:
            command.append("/VERBOSE:LIB")
        run(*command)
        if args.compile_only:
            # Compare direct application references to the imports in the linked image.
            for source in sources:
                obj = Path(source).with_suffix(".obj").name
                symbols = subprocess.check_output(["dumpbin.exe", "/nologo", "/symbols", obj],
                                                  cwd=out, env=env, text=True, errors="replace")
                imports = sorted({line.split("__imp_", 1)[1].split()[0] for line in symbols.splitlines()
                                  if "UNDEF" in line and "__imp_" in line})
                print(f"Direct COFF imports ({obj}): {', '.join(imports)}", flush=True)

    compile_image("bootstrap.c", NAME)
    image = out / NAME
    data = image.read_bytes()
    print(f"{len(data)} bytes; SHA-256 {hashlib.sha256(data).hexdigest()}", flush=True)
    check_pe(data)
    if not args.compile_only:
        help_gate(image, data)
    compile_image("policy_tests.c", "policy-tests.exe")
    tests = out / "policy-tests.exe"
    test_data = tests.read_bytes()
    check_pe(test_data, test_image=True)
    if args.compile_only:
        print(f"{tests.name}: SHA-256 {hashlib.sha256(test_data).hexdigest()}", flush=True)
        print("Compile and static checks passed. Neither native image was executed.")
        return
    policy_tests(tests, test_data)
    smoke(image, data)


if __name__ == "__main__":
    main()
