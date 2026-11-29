"""Check two exported 70%-porosity sleeves in CuraEngine and against their solid host.

Run with Python 3, NumPy and libigl (including CGAL). Example from the repository:
    python tests/verify_cura_sleeves.py --cura "C:/Program Files/UltiMaker Cura 5.11.0" \
        --host examples/tapered-sleeve.stl --i2y I2Y.stl --schwarz-p SchwarzP.stl --out results

The output contains the complete engine log, G-code and summary per STL. Use
--slice-runs 3 to check multiple normal multithreaded slices of the same bytes.
The script returns a nonzero status if any slice or geometry check fails.
"""
import argparse
from collections import Counter
import json
import math
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile

import numpy as np
from igl.copyleft import cgal

from measure_containment import read_stl, volume
from measure_morph_components import material_components


def deposition_by_layer(gcode):
    counts = {}
    first_print_z = {}
    z = None
    declared = None
    current = None
    mode = "absolute"
    previous_e = 0.0
    role = ""
    version = None
    with gcode.open(encoding="utf-8", errors="replace") as lines:
        for line in lines:
            text = line.strip()
            if text.startswith(";Generated with "):
                version = text.removeprefix(";Generated with ")
            if text.startswith(";LAYER_COUNT:"):
                declared = int(text.removeprefix(";LAYER_COUNT:"))
            if text.startswith(";LAYER:"):
                current = int(text[len(";LAYER:"):])
                counts[current] = 0
                role = ""
            if text.startswith(";TYPE:"):
                role = text[len(";TYPE:"):]
            parts = text.partition(";")[0].split()
            if not parts:
                continue
            command = parts[0]
            if command == "M82":
                mode = "absolute"
            elif command == "M83":
                mode = "relative"
            elif command in ("G0", "G1", "G92"):
                for part in parts[1:]:
                    if part.startswith("Z"):
                        z = float(part[1:])
                extruder = next((p[1:] for p in parts[1:] if p.startswith("E")), None)
                if extruder is None:
                    continue
                e = float(extruder)
                delta = e if mode == "relative" else e - previous_e
                previous_e = e if command == "G92" or mode == "absolute" else previous_e + e
                # Exclude purge/retraction, skirt, support and travel. A model
                # perimeter, fill or skin must actually deposit material on each layer.
                if (current is not None and command == "G1" and delta > 0 and
                        any(p.startswith(("X", "Y")) for p in parts[1:]) and
                        role in {"WALL-INNER", "WALL-OUTER", "FILL", "SKIN", "TOP/BOTTOM", "IRONING", "GAP-FILL"}):
                    counts[current] += 1
                    if z is not None:
                        first_print_z.setdefault(current, z)
    return version, counts, declared, [first_print_z[i] for i in sorted(first_print_z)]


def slice_model(cura, model, name, out, work, profile_dir=None, rotation_z=0):
    resources = cura / "share/cura/resources"
    definitions = resources / "definitions"
    profile = definitions / "fdmprinter.def.json"
    env = dict(os.environ, CURA_ENGINE_SEARCH_PATH=os.pathsep.join(map(str, (definitions, resources / "extruders"))))
    log = out / (name + ".log")
    gcode = out / (name + ".gcode")
    generated = work / gcode.name
    # Settings match the original 0.1.0 reproduction, including the
    # extruder-scope defaults. Keep debug verbosity for every warning and error.
    # The shipped reset_flow_duration is declared as value=2.0 without a
    # default_value. This native CLI option also reads value for such keys.
    command = [str(cura / "CuraEngine.exe"), "slice", "-vvv", "--force-read-nondefault"]
    if profile_dir is None:
        command += ["-j", str(profile), "-s", "layer_height=0.2", "-s", "layer_height_0=0.2",
                    "-s", "roofing_layer_count=1", "-s", "flooring_layer_count=1", "-s", "reset_flow_duration=2",
                    "-e0", "-j", str(profile), "-j", str(definitions / "fdmextruder.def.json"),
                    "-s", "roofing_layer_count=1", "-s", "flooring_layer_count=1"]
    else:
        command += ["-j", str(profile_dir / "global.def.json"), "-e0", "-j", str(profile_dir / "extruder.def.json")]
    if rotation_z:
        angle = math.radians(rotation_z)
        c, s = math.cos(angle), math.sin(angle)
        matrix = f"[[{c:.12f},{-s:.12f},0],[{s:.12f},{c:.12f},0],[0,0,1]]"
        command += ["-s", f"mesh_rotation_matrix={matrix}"]
    command += ["-o", str(generated), "-l", str(model)]
    with log.open("wb") as stream:
        result = subprocess.run(command, env=env, stdout=stream, stderr=subprocess.STDOUT, check=False)
    diagnostics = Counter()
    with log.open(encoding="utf-8", errors="replace") as lines:
        for line in lines:
            match = re.match(r"^\[[^\]]+\]\s*\[(warning|warn|error|critical|fatal)\]\s*(.*)", line.strip(), re.I)
            if match:
                diagnostics[(match[1].lower(), match[2])] += 1
    version, layers, declared, print_z = None, {}, None, []
    if generated.exists():
        shutil.copyfile(generated, gcode)
        if result.returncode == 0:
            version, layers, declared, print_z = deposition_by_layer(gcode)
    return dict(engine=version, exit_code=result.returncode, log=log.name, gcode=gcode.name if generated.exists() else None,
                diagnostics=[dict(level=k[0], message=k[1], count=n) for k, n in sorted(diagnostics.items())],
                layers=len(layers), layers_with_model_extrusion=sum(n > 0 for n in layers.values()),
                declared_layers=declared, model_layer_z_mm=print_z,
                model_extrusion_moves=sum(layers.values()))


def slice_passed(result, expected_layers, height, first, step, variation):
    if (result["exit_code"] != 0 or result["diagnostics"] or result["layers"] != result["declared_layers"] or
            result["layers"] != result["layers_with_model_extrusion"]):
        return False
    if expected_layers is not None:
        return result["layers"] == expected_layers
    # With adaptive layers Cura chooses thicknesses from local triangle slopes.
    # Check actual Z at positive model extrusion, each allowable increment, and
    # the top coverage independently of Cura's declared layer count.
    planes = np.rint(np.array(result["model_layer_z_mm"]) * 1000).astype(np.int64)
    deltas = np.diff(planes)
    return bool(len(planes) == result["layers"] and len(planes) > 0 and planes[0] == first and
                np.all((deltas >= step - variation) & (deltas <= step + variation)) and
                abs(int(planes[-1]) - height) <= step + variation)


def measure_model(stl, host, host_faces, host_mm3):
    vertices, faces, sha = read_stl(stl)
    material = volume(vertices, faces)
    edges = faces[:, [[0, 1], [1, 2], [2, 0]]].reshape(-1, 2)
    undirected, incidence = np.unique(np.sort(edges, axis=1), axis=0, return_counts=True)
    # Repeated directed edges imply inconsistent winding or nonmanifold edges.
    repeated = len(edges) - len(np.unique(edges, axis=0))
    result = dict(sha256=sha, vertices=len(vertices), triangles=len(faces), material_mm3=material,
                  porosity_percent=100 * (1 - material / host_mm3), edges=len(undirected),
                  surface_euler_characteristic=len(vertices) - len(undirected) + len(faces),
                  edges_with_wrong_incidence=int(np.count_nonzero(incidence != 2)),
                  repeated_directed_edges=repeated)
    tri = vertices[faces]
    normals = np.cross(tri[:, 1] - tri[:, 0], tri[:, 2] - tri[:, 0])
    result["degenerate_faces"] = int(np.count_nonzero(~np.any(normals, axis=1)))
    result["duplicate_faces"] = len(faces) - len(np.unique(np.sort(faces, axis=1), axis=0))
    _, _, intersections, _, _ = cgal.remesh_self_intersections(vertices, faces, detect_only=True, first_only=False)
    result["self_intersecting_face_pairs"] = len(intersections)
    defects = ("edges_with_wrong_incidence", "repeated_directed_edges", "degenerate_faces",
               "duplicate_faces", "self_intersecting_face_pairs")
    if not any(result[key] for key in defects) and material > 0:
        result["material_bodies"] = len(material_components(vertices, faces))
        points, diff, _ = cgal.mesh_boolean(vertices, faces, host, host_faces, "difference")
        result["outside_triangles"] = len(diff)
        result["outside_mm3"] = volume(points, diff)
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cura", required=True, type=Path, help="Directory containing CuraEngine.exe and share/cura")
    parser.add_argument("--host", required=True, type=Path, help="Original solid tapered sleeve STL")
    parser.add_argument("--i2y", required=True, type=Path, help="Exported one-body I2Y STL")
    parser.add_argument("--schwarz-p", required=True, type=Path, help="Exported one-body Schwarz P STL")
    parser.add_argument("--out", required=True, type=Path, help="Directory for the report and sliced fixtures")
    parser.add_argument("--profile-dir", type=Path,
                        help="Optional Cura desktop stack export from export_cura_profile.py")
    parser.add_argument("--slice-runs", type=int, default=1, metavar="N",
                        help="Repeat ordinary CuraEngine runs to check for intermittent diagnostics (default 1)")
    parser.add_argument("--rotation-z", type=float, default=0, metavar="DEGREES",
                        help="Rotate the model on the build plate only (STL geometry checks use original coordinates)")
    args = parser.parse_args()
    if args.slice_runs < 1:
        parser.error("--slice-runs must be at least 1")
    if not math.isfinite(args.rotation_z):
        parser.error("--rotation-z must be finite")
    out = args.out.resolve()
    out.mkdir(parents=True, exist_ok=True)
    cura = args.cura.resolve()
    host, host_faces, host_sha = read_stl(args.host)
    host_mm3 = volume(host, host_faces)
    if host_mm3 <= 0:
        raise ValueError("Expected an outward oriented host.")
    report = dict(host_sha256=host_sha, host_mm3=host_mm3, layer_height_mm=0.2, initial_layer_height_mm=0.2,
                  cura_definition="fdmprinter.def.json", extruder_definition="fdmextruder.def.json",
                  target_porosity_percent=70, porosity_tolerance_percentage_points=0.1,
                  slice_runs=args.slice_runs, build_plate_rotation_z_degrees=args.rotation_z, models={})
    # These are the independent baseline counts of the original unmodified fixtures.
    expected_euler = {"I2Y": -102, "SchwarzP": -46}
    report["expected_surface_euler_characteristic"] = expected_euler
    variation = None
    if args.profile_dir:
        profile = json.loads((args.profile_dir / "global.def.json").read_text(encoding="utf-8"))["settings"]
        if profile["slicing_tolerance"]["default_value"] != "middle":
            parser.error("The sleeve regression expects middle slicing tolerance.")
        if str(profile["adaptive_layer_height_enabled"]["default_value"]).lower() == "true":
            variation = round(float(profile["adaptive_layer_height_variation"]["default_value"]) * 1000)
            report["adaptive_layer_height_variation_mm"] = variation / 1000
        report.update(cura_definition="global.def.json", extruder_definition="extruder.def.json",
                      layer_height_mm=float(profile["layer_height"]["default_value"]),
                      initial_layer_height_mm=float(profile["layer_height_0"]["default_value"]),
                      printer_name=profile["machine_name"]["default_value"], quality=profile["quality_name"]["default_value"])
    # CuraEngine FffPolygonGenerator::sliceModel rounds heights in integer microns
    # for MIDDLE slicing tolerance. The first layer can have a different height.
    height = round(np.ptp(host[:, 2]) * 1000)
    first = round(report["initial_layer_height_mm"] * 1000)
    step = round(report["layer_height_mm"] * 1000)
    if min(first, step) < 1:
        parser.error("Positive initial and regular layer heights are required.")
    expected_layers = 1 + (height - first + step // 2) // step if height >= first else int(height > first // 2)
    if variation is not None:
        expected_layers = None
    report["expected_layers"] = expected_layers
    with tempfile.TemporaryDirectory(prefix="tpms-cura-slice-") as temporary:
        for name, stl in (("I2Y", args.i2y), ("SchwarzP", args.schwarz_p)):
            geometry = measure_model(stl, host, host_faces, host_mm3)
            slices = []
            for run in range(1, args.slice_runs + 1):
                label = name if run == 1 else f"{name}-run{run}"
                slices.append(slice_model(cura, stl.resolve(), label, out, Path(temporary), args.profile_dir, args.rotation_z))
            ok = (geometry.get("material_bodies") == 1 and geometry.get("outside_triangles") == 0 and
                  geometry["surface_euler_characteristic"] == expected_euler[name] and
                  geometry.get("outside_mm3") == 0 and abs(geometry["porosity_percent"] - 70) <= 0.1 and
                  all(slice_passed(s, expected_layers, height, first, step, variation) for s in slices))
            report["models"][name] = dict(geometry=geometry, slice=slices[0], passed=ok)
            if len(slices) > 1:
                report["models"][name]["additional_slices"] = slices[1:]
            print(f"{name} {'PASS' if ok else 'FAIL'}: porosity={geometry['porosity_percent']:.6f}%, "
                  f"bodies={geometry.get('material_bodies')}, outside={geometry.get('outside_mm3')} mm3, "
                  f"layers={[s['layers_with_model_extrusion'] for s in slices]}, "
                  f"diagnostics={[s['diagnostics'] for s in slices]}", flush=True)
    report["passed"] = all(v["passed"] for v in report["models"].values())
    (out / "verification.json").write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    raise SystemExit(0 if report["passed"] else 1)


if __name__ == "__main__":
    main()
