"""Compare process memory, build time and exported geometry across two Windows releases."""
import argparse
import filecmp
from importlib.metadata import version
import json
import os
from pathlib import Path
import platform
import statistics
import tempfile

from benchmark_local_refinement import audit, compile_runner, read_stl, run_once, sha256
from measure_containment import volume
from measure_morph_components import material_components


def summarize(samples):
    keys = ("peak_working_set_bytes", "build_seconds", "load_build_export_seconds", "process_wall_seconds")
    return {k: {"min": min(v[k] for v in samples), "median": statistics.median(v[k] for v in samples),
                "max": max(v[k] for v in samples)} for k in keys}


def save_report(report, output):
    pending = output / "metrics.tmp"
    pending.write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf-8")
    pending.replace(output / "metrics.json")


def audit_case(name, case, source, output, variants):
    host = read_stl(source)
    case["source_file"] = source.name
    case["source_sha256"] = host[2]
    case["source_triangles"] = len(host[1])
    case["source_material_mm3"] = volume(host[0], host[1])
    case["source_bodies"] = len(material_components(host[0], host[1]))
    measured = {}
    for release, mode in variants:
        series = case["series"][release][mode]
        file = output / release / f"{name}-{mode}.stl"
        digest = sha256(file)
        if any(row["sha256"] != digest for row in series["samples"]):
            raise ValueError(f"Export changed between repetitions of {name}/{release}/{mode}")
        if digest in measured:
            earlier, info = measured[digest]
            if not filecmp.cmp(earlier, file, shallow=False):
                raise ValueError("STLs with the same hash differ")
            info = {**info, "identical_to": earlier.relative_to(output).as_posix()}
        else:
            info = audit(host, file, name == "sleeve")
            measured[digest] = file, info
        series["export"] = info
        if info["outside_triangles"] or (name == "sleeve" and
                (info["material_bodies"] != 1 or info["band_material_bodies"] != 1)):
            raise ValueError(f"Containment or connectivity failed for {name}/{release}/{mode}")
    case["all_four_exports_identical"] = len(measured) == 1


def main():
    tests = Path(__file__).resolve().parent
    root = tests.parent
    cli = argparse.ArgumentParser(description=__doc__)
    cli.add_argument("output", type=Path, help="New directory for metrics.json and eight STL exports")
    cli.add_argument("--baseline-app", type=Path, required=True, help="Unmodified beta.16 executable")
    cli.add_argument("--app", type=Path, default=root/"bin"/"TPMS-Studio.exe", help="Candidate executable")
    cli.add_argument("--large-stl", type=Path, default=root/"dist"/"Gyroid-in-Gyroid.stl")
    cli.add_argument("--repeats", type=int, default=5, help="Fresh processes per model, mode and release")
    cli.add_argument("--phases", action="store_true", help="Also run separate import/build/export diagnostics")
    args = cli.parse_args()
    inputs = {"sleeve": (root/"examples"/"iwp-fischer-koch-s-sleeve.tpms.json", root/"examples"/"gyroid-surface-depth.stl"),
              "large": (args.large_stl.resolve(), args.large_stl.resolve())}
    apps = {"baseline": args.baseline_app.resolve(), "candidate": args.app.resolve()}
    if args.repeats < 1 or not all(f.is_file() for f in (*apps.values(), *inputs["sleeve"], args.large_stl)):
        cli.error("Both executables, both test inputs and at least one repetition are required")
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    variants = [(release, mode) for release in apps for mode in ("high", "local")]
    # Four counterbalanced orders spread cold starts, serial position and first-order carryover.
    order = ((0,1,3,2), (1,2,0,3), (2,3,1,0), (3,0,2,1))
    import winreg
    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
        cpu = winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
    cases = {name: {"series": {release: {mode: {"samples": []} for mode in ("high", "local")} for release in apps},
                    "build_input_sha256": sha256(paths[0])} for name, paths in inputs.items()}
    for name, (build_input, _) in inputs.items():
        cases[name].update(build_input_file=build_input.name, period_mm=8, samples_per_period=24)
    cases["sleeve"].update(structure="I-WP to Fischer-Koch S", target_porosity_percent=70,
                          bridges=True, connected_only=True, band_z_mm=[3., 9.])
    cases["large"].update(structure="Diamond", nominal_wall_mm=1)
    report = {"repetitions": args.repeats, "cpu": cpu, "logical_cpus": os.cpu_count(), "os": platform.platform(),
              "app_sha256": {release: sha256(app) for release, app in apps.items()},
              "audit_environment": {"python": platform.python_version(),
                                    **{package: version(package) for package in ("libigl", "numpy", "scipy")}},
              "cases": cases, "timed_order": [], "method": {
                  "peak": "OS peak working set of one fresh process, from startup through STL export, including input.",
                  "build": "Wall clock for the normal build API including calibration and validation, excluding import and export.",
                  "geometry": "Audit actual binary STLs. Reuse CGAL measurements only after SHA-256 and exact byte comparison.",
                  "dispersion": "Observed min/median/max from independent runs; max is a sample maximum, not a universal bound."}}
    with tempfile.TemporaryDirectory() as tmp:
        scratch = Path(tmp)
        runners = {}
        for release, app in apps.items():
            (output/release).mkdir()
            (scratch/release).mkdir()
            runners[release] = compile_runner(app, tests, scratch/release)
        for i in range(args.repeats):
            model_order = list(inputs) if i % 2 == 0 else list(reversed(inputs))
            for name in model_order:
                for slot in order[(i + (2 if name == "large" else 0)) % len(order)]:
                    release, mode = variants[slot]
                    path = output/release/f"{name}-{mode}.stl"
                    sample = run_once(runners[release], name, mode, inputs[name][0], path)
                    cases[name]["series"][release][mode]["samples"].append(sample)
                    report["timed_order"].append([i+1, name, release, mode])
                    print(f"{i+1}/{args.repeats} {name} {release}/{mode}: {sample['build_seconds']:.3f} s, "
                          f"{sample['peak_working_set_bytes']/1048576:.1f} MiB", flush=True)
            save_report(report, output)
        for case in cases.values():
            for release, mode in variants:
                series = case["series"][release][mode]
                series["summary"] = summarize(series["samples"])
        save_report(report, output)
        print("All timed builds finished.", flush=True)
        if args.phases:
            for name, (build_input, _) in inputs.items():
                for release, mode in variants:
                    diagnostic = run_once(runners[release], name, mode, build_input, scratch/"phase.stl", True)
                    series = cases[name]["series"][release][mode]
                    if diagnostic["sha256"] != series["samples"][0]["sha256"]:
                        raise ValueError("Diagnostic run changed the exported geometry")
                    series["separate_diagnostic_run"] = diagnostic
        for name, (_, source) in inputs.items():
            audit_case(name, cases[name], source, output, variants)
            save_report(report, output)
    print(f"Completed: {output / 'metrics.json'}", flush=True)


if __name__ == "__main__":
    main()

