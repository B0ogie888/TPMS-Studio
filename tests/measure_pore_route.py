"""Certify a pore centreline exported by the application against two binary STLs.

The sphere stays inside the original part and outside the generated material. The
two section planes constrain its centreline, including its endpoints. They are
virtual sections through the original part, so the sphere may straddle a plane.
Optionally prove that a larger diameter cannot join even the full cross-sections.
"""

import argparse
import hashlib
import json
import math
from pathlib import Path

import igl
import numpy as np

from measure_containment import read_stl
from measure_morph_clearance import Surface, exclude_diameter, read_path, verify_path


def audit_route(host, material, points, axis, section, radius_tolerance, entry, exit_port):
    hv, hf, host_hash = host
    mv, mf, material_hash = material
    lower, upper = sorted(section)
    if not all(map(math.isfinite, section)) or lower == upper:
        raise ValueError("Select two distinct finite section positions in mm")
    # Include both complete surfaces, even if a shorter visual preview is displayed.
    # The reversed inner mesh yields winding +1 in the relevant pore space. The
    # route must have strictly positive clearance, so checking its start labels the
    # connected component for the entire polyline once all segments are certified.
    vertices = np.concatenate((hv, mv))
    faces = np.concatenate((hf, mf[:, ::-1] + len(hv)))
    boundary = Surface(vertices, np.ascontiguousarray(faces))
    seed = np.ascontiguousarray(points[0])
    host_winding = float(igl.winding_number(hv, hf, seed))
    material_winding = float(igl.winding_number(mv, mf, seed))
    if abs(host_winding - 1) > 1e-6 or abs(material_winding) > 1e-6:
        raise ValueError("Entry must lie inside the original part and outside generated material")
    port_results = []
    for name, p, plane, disk in zip(("entry", "exit"), (points[0], points[-1]), section, (entry, exit_port)):
        if abs(p[axis] - plane) > boundary.guard:
            raise ValueError(f"The {name} endpoint misses the specified section plane")
        record = dict(section_mm=plane, point_mm=p.tolist())
        if disk is not None:
            center, radius = disk[:3], disk[3]
            if not all(map(math.isfinite, disk)) or radius <= 0 or abs(center[axis]-plane) > boundary.guard:
                raise ValueError(f"Invalid {name} port centre or radius")
            offset = float(np.linalg.norm(np.delete(p-center, axis)))
            if offset > radius + boundary.guard:
                raise ValueError(f"The path misses the selected {name} port disk")
            record.update(disk_center_mm=center, disk_radius_mm=radius, endpoint_offset_mm=offset)
        port_results.append(record)
    ordered = points if section[0] < section[1] else points[::-1].copy()
    # verify_path bounds every segment using the 1-Lipschitz distance to the
    # nearest triangle. It subdivides ambiguous intervals until the tolerance is met.
    route = verify_path(boundary, ordered, axis, lower, upper, radius_tolerance)
    face = route.pop("nearest_stl_face_zero_based")
    route["nearest_boundary"] = "host" if face < len(hf) else "material"
    route["nearest_face_zero_based"] = int(face if face < len(hf) else face-len(hf))
    return dict(host_sha256=host_hash, material_sha256=material_hash, axis="XYZ"[axis],
                section_order_mm=section, entry=port_results[0], exit=port_results[1],
                entry_winding_host=host_winding, entry_winding_material=material_winding,
                continuous_sphere_path=route)


def audit_global_bound(host, material, axis, section, diameter, step, refinements, focus=None):
    from igl.copyleft import cgal

    # The exact Boolean removes the material and preserves any original interior
    # cavities, including the sleeve's central bore. There is no exterior bypass
    # in the signed domain tested by the optimistic cell cover.
    vertices, faces, _ = cgal.mesh_boolean(host[0], host[1], material[0], material[1], "difference")
    return exclude_diameter(vertices, faces, axis, min(section), max(section), diameter, step, refinements,
                            focus_section=focus)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path, help="Original closed STL")
    parser.add_argument("material", type=Path, help="Generated solid in STL format")
    parser.add_argument("path", type=Path, help="CSV/TSV with x_mm,y_mm,z_mm in world coordinates")
    parser.add_argument("output", type=Path, help="Destination for the measured JSON report")
    parser.add_argument("--axis", choices=list("XYZ"), default="Z")
    parser.add_argument("--sections", type=float, nargs=2, default=(3., 9.), metavar=("ENTRY", "EXIT"))
    parser.add_argument("--entry-disk", type=float, nargs=4, metavar=("X", "Y", "Z", "R"))
    parser.add_argument("--exit-disk", type=float, nargs=4, metavar=("X", "Y", "Z", "R"))
    parser.add_argument("--diameter", type=float, help="Required certified passing diameter in mm")
    parser.add_argument("--radius-tolerance", type=float, default=1e-6)
    parser.add_argument("--exclude", type=float, help="Diameter to exclude for every possible route")
    parser.add_argument("--step", type=float, default=.3, help="Coarse cell size for global exclusion, mm")
    parser.add_argument("--refinements", type=int, default=5, help="Maximum cell subdivisions for exclusion")
    parser.add_argument("--focus-section", type=float,
                        help="After whole-band pruning, refine near this axial position in mm for exclusion")
    args = parser.parse_args()
    axis = "XYZ".index(args.axis)
    if args.diameter is not None and not (math.isfinite(args.diameter) and args.diameter > 0):
        parser.error("--diameter must be positive and finite")
    if args.output.resolve() in {path.resolve() for path in (args.host, args.material, args.path)}:
        parser.error("The JSON report must be separate from the two STLs and the input route")
    host, material = read_stl(args.host), read_stl(args.material)
    report = audit_route(host, material, read_path(args.path), axis, args.sections, args.radius_tolerance,
                         args.entry_disk, args.exit_disk)
    report["path_csv_sha256"] = hashlib.sha256(args.path.read_bytes()).hexdigest()
    measured = report["continuous_sphere_path"]
    if args.diameter is not None:
        report["requested_diameter_mm"] = args.diameter
        report["requested_diameter_passes"] = measured["path_diameter_lower_mm"] >= args.diameter
    if args.exclude is not None:
        report["full_sections_exclusion"] = audit_global_bound(host, material, axis, args.sections, args.exclude,
                                                              args.step, args.refinements, args.focus_section)
        if report["full_sections_exclusion"]["excluded"] and measured["path_diameter_lower_mm"] >= args.exclude:
            raise ValueError("Global exclusion contradicts the continuous route certificate")
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False), encoding="utf-8")
    print(f"Certified diameter along entire path: {measured['path_diameter_lower_mm']:.9f} mm "
          f"({measured['path_vertices']} vertices).")
    if report.get("requested_diameter_passes") is False:
        raise SystemExit("The requested diameter was not certified on this route; see the report")
    if args.exclude is not None:
        if not report["full_sections_exclusion"]["excluded"]:
            raise SystemExit("The cell cover is inconclusive at this resolution; see the report")
        print(f"Excluded between the two full cross-sections: {args.exclude:g} mm.")


if __name__ == "__main__":
    main()
