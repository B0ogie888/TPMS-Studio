"""Check a body-filtered binary STL against the exact selected triangles of its original.

Body IDs are one-based in descending material volume. The source part is the
closed host STL used by TPMS Studio. All coordinates and output volumes use mm.
"""
import argparse
import json
from pathlib import Path

import numpy as np
from igl.copyleft import cgal

from measure_containment import read_stl, volume
from measure_morph_components import face_signature, material_components


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path)
    parser.add_argument("original", type=Path)
    parser.add_argument("edited", type=Path)
    parser.add_argument("--keep", type=int, nargs="+", default=[1])
    args = parser.parse_args()
    host, host_faces, host_sha = read_stl(args.host)
    whole, full_faces, full_sha = read_stl(args.original)
    edited, edited_faces, edited_sha = read_stl(args.edited)
    full_volume = volume(whole, full_faces)
    edited_volume = volume(edited, edited_faces)
    host_volume = volume(host, host_faces)
    bodies = material_components(whole, full_faces)
    retained = sorted(set(args.keep))
    if any(i < 1 or i > len(bodies) for i in retained):
        parser.error(f"Body IDs must lie between 1 and {len(bodies)}.")
    expected = np.concatenate([bodies[i-1]["face_indices"] for i in retained])
    if face_signature(whole, full_faces[expected]) != face_signature(edited, edited_faces):
        raise ValueError("Exported triangles differ from the requested selection.")
    edited_bodies = material_components(edited, edited_faces)
    if len(edited_bodies) != len(retained) or not np.isclose(edited_volume, volume(whole, full_faces[expected]), rtol=1e-10):
        raise ValueError("Exported body count or oriented volume does not match the selected material.")
    exterior, exterior_faces, _ = cgal.mesh_boolean(edited, edited_faces, host, host_faces, "difference")
    result = dict(host_sha256=host_sha, original_sha256=full_sha, exported_sha256=edited_sha,
                  host_volume_mm3=host_volume, bodies_before=len(bodies),
                  original_body_volumes_mm3=[b["volume_mm3"] for b in bodies],
                  original_material_mm3=full_volume, original_void_percent=100*(1-full_volume/host_volume),
                  kept_ids=retained, bodies_after=len(edited_bodies), exported_material_mm3=edited_volume,
                  exported_void_percent=100*(1-edited_volume/host_volume), triangles_after=len(edited_faces),
                  retained_share_of_material_percent=100*edited_volume/full_volume,
                  source_selection_matches=True, outside_triangles=len(exterior_faces), outside_mm3=volume(exterior, exterior_faces))
    print(json.dumps(result, indent=2, allow_nan=False))
    if len(exterior_faces):
        raise SystemExit("The exported material extends outside the host.")


if __name__ == "__main__":
    main()
