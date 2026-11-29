"""Build the Windows desktop backend from the companion source archive and a UCRT64 toolchain."""

import argparse
from concurrent.futures import ThreadPoolExecutor
import os
from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory


def engine_sources(root):
    engine = root / "engine"
    cmake = (engine / "CMakeLists.txt").read_text(encoding="utf-8")
    sources = re.search(r"set\(engine_SRCS\s+([^)]*)\)", cmake)
    if not sources:
        raise ValueError("Cannot find the CuraEngine 5.11 source list.")
    file_list = re.sub(r"#[^\n]*", "", sources[1])
    files = [engine / name for name in file_list.split()]
    files.extend([engine / "src/main.cpp", root / "fmt/src/format.cc", root / "fmt/src/os.cc"])
    files.extend(p for p in sorted((root / "spdlog/src").glob("*.cpp")) if p.name != "bundled_fmtlib_format.cpp")
    return files


def copy_runtime_dlls(executable, compiler_bin):
    pending = [executable]
    while pending:
        binary = pending.pop()
        imports = subprocess.check_output([compiler_bin / "objdump.exe", "-p", binary], text=True)
        for name in re.findall(r"DLL Name:\s*(\S+)", imports):
            dependency = compiler_bin / name
            target = executable.parent / name
            if dependency.is_file() and not target.exists():
                shutil.copy2(dependency, target)
                pending.append(target)


def main():
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("--source", type=Path, required=True, help="Extracted source archive")
    cli.add_argument("--toolchain", type=Path, required=True, help="MinGW-w64 ucrt64 prefix")
    cli.add_argument("--arcus-build", type=Path, required=True, help="Output of build-arcus.ps1")
    cli.add_argument("--output", type=Path, required=True, help="New directory for the EXE and its runtime DLLs")
    cli.add_argument("--jobs", type=int, default=4)
    args = cli.parse_args()
    if args.jobs < 1:
        cli.error("--jobs must be positive")
    root, prefix, arcus, output = [p.resolve() for p in (args.source, args.toolchain, args.arcus_build, args.output)]
    if output.exists():
        cli.error(f"Choose a new output directory: {output}")
    output.parent.mkdir(parents=True, exist_ok=True)
    compiler_bin = prefix / "bin"
    compiler = compiler_bin / "g++.exe"
    os.environ["PATH"] = str(compiler_bin) + os.pathsep + os.environ["PATH"]
    includes = [root / name / "include" for name in ("engine", "mapgeom", "wagyu", "scripta", "fmt", "spdlog", "rapidjson")]
    includes.extend([prefix / "include/stb", arcus / "generated", root / "arcus/include", root / "protobuf/src"])
    flags = ["-std=gnu++20", "-O1", "-DNDEBUG", "-DNOMINMAX", "-D_USE_MATH_DEFINES", "-DARCUS",
             '-DCURA_ENGINE_VERSION="5.11.0-tpms.1"', '-DVERSION="5.11.0-tpms.1"',
             '-DCURA_ENGINE_HASH="5.11.0+tpms-wall-direction"', '-DSENTRY_ENVIRONMENT=""',
             "-DSPDLOG_FMT_EXTERNAL", "-DSPDLOG_COMPILED_LIB", "-fopenmp", "-Wa,-mbig-obj",
             "-include", "cstdint", "-include", "limits", "-include", "string"]
    flags.extend("-I" + str(path) for path in includes)
    with TemporaryDirectory(prefix="cura-build-", dir=output.parent) as temporary:
        work = Path(temporary)
        target = work / "engine"
        target.mkdir()
        exe = target / "CuraEngine.exe"

        def compile_file(source):
            obj = work / (source.relative_to(root).as_posix().replace("/", "_") + ".o")
            subprocess.run([compiler, *flags, "-c", source, "-o", obj], check=True)
            return obj

        with ThreadPoolExecutor(max_workers=args.jobs) as executor:
            objects = sorted(executor.map(compile_file, engine_sources(root)))
        response = work / "objects.rsp"
        response.write_text("\n".join(f'"{p.as_posix()}"' for p in objects), encoding="utf-8")
        subprocess.run([compiler, "@" + str(response), "-o", exe, "-fopenmp", arcus / "generated/Cura.pb.o",
                        arcus / "libArcus.a", arcus / "build-protobuf/libprotobuf.a",
                        "-lpolyclipping", "-ltbb12", "-lpng16", "-lz", "-lws2_32"], check=True)
        copy_runtime_dlls(exe, compiler_bin)
        target.rename(output)
    print(output / "CuraEngine.exe")


if __name__ == "__main__":
    main()
