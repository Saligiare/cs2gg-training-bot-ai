"""Build Training's BotController adapter from its pinned upstream source."""

import argparse
import hashlib
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile

ROOT = Path(__file__).resolve().parent
APP = ROOT.parent
UPSTREAM = "https://github.com/XBribo/CS2-Bot-Controller.git"
CACHE = APP / ".cache" / "botcontroller-jump-pulse.dll"
TOOLCHAIN = APP / ".cache/cargo-xwin/cmake/clang-cl/x86_64-pc-windows-msvc-toolchain.cmake"


def run(args, *, cwd=None, env=None):
    subprocess.run(args, cwd=cwd, env=env, check=True)


def replace_once(path, old, new):
    text = path.read_text(encoding="utf-8")
    if text.count(old) != 1:
        raise RuntimeError(f"Unexpected upstream build source: {path}")
    path.write_text(text.replace(old, new), encoding="utf-8")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output", type=Path, default=CACHE)
    parser.add_argument("--protoc", type=Path, help="Host protoc 3.21.8 for Windows cross-builds")
    parser.add_argument("--toolchain", type=Path, default=TOOLCHAIN)
    parser.add_argument("--source-dir", type=Path, help="Pre-fetched BotController checkout with submodules at the pinned commit")
    args = parser.parse_args()
    commit = json.loads((ROOT.parent / "manifest.json").read_text(encoding="utf-8"))["sources"]["BotController"]
    if os.name != "nt" and (not args.protoc or not args.toolchain.is_file()):
        parser.error("cross-building needs host --protoc 3.21.8 and the xwin CMake toolchain")
    toolchain = args.toolchain.resolve()
    protoc = args.protoc.resolve() if args.protoc else None
    source_dir = args.source_dir.resolve() if args.source_dir else None
    output = args.output.resolve()

    with tempfile.TemporaryDirectory(prefix="cs2gg-botcontroller-") as work:
        work = Path(work)
        source = work / "source"
        if source_dir:
            shutil.copytree(source_dir, source, symlinks=True)
            actual_commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=source, text=True).strip()
            if actual_commit != commit:
                raise RuntimeError(f"Unexpected --source-dir commit {actual_commit}, expected {commit}")
        else:
            source.mkdir()
            run(["git", "init", "--quiet"], cwd=source)
            run(["git", "fetch", "--depth", "1", UPSTREAM, commit], cwd=source)
            run(["git", "checkout", "--detach", commit], cwd=source)
            run(["git", "submodule", "update", "--init", "--recursive", "--depth", "1", "--jobs", "5"], cwd=source)
        run(["git", "apply", "--check", str(ROOT / "jump-pulse.patch")], cwd=source)
        run(["git", "apply", str(ROOT / "jump-pulse.patch")], cwd=source)
        shutil.copyfile(ROOT / "JumpPulseCommand.h", source / "src/features/recorder/JumpPulseCommand.h")
        shutil.copyfile(ROOT / "UsercmdHookReadiness.h", source / "src/features/recorder/UsercmdHookReadiness.h")

        sdk = source / "src/core/cs2_sdk"
        # CS2 1.42.0.1 inserted a virtual slot on ISource2Server right after
        # GameCreateNetworkStringTables (slot 14), shifting GetEntity2Networkable
        # from slot 17 (0x88) to slot 18 (0x90).
        replace_once(
            sdk / "libraries/s2sdk/public/engine2/isource2server.h",
            "\tvirtual void\t\t\tGameCreateNetworkStringTables( void ) = 0;\n\n\tvirtual void\t\t\tWriteSignonMessages( const bf_write &buf ) = 0;",
            "\tvirtual void\t\t\tGameCreateNetworkStringTables( void ) = 0;\n\n"
            "\t// CS2 1.42.0.1: forwards to network string table container clear\n"
            "\tvirtual void\t\t\tClearNetworkStringTables( void ) = 0;\n\n"
            "\tvirtual void\t\t\tWriteSignonMessages( const bf_write &buf ) = 0;",
        )
        # The pinned SDK uses a UCRT symbol that clang-cl does not declare.
        # Keep the implementation and allocator behavior from the linked CRT.
        signature = "void * __cdecl _recalloc_crt(void *ptr, size_t count, size_t size)"
        replace_once(
            sdk / "libraries/s2sdk/public/tier0/memoverride.cpp",
            signature,
            "void * __cdecl _recalloc_base(void *ptr, size_t count, size_t size);\n\n" + signature,
        )
        # Older xwin UCRT headers do not define this annotation.
        signature = "size_t _msize_base( void *pMem ) _CRT_NOEXCEPT"
        replace_once(
            sdk / "libraries/s2sdk/public/tier0/memoverride.cpp",
            signature,
            "#ifndef _CRT_NOEXCEPT\n#define _CRT_NOEXCEPT noexcept\n#endif\n\n" + signature,
        )
        build = work / "build"
        config = ["cmake", "-S", str(source), "-B", str(build), "-DCMAKE_SHARED_LINKER_FLAGS=/Brepro"]
        if protoc:
            replace_once(
                sdk / "cmake/protobuf.cmake",
                "if(CMAKE_HOST_WIN32)",
                'if(DEFINED CS2GG_PROTOC)\n    set(_protoc "${CS2GG_PROTOC}")\nelseif(CMAKE_HOST_WIN32)',
            )
            config.append(f"-DCS2GG_PROTOC={protoc}")
        if os.name == "nt":
            config.extend(["-A", "x64"])
        else:
            config.extend(["-G", "Unix Makefiles", "-DCMAKE_BUILD_TYPE=Release", f"-DCMAKE_TOOLCHAIN_FILE={toolchain}"])
        epoch = subprocess.check_output(["git", "show", "-s", "--format=%ct", "HEAD"], cwd=source, text=True).strip()
        env = dict(os.environ, SOURCE_DATE_EPOCH=epoch)
        run(config, env=env)
        run(["cmake", "--build", str(build), "--config", "Release", "--parallel", "6"], env=env)
        artifact = build / "package/addons/BotController/bin/win64/BotController.dll"
        output.parent.mkdir(parents=True, exist_ok=True)
        shutil.copyfile(artifact, output)
        print(json.dumps({"path": str(output), "size": output.stat().st_size, "sha256": hashlib.sha256(output.read_bytes()).hexdigest()}))


if __name__ == "__main__":
    main()
