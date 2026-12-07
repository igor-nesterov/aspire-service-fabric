"""Check trusted producer output in disposable Windows x64 scratch, not an install."""

import argparse
import ctypes
import hashlib
import os
from pathlib import Path
import struct
import subprocess
import tempfile
import xml.etree.ElementTree as ET


NAME = "fabriclift-elevation-bootstrap.exe"
FILES = (NAME, "fabriclift-elevated.exe", "fabriclift-elevated.dll",
         "fabriclift-elevated.deps.json", "fabriclift-elevated.runtimeconfig.json")
VERSION = "17.0.1-preview.2"
REFUSAL = b"Not verified: not the fixed installed image; no action.\n"
HELP = b"fabriclift-elevation-bootstrap.exe --help | --version | --verify-install\n"


def require(ok, message):
    if not ok:
        raise SystemExit(message)


def check_pe(data, *, test_image=False):
    def read(fmt, offset):
        return struct.unpack_from("<" + fmt, data, offset)

    pe, = read("I", 60)
    require(data[:2] == b"MZ" and data[pe:pe + 4] == b"PE\0\0", "not PE")
    machine, count, _, _, _, opt_size, flags = read("HHIIIHH", pe + 4)
    opt = pe + 24
    require(machine == 0x8664 and flags & 0x2002 == 2, "not AMD64 executable")
    require(read("H", opt) == (0x20B,) and opt_size >= 240, "not PE32+")
    subsystem, dll_flags = read("HH", opt + 68)
    require(subsystem == 3 and dll_flags & 0x160 == 0x160, "console/ASLR/NX flags")
    require(read("HH", opt + 48) == (10, 0), "expected Windows subsystem version 10.0")
    require(read("I", opt + 108)[0] >= 16, "missing PE directories")

    def directory(index):
        return read("II", opt + 112 + 8 * index)

    for index, name in ((0, "export"), (9, "TLS"), (13, "delay import"), (14, "CLR")):
        require(directory(index) == (0, 0), f"unexpected {name} directory: {directory(index)}")
    require(all(directory(5)) and not flags & 1, "base relocations required for ASLR")
    sections = [opt + opt_size + 40 * i for i in range(count)]

    def locate(rva):
        for section in sections:
            va, size, raw = read("III", section + 12)
            if va <= rva < va + size:
                return raw + rva - va, read("I", section + 36)[0]
        raise SystemExit("unmapped RVA")

    def string_at(offset):
        return data[offset:data.index(b"\0", offset)]

    _, entry_flags = locate(read("I", opt + 16)[0])
    require(entry_flags & 0xA0000000 == 0x20000000, "entry must be executable and non-writable")
    config, config_size = directory(10)
    require(config and config_size >= 96, "missing CRT load config with security cookie")
    off, _ = locate(config)
    require(96 <= read("I", off)[0] <= config_size and
            read("H", off + 78) == (0x800,), "missing System32-only dependent load flags")
    cookie, = read("Q", off + 88)
    base, = read("Q", opt + 24)
    require(cookie >= base and cookie % 8 == 0, "missing or misaligned CRT security cookie")
    slot, section_flags = locate(cookie - base)
    require(section_flags & 0xA0000000 == 0x80000000 and read("Q", slot)[0] != 0,
            "expected initialized security cookie in writable, non-executable data")
    imports, _ = locate(directory(1)[0])
    expected = {}
    for name in ("kernel32", "advapi32", "bcrypt", "ntdll"):
        lines = Path(__file__).with_name(name + ".def").read_bytes().splitlines()
        expected[(name + ".dll").encode()] = sorted(line.strip() for line in lines[2:])
    # __security_init_cookie seeds /GS from the process/thread IDs, time and counter.
    # These four read-only calls are in the linked CRT, not the application objects.
    expected[b"kernel32.dll"] = sorted(expected[b"kernel32.dll"] + [
        b"GetCurrentProcessId", b"GetCurrentThreadId", b"GetSystemTimeAsFileTime", b"QueryPerformanceCounter",
    ])
    if test_image:
        expected[b"advapi32.dll"].append(b"ConvertStringSecurityDescriptorToSecurityDescriptorW")
    actual = {}
    while any(descriptor := read("IIIII", imports)):
        lookup, _, _, dll, iat = descriptor
        dll = string_at(locate(dll)[0]).lower()
        require(dll in expected and dll not in actual, f"unexpected or duplicate import DLL: {dll!r}")
        thunks, _ = locate(lookup or iat)
        names = []
        while hint_name := read("Q", thunks)[0]:
            names.append(string_at(locate(hint_name)[0] + 2))
            thunks += 8
        actual[dll] = sorted(names)
        imports += 20
    for dll, names in actual.items():
        extra = set(names).difference(expected[dll])
        require(not extra, f"unreviewed imports from {dll!r}: {sorted(extra)!r}")
    if not test_image:
        require(actual == expected, "PE imports differ from reviewed product allowlists")

    # Read the actual RT_MANIFEST/#1 resource, not a string elsewhere in the PE.
    resources, _ = locate(directory(2)[0])
    node = resources
    for depth, expected in enumerate((24, 1, None)):
        require(read("HH", node + 12) == (0, 1), "unexpected resource tree")
        key, child = read("II", node + 16)
        require(expected is None or key == expected, "wrong manifest resource")
        require(child >> 31 == int(depth < 2), "invalid resource node")
        node = resources + (child & 0x7FFFFFFF)
    rva, size = read("II", node)
    start, _ = locate(rva)
    manifest = ET.fromstring(data[start:start + size])
    levels = manifest.findall(".//{*}requestedExecutionLevel")
    require(len(levels) == 1 and levels[0].attrib == {"level": "asInvoker", "uiAccess": "false"},
            "unexpected execution level")
    require(not manifest.findall(".//{*}dependency") and not manifest.findall(".//{*}file"),
            "unexpected manifest dependency")
    print("PE32+ AMD64 console 10.0; ASLR/high entropy/NX; CRT cookie; no CLR/TLS/delay imports; "
          f"asInvoker; System32-only; {sum(map(len, actual.values()))} allowed imports")


def medium_system_root():
    require(os.name == "nt" and not ctypes.windll.shell32.IsUserAnAdmin(),
            "ordinary non-admin Windows token required")
    directory = ctypes.create_unicode_buffer(32768)
    length = ctypes.windll.kernel32.GetSystemDirectoryW(directory, len(directory))
    require(0 < length < len(directory), "cannot locate Windows system directory")
    system = Path(directory.value)
    groups = subprocess.check_output([system / "whoami.exe", "/groups", "/fo", "csv", "/nh"])
    require(b'"S-1-16-8192"' in groups, "medium integrity required; no asset run")
    return str(system.parent)


def help_gate(image, data):
    """Never mask startup failure with a subsequent fixture result."""
    with tempfile.TemporaryDirectory(dir=image.parent, prefix="crt-help-") as scratch:
        exe = Path(scratch) / NAME
        exe.write_bytes(data)
        run = subprocess.run([exe, "--help"], cwd=scratch, capture_output=True, stdin=subprocess.DEVNULL,
                             env={"SystemRoot": medium_system_root(), "PATH": ""}, timeout=10)
        print(f"product --help: exit=0x{run.returncode & 0xffffffff:08X} "
              f"stdout={run.stdout!r} stderr={run.stderr!r}", flush=True)
        require((run.returncode, run.stdout, run.stderr) == (0, HELP, b""), "product startup failed; stopping")


def smoke(image, data):
    env = {"SystemRoot": medium_system_root(), "PATH": "", "DOTNET_ROOT": "absent",
           "DOTNET_STARTUP_HOOKS": "absent"}
    version = b"fabriclift-elevation-bootstrap/v1\n"
    cases = [
        (["--version"], 0, version),
        (["--help"], 0, HELP),
        (["--verify-install"], 3, REFUSAL),
        (["--dedicated", "1" * 32, str(os.getpid())], 3, b""),
    ]
    for args in ([], [""], ["--HELP"], ["--version", ""], ["--version=1"],
                 ["--help", "--version"], ["unused.txt"], ["execute"],
                 ["execute", "0" * 32, "0" * 64], ["--verify-install", "0" * 64],
                 ["--verify-install", r"C:\fake"], ["--verify-install=manifest"],
                 ["--dedicated", "bad-id", "1"], ["--dedicated", "1" * 32, "0"],
                 ["--dedicated", "1" * 32, "1", "extra"]):
        cases.append((args, 2, b""))
    with tempfile.TemporaryDirectory(dir=image.parent, prefix="bootstrap smoke ") as scratch:
        exe = Path(scratch) / NAME
        exe.write_bytes(data)  # Only run the inspected bytes, always in scratch.
        cwd = exe.parent / "empty cwd"
        cwd.mkdir()
        commands = [([str(exe), *args], code, output) for args, code, output in cases]
        # Supply lpApplicationName explicitly; exercise raw Win32 token boundaries.
        commands.extend([
            (f"{NAME}\t--version \t", 0, version),
            (f'"{exe}" "--version"', 2, b""),
            (f'"{exe}"--help', 2, b""),
            (f'"{exe} --help', 2, b""),
            (f'"C:\\Program Files\\FabricLift\\Elevation\\{VERSION}\\{NAME}" --verify-install', 3, REFUSAL),
        ])
        for case, (cmd, code, output) in enumerate(commands, 1):
            run = subprocess.run(cmd, executable=str(exe), cwd=cwd, env=env, capture_output=True,
                                 stdin=subprocess.DEVNULL, timeout=5)
            require((run.returncode, run.stdout, run.stderr) == (code, output, b""),
                    f"case {case}: exit=0x{run.returncode & 0xffffffff:08X}, "
                    f"stdout={run.stdout!r}, stderr={run.stderr!r}")
        # Even a complete, correctly hashed lookalike beside a matching manifest
        # is not the machine location. Do not touch a real install.
        pf = cwd / "Program Files"
        fake = pf / "FabricLift" / "Elevation" / VERSION
        fake.mkdir(parents=True)
        for name in FILES:
            (fake / name).write_bytes(data if name == NAME else b"ordinary-user fixture")
        manifest = fake.with_name(VERSION + ".sha256")
        manifest.write_bytes(manifest_for([(fake / name).read_bytes() for name in FILES]))
        env.update(ProgramFiles=str(pf), PATH=str(fake), DOTNET_ROOT=str(fake),
                   COREHOST_TRACE="1", COR_ENABLE_PROFILING="1")
        run = subprocess.run([fake / NAME, "--verify-install"], cwd=fake, env=env,
                             capture_output=True, stdin=subprocess.DEVNULL, timeout=5)
        require((run.returncode, run.stdout, run.stderr) == (3, REFUSAL, b""),
                f"lookalike not rejected by machine identity gate: {run.returncode}, {run.stdout!r}")
    print(f"{len(commands) + 1} medium-integrity interface and lookalike cases passed")


def manifest_for(blobs):
    return (f"FabricLift.Install.SHA256/v1 {VERSION}\n" + "".join(
        f"{hashlib.sha256(blob).hexdigest()}  {name}\n"
        for blob, name in zip(blobs, FILES, strict=True))).encode("ascii")


def policy_tests(exe, data):
    env = {"SystemRoot": medium_system_root(), "PATH": "", "DOTNET_ROOT": "not trusted"}
    with tempfile.TemporaryDirectory(dir=exe.parent, prefix="policy ") as scratch:
        cwd = Path(scratch)
        for name in ("policy-tests.exe", "same-bytes.exe"):
            (cwd / name).write_bytes(data)
        for kind, entries in (("exact", FILES), ("extra", (*FILES, "hostfxr.dll")),
                              ("missing", FILES[:-1]), ("wrong-case", (FILES[0].upper(), *FILES[1:]))):
            (cwd / kind).mkdir()
            for name in entries:
                (cwd / kind / name).touch()
        (cwd / "abc").write_bytes(b"abc")
        (cwd / "empty").touch()
        (cwd / "linked").touch()
        os.link(cwd / "linked", cwd / "second-link")
        (cwd / "example.sha256").write_bytes(manifest_for([b""] * 4 + [b"abc"]))
        run = subprocess.run([cwd / "policy-tests.exe"], cwd=cwd, env=env, capture_output=True,
                             stdin=subprocess.DEVNULL, timeout=10)
        print(f"policy-tests.exe: exit=0x{run.returncode & 0xffffffff:08X} "
              f"stdout={run.stdout!r} stderr={run.stderr!r}", flush=True)
        require((run.returncode, run.stdout, run.stderr) == (0, b"", b""), "native policy fixture failed")
    print("Native context, ACL, inventory, mapped-file identity, manifest and CNG digest fixtures passed")


if __name__ == "__main__":
    parser = argparse.ArgumentParser(description=__doc__, allow_abbrev=False)
    parser.add_argument("--with-policy-tests", action="store_true",
                        help="also inspect and run the companion policy-tests.exe")
    parser.add_argument("image", type=Path, help="trusted producer output in external scratch")
    args = parser.parse_args()
    medium_system_root()
    image = args.image.resolve(strict=True)
    require(image.name == NAME and not image.is_relative_to(Path(__file__).resolve().parents[2]),
            "expected named producer output in external disposable scratch")
    data = image.read_bytes()
    check_pe(data)
    print(f"{len(data)} bytes; SHA-256 {hashlib.sha256(data).hexdigest()}")
    help_gate(image, data)
    if args.with_policy_tests:
        fixture = image.with_name("policy-tests.exe")
        fixture_data = fixture.read_bytes()
        check_pe(fixture_data, test_image=True)
        print(f"{fixture.name}: SHA-256 {hashlib.sha256(fixture_data).hexdigest()}")
        policy_tests(fixture, fixture_data)
    smoke(image, data)
