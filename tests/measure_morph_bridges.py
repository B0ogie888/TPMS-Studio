"""Measure a band-bridge export against its previous connected STL and source lattice.

Reads binary STL triangles in mm. Requires numpy, libigl (including CGAL), and scipy for
the optional pore witness. Use --measure-only to report a baseline that has several pieces.
"""

import argparse
import json
import math
import os
import struct
import tempfile
from pathlib import Path

import igl
import numpy as np
from igl.copyleft import cgal

from measure_containment import read_stl, volume
from measure_morph_components import cap_area, clip_z, material_components


def closed_manifold(faces):
    edges = np.sort(np.concatenate((faces[:, [0, 1]], faces[:, [1, 2]], faces[:, [2, 0]])), axis=1)
    if np.any(np.unique(edges, axis=0, return_counts=True)[1] != 2):
        return False
    return bool(igl.is_edge_manifold(faces)[0] and np.all(igl.is_vertex_manifold(faces)))


def compact(points, faces):
    used, index = np.unique(faces, return_inverse=True)
    return np.ascontiguousarray(points[used]), np.ascontiguousarray(index.reshape(-1, 3))


def oriented_keys(points, faces):
    # Canonical cyclic rotation at STL precision keeps the winding and ignores
    # ordering of triangles and vertex indices.
    xyz = np.ascontiguousarray(points[faces], dtype="<f4").view("V12").reshape(-1, 3)
    rotations = [np.ascontiguousarray(np.roll(xyz, k, axis=1)).view("V36").ravel() for k in range(3)]
    return np.sort(np.stack(rotations), axis=0)[0]


def changed_facets(old, new, lower, upper, old_band_ids):
    a, f = old
    b, g = new
    ka, kb = oriented_keys(a, f), oriented_keys(b, g)
    removed_ids = np.flatnonzero(~np.isin(ka, kb))
    removed, added = f[removed_ids], g[~np.isin(kb, ka)]
    if not len(removed) and not len(added):
        z_range = []
    else:
        z = np.concatenate([a[removed, 2].ravel(), b[added, 2].ravel()])
        z_range = [z.min(), z.max()]
    result = dict(unchanged_original=len(f)-len(removed), replaced_original=len(removed), added=len(added),
                  changed_z_range_mm=z_range,
                  confined_to_band=bool(not z_range or lower <= z_range[0] <= z_range[1] <= upper))
    # For a local disk-to-disk modification the oriented difference boundary
    # consists of the added triangles and the reversed original contact disks.
    # Its shells identify the patch pairs; full CGAL differences independently
    # establish volume preservation and containment of the complete bodies.
    patches = []
    if z_range:
        triangles = np.concatenate((a[removed][:, [0, 2, 1]], b[added]))
        vertices, faces = np.unique(triangles.reshape(-1, 3), axis=0, return_inverse=True)
        faces = faces.reshape(-1, 3)
        if closed_manifold(faces):
            count, shells = igl.facet_components(faces)
            for i in range(count):
                group = np.flatnonzero(shells == i)
                caps = group[group < len(removed)]
                ids = np.unique(old_band_ids[removed_ids[caps]])
                points = vertices[faces[group]].reshape(-1, 3)
                patches.append(dict(old_band_ids=[f"B{k+1:02d}" for k in ids if k >= 0],
                                    replaced_original=len(caps), added=len(group)-len(caps),
                                    net_added_mm3=volume(vertices, faces[group]),
                                    bbox_min_mm=points.min(axis=0).tolist(), bbox_max_mm=points.max(axis=0).tolist()))
    result["local_patches"] = sorted(patches, key=lambda p: p["old_band_ids"])
    return result


def sections(points, faces, spans):
    """Divergence theorem with flux Fz = max(z-cut,0), integrated over each triangle."""
    tri = points[faces]
    nz = .5 * np.cross(tri[:, 1]-tri[:, 0], tri[:, 2]-tri[:, 0])[:, 2]
    a, b, c = np.sort(tri[:, :, 2], axis=1).T
    mean = (a+b+c) / 3
    above = {}
    for cut in np.unique(spans):
        all_above = cut <= a
        integral = np.where(all_above, mean - cut, 0.)
        low = (a < cut) & (cut < b)
        integral[low] = (mean[low] - cut + (cut-a[low])**3 /
                         (3*(b[low]-a[low])*(c[low]-a[low])))
        high = (b <= cut) & (cut < c) & ~all_above
        integral[high] = (c[high]-cut)**3 / (3*(c[high]-a[high])*(c[high]-b[high]))
        above[cut] = np.sum(nz * integral, dtype=np.float64)
    return np.array([above[left]-above[right] for left, right in spans])


def porosity(source, baseline, candidate, lower, upper, period):
    lo, hi = source[0][:, 2].min(), source[0][:, 2].max()
    centers = np.linspace(max(lo+period/2, lower), min(hi-period/2, upper), 201)
    if centers[-1] < centers[0]:
        raise ValueError("No full period window fits at any centre inside the band")
    thirds = np.linspace(lower, upper, 4)
    spans = [(lo, hi), (lo, lower), (upper, hi), (lower, upper)]
    spans += list(zip(thirds, thirds[1:])) + [(q-period/2, q+period/2) for q in centers]
    domain = sections(*source, spans)
    if np.any(domain <= 0):
        raise ValueError("An evaluated slab has zero source volume")
    results = {}
    for name, body in (("baseline", baseline), ("export", candidate)):
        actual = sections(*body, spans)
        p = 100*(1-actual/domain)
        results[name] = dict(whole_pct=p[0], plateau_pct=p[1:3].tolist(), band_pct=p[3],
                             thirds_pct=p[4:7].tolist(), window_min_pct=p[7:].min(),
                             window_max_pct=p[7:].max(), windows_pct=p[7:].tolist(),
                             whole_material_mm3=actual[0], band_material_mm3=actual[3])
    results["window_centers_z_mm"] = centers.tolist()
    return results


def axial_bore(points, faces):
    """Distance in XY from the Z axis to the projected triangles of this specific sleeve."""
    xy = points[faces, :2]
    near = math.inf
    signs = []
    for i in range(3):
        a, b = xy[:, i], xy[:, (i+1) % 3]
        e = b-a
        sq = np.einsum("ij,ij->i", e, e)
        t = np.clip(-np.einsum("ij,ij->i", e, a) / np.where(sq > 0, sq, 1.), 0., 1.)
        foot = a + t[:, None]*e
        near = min(near, np.einsum("ij,ij->i", foot, foot).min())
        signs.append(a[:, 0]*b[:, 1] - a[:, 1]*b[:, 0])
    sign = np.column_stack(signs)
    nondegenerate = sign.sum(axis=1) != 0
    if np.any(nondegenerate & (np.all(sign >= 0, axis=1) | np.all(sign <= 0, axis=1))):
        return 0.
    return max(0., 2*(np.sqrt(near)-1e-10*max(1., np.abs(points).max())))


def pore_witness(source, candidate, lower, upper, step):
    """A positive-radius route in source material outside the export, confined by both STLs."""
    from scipy import ndimage

    sv, sf = source
    vv, ff = candidate
    low, high = sv.min(axis=0), sv.max(axis=0)
    low[2], high[2] = lower, upper
    n = np.maximum(2, np.ceil((high-low)/step).astype(int)+1)
    if math.prod(n.tolist()) > 6000000:
        raise ValueError("Pore witness exceeds 6 million nodes; increase --pore-step")
    coord = [np.linspace(a, b, k) for a, b, k in zip(low, high, n)]
    dx = max(q[1]-q[0] for q in coord)
    guard = max(1., np.abs(sv).max(), np.abs(vv).max())*1e-10
    clearance = np.empty(tuple(n))
    trees = []
    for v, f in (source, candidate):
        tree = igl.AABB()
        tree.init(v, f)
        trees.append(tree)
    for z in range(n[2]):
        p = np.array(np.meshgrid(coord[0], coord[1], [coord[2][z]], indexing="ij")).reshape(3, -1).T.copy()
        ds = [tree.squared_distance(v, f, p)[0] for tree, (v, f) in zip(trees, (source, candidate))]
        clearance[:, :, z] = np.sqrt(np.minimum(*ds)).reshape(n[0], n[1])
    # All points of a face-neighbor edge are <= dx/2 from one endpoint. Winding
    # at one starting node classifies its entire positive-clearance component.
    def spans(radius):
        mask, _ = ndimage.label(clearance > radius + .5*dx + guard)
        hits = np.intersect1d(mask[:, :, 0], mask[:, :, -1])
        for label in hits[hits > 0]:
            i, j = np.argwhere(mask[:, :, 0] == label)[0]
            point = np.array([coord[0][i], coord[1][j], coord[2][0]])
            if igl.winding_number(sv, sf, point) > .5 and abs(igl.winding_number(vv, ff, point)) < .5:
                return point.tolist()
        return None
    a, b, witness = 0., max(high-low), spans(0.)
    if witness is not None:
        for _ in range(17):
            mid = (a+b)/2
            seed = spans(mid)
            if seed is None:
                b = mid
            else:
                a, witness = mid, seed
    return dict(grid_step_mm=dx, grid_shape=n.tolist(), through_radius_lower_mm=a, seed_mm=witness)


def report(source_path, baseline_path, candidate_path, lower, upper, period, pore_step):
    sv, sf, sh = read_stl(source_path)
    ov, of, oh = read_stl(baseline_path)
    v, f, sha = read_stl(candidate_path)
    src, old, new = (sv, sf), (ov, of), (v, f)
    if not closed_manifold(f):
        raise ValueError("Export has an open, non-manifold or inconsistently oriented boundary")
    cv, cf, _ = clip_z(v, f, lower, upper)
    if not len(cf) or not closed_manifold(cf):
        raise ValueError("Export clipped to the band does not have a closed manifold boundary")
    pieces = material_components(cv, cf)
    whole = material_components(v, f)
    bv, bf, ancestry = clip_z(ov, of, lower, upper)
    old_band_ids = np.full(len(of), -1, dtype=np.int64)
    original = material_components(bv, bf)
    # Compare original binary operands before clipping to avoid rounded cap vertices
    # from a first CGAL boolean being mistaken for genuine missing material.
    if oh == sha:
        lost_points, lost_faces = np.empty((0, 3)), np.empty((0, 3), dtype=np.int64)
    else:
        lost_points, lost_faces, _ = cgal.mesh_boolean(ov, of, v, f, "difference")
    exterior, exterior_faces, _ = cgal.mesh_boolean(v, f, sv, sf, "difference")
    branches = []
    for i, part in enumerate(original):
        piece_ids = part["face_indices"]
        faces = bf[piece_ids]
        inherited = ancestry[piece_ids]
        old_band_ids[inherited[inherited < len(of)]] = i
        tri = bv[faces]
        start, end = cap_area(tri, lower), cap_area(tri, upper)
        missing = len(lost_faces) != 0
        if missing:
            # When the full containment proof fails, measure each old band
            # component separately on its capped geometry for diagnostics.
            local, local_faces = compact(bv, faces)
            lost, remainder, _ = cgal.mesh_boolean(local, local_faces, v, f, "difference")
            missing = len(remainder) != 0
            lost_volume = volume(lost, remainder)
        else:
            lost_volume = 0.
        branches.append(dict(id=f"B{i+1:02d}", old_mm3=part["volume_mm3"], lost_mm3=lost_volume,
                             retained_mm3=part["volume_mm3"]-lost_volume, fully_retained=not missing,
                             role="through" if start and end else "branch", at_lower=bool(start), at_upper=bool(end),
                             bbox_min_mm=part["bbox_min_mm"], bbox_max_mm=part["bbox_max_mm"]))
    audit = dict(source_sha256=sh, baseline_sha256=oh, export_sha256=sha, export_faces=len(f),
                 band_z_mm=[lower, upper], period_mm=period, whole_components=len(whole),
                 band_components=len(pieces), old_band_components=len(original),
                 band_components_mm3=[p["volume_mm3"] for p in pieces],
                 band_component_volumes_include_cavities=True, baseline_material_missing_triangles=len(lost_faces),
                 baseline_material_missing_mm3=volume(lost_points, lost_faces),
                 outside_triangles=len(exterior_faces), outside_mm3=volume(exterior, exterior_faces),
                 original_band_components=branches, changed_facets=changed_facets(old, new, lower, upper, old_band_ids),
                 porosity=porosity(src, old, new, lower, upper, period),
                 axial_bore_diameter_mm={"baseline":axial_bore(*old), "export":axial_bore(*new)})
    if pore_step:
        audit["pore_inside_lattice"] = pore_witness(src, new, lower, upper, pore_step)
    return audit, (cv, cf)


def save_band(destination, geometry, audit):
    """Publish the STL only after validating the actual round-tripped float32 triangles."""
    vertices, faces = geometry
    triangles = np.ascontiguousarray(vertices[faces], dtype="<f4")
    lo, hi = audit["band_z_mm"]
    low32, high32 = np.float32(lo), np.float32(hi)
    if float(low32) < lo:
        low32 = np.nextafter(low32, np.float32(np.inf))
    if float(high32) > hi:
        high32 = np.nextafter(high32, np.float32(-np.inf))
    if low32 >= high32:
        raise ValueError("This band has no representable float32 thickness")
    triangles[:, :, 2] = np.clip(triangles[:, :, 2], low32, high32)
    tri64 = triangles.astype(np.float64)
    normals = np.cross(tri64[:, 1]-tri64[:, 0], tri64[:, 2]-tri64[:, 0])
    length = np.linalg.norm(normals, axis=1)
    if np.any(length == 0):
        raise ValueError("The band cap has a degenerate triangle after float32 conversion")
    record = np.dtype([("normal", "<f4", 3), ("vertices", "<f4", (3, 3)), ("attribute", "<u2")])
    data = np.zeros(len(faces), dtype=record)
    data["vertices"] = triangles
    data["normal"] = normals / length[:, None]
    temp = None
    try:
        with tempfile.NamedTemporaryFile(dir=destination.parent, prefix=".bridge-band-", suffix=".stl", delete=False) as out:
            temp = Path(out.name)
            out.write(b"TPMS Studio independent CGAL band".ljust(80, b"\0"))
            out.write(struct.pack("<I", len(faces)))
            out.write(data.tobytes())
        p, f, sha = read_stl(temp)
        if not closed_manifold(f):
            raise ValueError("Exported band is open or non-manifold at STL precision")
        _, _, pairs, _, _ = cgal.remesh_self_intersections(p, f, detect_only=True, first_only=True)
        if len(pairs):
            raise ValueError("Float32 band STL contains intersecting triangles")
        materials = material_components(p, f)
        actual = volume(p, f)
        exact = sum(audit["band_components_mm3"])
        tolerance = max(1e-9, abs(exact)*1e-6)
        zmin, zmax = p[:, 2].min(), p[:, 2].max()
        if (len(materials) != audit["band_components"] or zmin < lo or zmax > hi or abs(actual-exact) > tolerance):
            raise ValueError("Band STL reread differs in component count, bounds or volume")
        info = dict(file=destination.name, sha256=sha, triangles=len(f), material_components=len(materials),
                    z_range_mm=[zmin,zmax], volume_mm3=actual, volume_change_mm3=actual-exact,
                    volume_tolerance_mm3=tolerance, closed_manifold=True, self_intersections=0)
        os.replace(temp, destination)
        return info
    finally:
        if temp is not None and temp.exists():
            temp.unlink()


def main():
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("source", type=Path)
    p.add_argument("previous", type=Path, help="Previous connected export before bridges")
    p.add_argument("export", type=Path, help="Export being checked")
    p.add_argument("output", type=Path, help="Destination JSON report")
    p.add_argument("--band", type=float, nargs=2, default=(3., 9.))
    p.add_argument("--period", type=float, default=8.)
    p.add_argument("--pore-step", type=float, default=0., help="Optional grid step (mm) for a pore-path lower bound")
    p.add_argument("--band-stl", type=Path, help="Save the independently clipped and validated binary STL")
    p.add_argument("--expect-branches", type=int, help="Expected number of previous pieces attached through a plateau")
    p.add_argument("--target-porosity", type=float, help="Check the morph tolerances (1/3/2 percentage points)")
    p.add_argument("--measure-only", action="store_true", help="Allow multiple pieces for a baseline control")
    args = p.parse_args()
    if not np.isfinite([*args.band, args.period, args.pore_step]).all() or not args.band[0] < args.band[1] or args.period <= 0 or args.pore_step < 0:
        p.error("Band, period and optional pore step must be finite and physically ordered")
    if args.expect_branches is not None and args.expect_branches < 0:
        p.error("--expect-branches must be nonnegative")
    if args.target_porosity is not None and not 0 <= args.target_porosity <= 100:
        p.error("--target-porosity must be a percentage from 0 to 100")
    inputs = {q.resolve() for q in (args.source, args.previous, args.export)}
    if args.output.resolve() in inputs or (args.band_stl and args.band_stl.resolve() in inputs | {args.output.resolve()}):
        p.error("The JSON and band STL must be separate output files, distinct from every input")
    data, band_geometry = report(args.source, args.previous, args.export, *args.band, args.period, args.pore_step)
    args.output.write_text(json.dumps(data, indent=2, allow_nan=False), encoding="utf-8")
    print(f"Whole/band material components: {data['whole_components']}/{data['band_components']}. "
          f"Old minus new: {data['baseline_material_missing_mm3']:.12g} mm3. "
          f"Outside source: {data['outside_mm3']:.12g} mm3.")
    old_branches = [b for b in data["original_band_components"] if b["role"] == "branch"]
    if args.expect_branches is not None and len(old_branches) != args.expect_branches:
        raise SystemExit(f"Expected {args.expect_branches} previous branches, measured {len(old_branches)}")
    if args.target_porosity is not None:
        target = args.target_porosity
        actual = data["porosity"]["export"]
        groups = [(actual["plateau_pct"] + [actual["band_pct"]], 1.),
                  (actual["thirds_pct"], 3.), (actual["windows_pct"], 2.)]
        if any(abs(sample-target) > tolerance for values, tolerance in groups for sample in values):
            raise SystemExit("Export misses the specified morph porosity tolerance; see the JSON profile")
    if args.pore_step and data["pore_inside_lattice"]["through_radius_lower_mm"] <= 0:
        raise SystemExit("Pore grid could not certify a positive through-radius at this resolution")
    if data["outside_triangles"] or data["baseline_material_missing_triangles"]:
        raise SystemExit("Containment or preservation check failed; see the JSON report")
    if not data["changed_facets"]["confined_to_band"]:
        raise SystemExit("Replaced STL triangles extend beyond the requested band")
    if not args.measure_only and (data["whole_components"] != 1 or data["band_components"] != 1):
        raise SystemExit("The exported material fails the single-component condition in the whole or clipped model")
    if args.band_stl:
        data["band_stl"] = save_band(args.band_stl, band_geometry, data)
        args.output.write_text(json.dumps(data, indent=2, allow_nan=False), encoding="utf-8")


if __name__ == "__main__":
    main()
