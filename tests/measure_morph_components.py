"""Audit the connected-only morph against the full material of the same sleeve.
Input meshes must be closed, consistently oriented binary STL files in millimetres.
Requires numpy and libigl with CGAL bindings, as does measure_containment.py.
"""

import argparse
import csv
import hashlib
import json
from pathlib import Path

import igl
from igl.copyleft import cgal
import numpy as np

from measure_containment import read_stl, volume


def material_components(points, faces):
    """Assign each inward cavity shell to its nearest enclosing outward shell."""
    count, shell = igl.facet_components(faces)
    face_groups = [np.flatnonzero(shell == i) for i in range(count)]
    volumes = [volume(points, faces[group]) for group in face_groups]
    if any(v == 0 for v in volumes):
        raise ValueError("A boundary shell has zero oriented volume.")
    outer = [i for i, v in enumerate(volumes) if v > 0]
    bounds = [points[faces[g]].reshape(-1, 3) for g in face_groups]
    boxes = [(p.min(axis=0), p.max(axis=0)) for p in bounds]
    owner = np.arange(count)
    for cavity, cavity_volume in enumerate(volumes):
        if cavity_volume > 0:
            continue
        # A point on this shell lies strictly inside all of its true enclosing
        # outer shells, even when the cavity itself contains a detached island.
        p = points[faces[face_groups[cavity][0]]].mean(axis=0)
        containers = []
        for i in outer:
            lo, hi = boxes[i]
            if np.all(lo <= p) and np.all(p <= hi):
                winding = igl.winding_number(points, faces[face_groups[i]], p)
                if winding > .5:
                    containers.append(i)
        if not containers:
            raise ValueError("Inward shell has no enclosing outward shell.")
        owner[cavity] = min(containers, key=lambda i: volumes[i])

    material = owner[shell]
    components = []
    for i in outer:
        group = np.flatnonzero(material == i)
        lo, hi = boxes[i]
        components.append({
            "face_indices": group, "faces": len(group),
            "volume_mm3": volume(points, faces[group]),
            "bbox_min_mm": lo.tolist(), "bbox_max_mm": hi.tolist(),
            "cavity_shells": int(np.count_nonzero(owner == i)) - 1,
        })
    components.sort(key=lambda row: -row["volume_mm3"])
    return components


def clip_z(points, faces, lower, upper):
    # Enlarge both transverse dimensions so only the two Z caps cut the STL.
    x0, y0 = points.min(axis=0)[:2] - 1
    x1, y1 = points.max(axis=0)[:2] + 1
    corners = np.array([
        [x0,y0,lower], [x1,y0,lower], [x1,y1,lower], [x0,y1,lower],
        [x0,y0,upper], [x1,y0,upper], [x1,y1,upper], [x0,y1,upper],
    ])
    box = np.array([
        [0,2,1], [0,3,2], [4,5,6], [4,6,7], [0,1,5], [0,5,4],
        [3,7,6], [3,6,2], [0,4,7], [0,7,3], [1,2,6], [1,6,5],
    ], dtype=np.int64)
    return cgal.mesh_boolean(points, faces, corners, box, "intersection")


def face_signature(points, faces):
    # Compare complete triangles at STL precision, independent of facet and
    # vertex order. A coordinate shared by different triangles stays distinct.
    triangles = np.ascontiguousarray(points[faces], dtype="<f4")
    triples = np.sort(triangles.view("V12").reshape(-1, 3), axis=1)
    return hashlib.sha256(np.sort(triples.view("V36").ravel()).tobytes()).hexdigest()


def cap_area(triangles, z):
    cap = triangles[np.all(triangles[:, :, 2] == z, axis=1)]
    normal = np.cross(cap[:, 1] - cap[:, 0], cap[:, 2] - cap[:, 0])
    return float(.5 * np.sum(np.abs(normal[:, 2])))


def analyze(path, lower, upper):
    points, faces, sha = read_stl(path)
    whole = material_components(points, faces)
    if not whole:
        raise ValueError(f"{path} has no outward material shell.")
    parents = np.full(len(faces), -1, dtype=np.int64)
    for i, part in enumerate(whole):
        indices = part.pop("face_indices")
        parents[indices] = i
        part.update(id=f"G{i+1:02d}", band_ids=[], band_mm3=0.0,
                    geometry_sha256=face_signature(points, faces[indices]))

    clipped, cut_faces, ancestry = clip_z(points, faces, lower, upper)
    band = material_components(clipped, cut_faces)
    if not band:
        raise ValueError(f"No material between Z={lower:g} and {upper:g} in {path}.")
    for i, part in enumerate(band):
        group = part.pop("face_indices")
        local = clipped[cut_faces[group]]
        # A capped piece inherits its original face ancestry from every non-box
        # facet. This identifies where it belongs in the uncut model.
        original_faces = ancestry[group]
        parent_ids = np.unique(parents[original_faces[original_faces < len(faces)]])
        if len(parent_ids) != 1 or parent_ids[0] < 0:
            raise ValueError("A clipped component has no unique parent material.")
        parent = whole[parent_ids[0]]
        bottom, top = cap_area(local, lower), cap_area(local, upper)
        if top > 0 and bottom > 0:
            role = "through_band"
        elif parent_ids[0] != 0:
            role = "detached"
        else:
            if len(band) > 1 and bottom == 0 and top == 0:
                raise ValueError("Unconnected band piece has no plateau connection.")
            role = "connected_via_plateau"
        part.update(id=f"B{i+1:02d}", parent_id=parent["id"], role=role,
                    lower_cap_mm2=bottom, upper_cap_mm2=top)
        parent["band_ids"].append(part["id"])
        parent["band_mm3"] += part["volume_mm3"]

    band_volume = sum(p["volume_mm3"] for p in band)
    total_volume = sum(p["volume_mm3"] for p in whole)
    for i, part in enumerate(whole):
        if i == 0:
            role = "main"
        elif not part["band_ids"]:
            role = "detached_outside_only"
        elif part["bbox_min_mm"][2] >= lower and part["bbox_max_mm"][2] <= upper:
            role = "detached_inside_only"
        else:
            role = "detached_crosses_band_edge"
        part["role"] = role
        part["outside_band_mm3"] = max(0, part["volume_mm3"] - part["band_mm3"])
    totals = {}
    for role in ("through_band", "connected_via_plateau", "detached"):
        pieces = [p for p in band if p["role"] == role]
        material = sum(p["volume_mm3"] for p in pieces)
        totals[role] = {
            "pieces": len(pieces), "volume_mm3": material,
            "percent_of_band": 100*material/band_volume,
            "percent_of_whole": 100*material/total_volume,
        }
    return {
        "stl": path.name, "sha256": sha, "triangles": len(faces),
        "total_mm3": total_volume, "band_mm3": band_volume, "band_totals": totals,
        "whole_materials": whole, "band_materials": band,
    }


def write_inventory(path, models):
    fields = ["model", "level", "id", "parent_id", "role", "faces", "cavity_shells",
              "volume_mm3", "band_mm3", "outside_band_mm3", "percent_of_whole",
              "band_percent_of_band", "lower_cap_mm2", "upper_cap_mm2"]
    fields += [f"{axis}_{side}_mm" for axis in "xyz" for side in ("min", "max")]
    with path.open("w", encoding="utf-8-sig", newline="") as output:
        writer = csv.DictWriter(output, fields)
        writer.writeheader()
        for name, model in models.items():
            for level in ("whole_materials", "band_materials"):
                for part in model[level]:
                    row = {k: part[k] for k in fields if k in part}
                    vol = part["volume_mm3"]
                    band_vol = part.get("band_mm3", vol)
                    row.update(model=name, level=level, volume_mm3=vol, band_mm3=band_vol,
                               percent_of_whole=100*vol/model["total_mm3"],
                               band_percent_of_band=100*band_vol/model["band_mm3"])
                    for i, axis in enumerate("xyz"):
                        row[f"{axis}_min_mm"] = part["bbox_min_mm"][i]
                        row[f"{axis}_max_mm"] = part["bbox_max_mm"][i]
                    writer.writerow(row)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path, help="Original lattice sleeve")
    parser.add_argument("baseline", type=Path, help="Full beta.9 morph STL")
    parser.add_argument("connected", type=Path, help="Connected-only morph STL")
    parser.add_argument("output", type=Path, help="Directory for the JSON and CSV reports")
    parser.add_argument("--band", type=float, nargs=2, default=(3, 9), metavar=("LOW", "HIGH"))
    args = parser.parse_args()
    lo, hi = args.band
    if not np.isfinite([lo, hi]).all() or not lo < hi:
        parser.error("--band needs finite, increasing Z coordinates in mm")
    models = {name: analyze(getattr(args, name), lo, hi) for name in ("source", "baseline", "connected")}
    old, new = models["baseline"], models["connected"]
    same_main = old["whole_materials"][0]["geometry_sha256"] == new["whole_materials"][0]["geometry_sha256"]
    old_branches = [b for b in old["band_materials"] if b["role"] == "connected_via_plateau"]
    result = {
        "band_z_mm": [lo, hi], "models": models,
        "connected_material_count": len(new["whole_materials"]),
        "same_main_triangles": same_main,
        "old_plateau_branches": [b["id"] for b in old_branches],
        "old_plateau_branch_mm3": sum(b["volume_mm3"] for b in old_branches),
    }
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "component-map.json").write_text(json.dumps(result, indent=2), encoding="utf-8")
    write_inventory(args.output / "component-inventory.csv", models)
    if len(new["whole_materials"]) != 1 or not same_main:
        raise SystemExit("The example did not retain exactly the baseline main body's triangle set. See component-map.json.")
    print(f"One material body. All {len(old_branches)} original plateau-connected branches retained.")


if __name__ == "__main__":
    main()
