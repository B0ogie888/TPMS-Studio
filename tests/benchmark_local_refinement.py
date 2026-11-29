"""Benchmark the same release in fresh Windows processes; independently audit the binary STL outputs."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import statistics
import subprocess
import tempfile
import time

from igl.copyleft import cgal

from measure_containment import read_stl, volume
from measure_morph_components import clip_z, material_components


def sha256(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def audit(host, path, band):
    host_vertices, host_faces, _ = host
    vertices, faces, digest = read_stl(path)
    parts = material_components(vertices, faces)
    exterior, exterior_faces, _ = cgal.mesh_boolean(vertices, faces, host_vertices, host_faces, "difference")
    material = volume(vertices, faces)
    result = dict(sha256=digest, triangles=len(faces), material_mm3=material,
                  material_bodies=len(parts), largest_body_mm3=parts[0]["volume_mm3"],
                  porosity_percent=100 * (1 - material / volume(host_vertices, host_faces)),
                  outside_mm3=volume(exterior, exterior_faces), outside_triangles=len(exterior_faces))
    if band:
        part_v, part_f, _ = clip_z(vertices, faces, 3., 9.)
        result["band_z_mm"] = [3., 9.]
        result["band_material_bodies"] = len(material_components(part_v, part_f))
        result["band_material_mm3"] = volume(part_v, part_f)
    return result


def compile_runner(app, tests, scratch):
    framework = Path(os.environ["WINDIR"]) / "Microsoft.NET"
    csc = next((framework / arch / "v4.0.30319" / "csc.exe"
                for arch in ("Framework64", "Framework")
                if (framework / arch / "v4.0.30319" / "csc.exe").is_file()), None)
    if csc is None:
        raise RuntimeError("The benchmark requires .NET Framework 4.8 on Windows")
    local_app = scratch / "TPMS-Studio.exe"
    shutil.copyfile(app, local_app)
    exe = scratch / "RefinementBenchmark.exe"
    subprocess.run([str(csc), "/nologo", "/optimize+", "/langversion:5",
                    "/reference:" + str(local_app), "/out:" + str(exe), str(tests / "RefinementBenchmark.cs")],
                   check=True)
    return exe


def run_once(exe, name, mode, build_input, output, diagnostics=False):
    args = [str(exe), name, mode, str(build_input), str(output)]
    if diagnostics:
        args.append("--phases")
    start = time.perf_counter()
    process = subprocess.run(args, capture_output=True)
    elapsed = time.perf_counter() - start
    if process.returncode:
        raise RuntimeError(f"{name}/{mode}: {process.stderr.decode('utf-8', errors='replace')}")
    sample = json.loads(process.stdout)
    sample["process_wall_seconds"] = elapsed
    sample["sha256"] = sha256(output)
    if diagnostics:
        sample["checkpoints"] = [json.loads(line) for line in process.stderr.splitlines() if line.strip()]
    return sample


def run_case(exe, name, build_input, source, output, repeats):
    modes = {"high": [], "local": []}
    paths = {m: output / f"{name}-{m}.stl" for m in modes}
    for i in range(repeats):
        # Alternate the order. Every measurement imports and calibrates from scratch.
        for mode in (("high", "local") if i % 2 == 0 else ("local", "high")):
            sample = run_once(exe, name, mode, build_input, paths[mode])
            if modes[mode] and sample["sha256"] != modes[mode][0]["sha256"]:
                raise ValueError(f"Non-deterministic export in {name} / {mode}")
            modes[mode].append(sample)
            print(f"{name} {mode} {i+1}/{repeats}  "
                  f"{sample['build_seconds']:.3f} s  {sample['peak_working_set_bytes']/1048576:.1f} MiB", flush=True)
    host = read_stl(source)
    report = {"source_file": source.name, "source_sha256": host[2], "build_input_sha256": sha256(build_input),
              "source_triangles": len(host[1]), "source_material_bodies": len(material_components(host[0], host[1])),
              "source_material_mm3": volume(host[0], host[1]), "runs": modes,
              "structure": "I-WP to Fischer-Koch S (70%, connected, bridged)" if name == "sleeve" else "Diamond",
              "period_mm": 8, "high_samples_per_period": 24, "median": {}, "exports": {}}
    if name == "large":
        report["nominal_wall_mm"] = 1
    for mode, results in modes.items():
        report["median"][mode] = {k: statistics.median(s[k] for s in results)
                                  for k in ("build_seconds", "load_build_export_seconds",
                                            "process_wall_seconds", "peak_working_set_bytes")}
        report["exports"][mode] = audit(host, paths[mode], name == "sleeve")
    report["exports_identical"] = report["exports"]["high"]["sha256"] == report["exports"]["local"]["sha256"]
    return report


def main():
    tests = Path(__file__).resolve().parent
    root = tests.parent
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path, help="New directory for four STL files and metrics.json")
    parser.add_argument("--app", type=Path, default=root / "bin" / "TPMS-Studio.exe")
    parser.add_argument("--large-stl", type=Path, default=root / "dist" / "Gyroid-in-Gyroid.stl")
    parser.add_argument("--repeats", type=int, default=3)
    args = parser.parse_args()
    if args.repeats < 1 or not args.large_stl.is_file() or not args.app.is_file():
        parser.error("Provide an existing executable, the large input STL and at least one repetition")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    import winreg
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as cpu_key:
        cpu_name = winreg.QueryValueEx(cpu_key, "ProcessorNameString")[0].strip()
    result = dict(app_sha256=sha256(args.app), os=platform.platform(), logical_cpus=os.cpu_count(),
                  cpu=cpu_name, repetitions=args.repeats, cases={},
                  timing_scope="Build includes calibration, geometry and validation. Import and binary STL export are timed separately as part of load_build_export_seconds.",
                  memory_scope="OS peak working set of a fresh process through STL export; includes input. Independent CGAL audits run in the parent process after all timed builds of that model.")
    with tempfile.TemporaryDirectory() as tmp:
        exe = compile_runner(args.app, tests, Path(tmp))
        for case, build_input, source in (
                ("sleeve", root/"examples"/"iwp-fischer-koch-s-sleeve.tpms.json",
                 root/"examples"/"gyroid-surface-depth.stl"),
                ("large", args.large_stl.resolve(), args.large_stl.resolve())):
            result["cases"][case] = run_case(exe, case, build_input, source, output, args.repeats)
            (output / "metrics.json").write_text(json.dumps(result, indent=2, allow_nan=False), encoding="utf-8")
    for name, case in result["cases"].items():
        for mode, info in case["exports"].items():
            if info["outside_triangles"] or (name == "sleeve" and
                    (info["material_bodies"] != 1 or info["band_material_bodies"] != 1)):
                raise SystemExit(f"Containment or sleeve connectivity failed for {name}/{mode}; see metrics.json")


if __name__ == "__main__":
    main()

