"""Independently certify an interior sphere centreline against its exported, oriented binary STL.

The CSV/TSV must contain x_mm, y_mm and z_mm in world coordinates. The JSON report from
the application, when supplied, pins the STL hash, axis, endpoint planes and claimed
lower diameter. All distances below use the triangles read from the STL itself.
"""

import argparse
import csv
import hashlib
import json
import math
from pathlib import Path

import igl
import numpy as np

from measure_containment import read_stl


def read_path(path):
    with path.open(encoding="utf-8-sig", newline="") as source:
        header = source.readline()
        source.seek(0)
        reader = csv.DictReader(source, delimiter="\t" if "\t" in header else ",")
        names = ("x_mm", "y_mm", "z_mm")
        if not all(name in reader.fieldnames for name in names):
            raise ValueError("Missing world-coordinate columns x_mm, y_mm, z_mm")
        points = np.array([[float(row[name]) for name in names] for row in reader])
    if len(points) < 2 or not np.all(np.isfinite(points)):
        raise ValueError("Expected a finite polyline with at least two points")
    return points


class Surface:
    def __init__(self, vertices, faces):
        self.vertices = vertices
        self.faces = faces
        self.tree = igl.AABB()
        self.tree.init(vertices, faces)
        # Protect floating point distances and endpoint comparisons at the STL's coordinate scale.
        self.guard = max(1.0, np.abs(vertices).max()) * 1e-10

    def distances(self, p):
        squared, faces, nearest = self.tree.squared_distance(self.vertices, self.faces, np.ascontiguousarray(p))
        return np.sqrt(squared), faces, nearest


def verify_path(surface, points, axis, lower, upper, radius_tolerance):
    if not 0 < radius_tolerance or not math.isfinite(radius_tolerance):
        raise ValueError("Radius tolerance must be finite and positive")
    coordinate = points[:, axis]
    guard = surface.guard
    if (not lower < upper or abs(coordinate[0]-lower) > guard or abs(coordinate[-1]-upper) > guard
            or coordinate.min() < lower-guard or coordinate.max() > upper+guard):
        raise ValueError("Polyline endpoints or interior do not match the specified slab")
    winding = igl.winding_number(surface.vertices, surface.faces, np.ascontiguousarray(points[0]))
    if not abs(winding-1) < 1e-6:
        raise ValueError(f"First polyline vertex is outside the material (winding number {winding:g})")

    distances, faces, nearest = surface.distances(points)
    i = int(distances.argmin())
    best, center, on_surface, face = distances[i], points[i], nearest[i], int(faces[i])
    a, b = points[:-1], points[1:]
    da, db = distances[:-1], distances[1:]
    covered_lower = math.inf
    evaluations = len(points)
    # For any position on a segment of length L, distance to the entire surface is
    # >= max(da-t, db-(L-t)). The minimum of those cones is (da+db-L)/2.
    # Keep the best actual sample as an upper bound on THIS polyline's minimum.
    while len(a):
        length = np.linalg.norm(b-a, axis=1)
        bounds = (da+db-length)/2 - guard
        refine = bounds < best + guard - radius_tolerance
        if (~refine).any():
            covered_lower = min(covered_lower, float(bounds[~refine].min()))
        if not refine.any():
            break
        a, b, da, db = a[refine], b[refine], da[refine], db[refine]
        mid = (a+b)/2
        if np.any(np.all(mid == a, axis=1) | np.all(mid == b, axis=1)):
            raise ValueError("Requested tolerance is below the numerical resolution of this STL")
        dm, faces, nearest = surface.distances(mid)
        evaluations += len(mid)
        i = int(dm.argmin())
        if dm[i] < best:
            best, center, on_surface, face = dm[i], mid[i], nearest[i], int(faces[i])
        a, b = np.vstack((a,mid)), np.vstack((mid,b))
        da, db = np.r_[da,dm], np.r_[dm,db]
    if covered_lower <= 0:
        raise ValueError("Could not certify a continuous path strictly inside the material")
    return {
        "path_diameter_lower_mm": 2*covered_lower,
        "path_diameter_upper_mm": 2*(best+guard),
        "tightest_sample_mm": center.tolist(),
        "nearest_surface_mm": on_surface.tolist(),
        "nearest_stl_face_zero_based": face,
        "path_vertices": len(points), "distance_evaluations": evaluations,
        "path_length_mm": float(np.linalg.norm(np.diff(points,axis=0),axis=1).sum()),
        "seed_winding_number": float(winding), "radius_tolerance_mm": radius_tolerance,
    }


def x_runs(keys, nx):
    """Inclusive runs of adjacent X cells, with a separate run for each (Z,Y) scanline."""
    if not len(keys):
        return keys, keys
    keys.sort()
    first = np.r_[True, (np.diff(keys) != 1) | (keys[1:] % nx == 0)]
    return keys[first], keys[np.r_[first[1:], True]]


def recover_chain(start, end, shape, edges_a, edges_b):
    """Recover a centre polyline through adjacent, eligible X runs."""
    from scipy import sparse
    from scipy.sparse import csgraph

    nx,ny,nz = map(int,shape)
    n = len(start)
    x0, x1 = start % nx, end % nx
    y, z = (start//nx) % ny, start//nx//ny
    bottom, top = np.flatnonzero(z == 0), np.flatnonzero(z == nz-1)
    a = np.r_[edges_a,bottom,top]
    b = np.r_[edges_b,np.full(len(bottom),n),np.full(len(top),n+1)]
    graph = sparse.coo_matrix((np.ones(len(a),dtype=np.int8),(a,b)),shape=(n+2,n+2)).tocsr()
    _, pred = csgraph.breadth_first_order(graph,n,directed=False)
    order = []
    current = pred[n+1]
    while current != n:
        if current < 0:
            raise ValueError("No connected run path between the end layers")
        order.append(current)
        current = pred[current]
    order.reverse()
    # Move along the old run only as far as needed to reach the next one.
    x = (x0[order[0]]+x1[order[0]])//2
    path = [[x,y[order[0]],z[order[0]]]]
    for old, new in zip(order[:-1],order[1:]):
        edge_x = np.clip(x,max(x0[old],x0[new]-1),min(x1[old],x1[new]+1))
        if edge_x != x:
            path.append([edge_x,y[old],z[old]])
        x = np.clip(edge_x,x0[new],x1[new])
        path.append([x,y[new],z[new]])
    return np.array(path)


def spanning_runs(start, end, shape, recover=False):
    # Two runs on neighboring scanlines touch when their X intervals overlap or
    # are separated by one index (26-neighbor contact). Each run is connected.
    from scipy import sparse
    from scipy.sparse import csgraph

    nx, ny, nz = map(int, shape)
    row = start // nx
    x0, x1, y, z = start % nx, end % nx, row % ny, row // ny
    edges = []
    for dy, dz in ((-1,0), (-1,-1), (0,-1), (1,-1)):
        valid = (y+dy >= 0) & (y+dy < ny) & (z+dz >= 0)
        origin = (row[valid]+dy+dz*ny)*nx
        first = np.searchsorted(end, origin+np.maximum(x0[valid]-1,0))
        last = np.searchsorted(start, origin+np.minimum(x1[valid]+1,nx-1), side="right")
        count = last-first
        sources = np.repeat(np.flatnonzero(valid),count)
        targets = np.repeat(first,count)+np.arange(count.sum())-np.repeat(count.cumsum()-count,count)
        edges.append(np.stack((sources,targets)))
    a, b = np.concatenate(edges,axis=1)
    graph = sparse.coo_matrix((np.ones(len(a),dtype=np.int8),(a,b)),
                              shape=(len(start),len(start))).tocsr()
    _, label = csgraph.connected_components(graph,directed=False)
    both = np.intersect1d(label[z == 0],label[z == nz-1])
    chain = recover_chain(start,end,shape,a,b) if recover and len(both) else None
    return np.isin(label,both), len(both), chain


def merged_runs(groups, nx):
    nonempty = [(a,b) for a,b in groups if len(a)]
    if not nonempty:
        empty = np.empty(0,dtype=np.int64)
        return empty, empty
    start, end = (np.concatenate(values) for values in zip(*nonempty))
    order = np.argsort(start)
    start, end = start[order], end[order]
    first = np.r_[True,(start[1:] != end[:-1]+1) | (start[1:] % nx == 0)]
    return start[first], end[np.r_[first[1:],True]]


def split_full_runs(start, end, shape):
    # All eight children of a cell already known to be far from the boundary
    # can be carried without point queries. A run produces four child scanlines.
    if not len(start):
        return []
    nx,ny = shape[:2]
    row = start//nx
    y, z = row%ny, row//ny
    groups = []
    for dy in (0,1):
        for dz in (0,1):
            base = ((2*z+dz)*2*ny+2*y+dy)*2*nx
            groups.append((base+2*(start%nx),base+2*(end%nx)+1))
    return groups


def child_runs(surface, start, end, shape, origin, size, radius):
    # Expand only parents in components still connecting the two planes. A child
    # is at most its half-diagonal from its centre. Unsigned distances even on
    # the exterior can only overestimate eligibility here; pruning stays safe.
    if not len(start):
        return [], []
    cuts = np.cumsum(end-start+1)
    groups = np.unique(np.r_[0, np.searchsorted(cuts,np.arange(30000,cuts[-1],30000)),len(start)])
    offsets = np.array([[i,j,k] for i in (0,1) for j in (0,1) for k in (0,1)])
    child_shape = 2*shape
    child_size = .5*size
    pad = .5*np.linalg.norm(child_size) + surface.guard
    full, uncertain = [], []
    for lo, hi in zip(groups[:-1], groups[1:]):
        counts = end[lo:hi]-start[lo:hi]+1
        keys = np.repeat(start[lo:hi],counts)+np.arange(counts.sum())-np.repeat(counts.cumsum()-counts,counts)
        parent = np.array(np.unravel_index(keys,shape[::-1])).T[:,::-1]
        index = (parent[:,None,:]*2+offsets).reshape(-1,3)
        d = surface.distances(origin+(index+.5)*child_size)[0]
        saturated = d-pad >= radius
        for mask, groups in ((saturated,full), ((~saturated) & (d+pad >= radius),uncertain)):
            if mask.any():
                keys = np.ravel_multi_index(index[mask,::-1].T,child_shape[::-1])
                groups.append(x_runs(keys,child_shape[0]))
    return full, uncertain


def exclude_diameter(vertices, faces, axis, lower, upper, diameter, step, max_refinements,
                     recover_path=None, focus_section=None):
    """A disconnected optimistic cell graph certifies a global upper bound."""
    if not (np.isfinite([diameter,step]).all() and diameter > 0 and step > 0 and max_refinements >= 0):
        raise ValueError("Positive finite diameter/step and nonnegative refinement count required")
    if focus_section is not None and (not lower < focus_section < upper or recover_path is not None):
        raise ValueError("A focused exclusion needs an interior section and cannot recover a full route")
    # Cyclic permutation preserves orientation, putting the travel axis last.
    perm = [(axis+1)%3,(axis+2)%3,axis]
    vertices = np.ascontiguousarray(vertices[:,perm])
    surface = Surface(vertices,faces)
    origin, limit = vertices.min(axis=0), vertices.max(axis=0)
    if lower < origin[2]-surface.guard or upper > limit[2]+surface.guard:
        raise ValueError("Both end planes must be within the mesh bounds")
    origin[2], limit[2] = lower, upper
    shape = np.maximum(1,np.ceil((limit-origin)/step).astype(np.int64))
    size = (limit-origin)/shape
    radius = diameter/2
    pad = .5*np.linalg.norm(size)+surface.guard
    full, uncertain = [], []
    for first in range(0,math.prod(shape.tolist()),250000):
        keys = np.arange(first,min(first+250000,math.prod(shape.tolist())),dtype=np.int64)
        index = np.array(np.unravel_index(keys,shape[::-1])).T[:,::-1]
        p = np.ascontiguousarray(origin+(index+.5)*size)
        signed = -igl.signed_distance(p,vertices,faces,igl.SignedDistanceType.SIGNED_DISTANCE_TYPE_PSEUDONORMAL)[0]
        saturated = signed-pad >= radius
        full.append(x_runs(keys[saturated],shape[0]))
        uncertain.append(x_runs(keys[(~saturated) & (signed+pad >= radius)],shape[0]))
    history = []
    for level in range(max_refinements+1):
        full_start, full_end = merged_runs(full,shape[0])
        partial_start, partial_end = merged_runs(uncertain,shape[0])
        start, end = merged_runs(((full_start,full_end),(partial_start,partial_end)),shape[0])
        if len(start):
            keep, n, chain = spanning_runs(start,end,shape,recover_path is not None and level == max_refinements)
        else:
            keep, n, chain = np.zeros(0,dtype=bool), 0, None
        history.append({"max_cell_width_mm":float(size.max()), "eligible_cells":int(np.sum(end-start+1)),
                        "x_runs":len(start), "spanning_groups":n})
        if not n:
            break
        if level < max_refinements:
            full_keep = keep[np.searchsorted(end,full_start)]
            partial_keep = keep[np.searchsorted(end,partial_start)]
            if focus_section is not None and level == 3:
                # A global route lies in the retained full-slab components and
                # must also span every transverse subslab. Keep three complete
                # parent layers around the selected neck; distances still use
                # the uncut mesh. Failure to disconnect this local cover is
                # inconclusive, but its disconnection excludes a global route.
                stride = shape[0]*shape[1]
                center = int((focus_section-origin[2])/size[2])
                lo, hi = max(0,center-1), min(shape[2],center+2)
                full_keep &= (full_start >= lo*stride) & (full_start < hi*stride)
                partial_keep &= (partial_start >= lo*stride) & (partial_start < hi*stride)
                full_start, full_end = full_start-lo*stride, full_end-lo*stride
                partial_start, partial_end = partial_start-lo*stride, partial_end-lo*stride
                shape[2] = hi-lo
                origin[2] += lo*size[2]
                history[-1]["focused_interval_mm"] = [float(origin[2]), float(origin[2]+shape[2]*size[2])]
            carried = split_full_runs(full_start[full_keep],full_end[full_keep],shape)
            full, uncertain = child_runs(surface,partial_start[partial_keep],partial_end[partial_keep],
                                         shape,origin,size,radius)
            full.extend(carried)
            shape, size = 2*shape, size/2
    # Any continuous path meeting both planes includes a subpath inside the slab.
    # Cells touched by such a path form a 26-connected chain including both
    # end layers. The ball itself is constrained by the complete input surface.
    result = {"tested_diameter_mm":diameter, "excluded":not bool(n), "levels":history}
    if chain is not None:
        path = origin+(chain+.5)*size
        entry, exit_point = path[0].copy(), path[-1].copy()
        entry[2], exit_point[2] = lower, upper
        path = np.vstack((entry,path,exit_point))[:,np.argsort(perm)]
        np.savetxt(recover_path,path,fmt="%.17g",delimiter=",",header="x_mm,y_mm,z_mm",comments="")
    return result


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("stl", type=Path)
    parser.add_argument("path", type=Path)
    parser.add_argument("--app-report", type=Path)
    parser.add_argument("--axis", choices="XYZ", default="Z", help="Used without --app-report")
    parser.add_argument("--planes", type=float, nargs=2, default=(2.5,9.5), help="Used without --app-report")
    parser.add_argument("--radius-tolerance", type=float, default=1e-6)
    parser.add_argument("--exclude-diameter","--probe-diameter", type=float, help="Probe the global graph at this diameter (mm)")
    parser.add_argument("--recover-path", type=Path, help="If the probe spans, write its candidate centreline to a separate CSV and verify it")
    parser.add_argument("--coarse-step", type=float, default=.16, help="Maximum width of initial proof cells (mm)")
    parser.add_argument("--refinements", type=int, default=5, help="Maximum number of halvings for --exclude-diameter")
    args = parser.parse_args()
    if args.recover_path is not None:
        if args.exclude_diameter is None:
            parser.error("--recover-path requires --probe-diameter")
        if args.recover_path.resolve() in {p.resolve() for p in (args.path,args.stl,args.app_report) if p is not None}:
            parser.error("--recover-path must be a separate output file")
    points = read_path(args.path)
    vertices, faces, sha = read_stl(args.stl)
    report = json.loads(args.app_report.read_text(encoding="utf-8-sig")) if args.app_report else None
    axis = report["axis"] if report else args.axis
    lower, upper = (report["from_mm"], report["to_mm"]) if report else args.planes
    if report and report["export_sha256"].lower() != sha:
        raise ValueError("Application report refers to a different binary STL")
    surface = Surface(vertices, faces)
    result = verify_path(surface, points, "XYZ".index(axis), lower, upper, args.radius_tolerance)
    result.update(stl_sha256=sha, stl_faces=len(faces), axis=axis, planes_mm=[lower, upper],
                  path_csv_sha256=hashlib.sha256(args.path.read_bytes()).hexdigest())
    if report:
        claimed = float(report["lower_diameter_mm"])
        upper_claim = float(report["upper_diameter_mm"])
        if not (0 < claimed <= upper_claim and math.isfinite(upper_claim)):
            raise ValueError("Invalid application diameter interval")
        if claimed > result["path_diameter_upper_mm"]:
            raise ValueError("Application lower bound exceeds the measured clearance of its path")
        # A tight claim inside the tolerance interval needs a finer run to establish it.
        result["app_lower_certified"] = claimed <= result["path_diameter_lower_mm"]
        result["app_lower_diameter_mm"] = claimed
        center = np.asarray(report["bottleneck_mm"], dtype=float)
        near = np.asarray(report["near_surface_mm"], dtype=float)
        if center.shape != (3,) or near.shape != (3,) or not np.isfinite([center,near]).all():
            raise ValueError("Application markers must be finite XYZ points")
        marker_distance = surface.distances(center[None,:])[0][0]
        marker_surface_error = surface.distances(near[None,:])[0][0]
        ab = np.diff(points,axis=0)
        squared = np.einsum("ij,ij->i",ab,ab)
        t = np.clip(np.einsum("ij,ij->i",center-points[:-1],ab)/np.where(squared>0,squared,1),0,1)
        connection = np.linalg.norm(points[:-1]+t[:,None]*ab-center,axis=1).min()
        if (connection > surface.guard or marker_surface_error > surface.guard or
                abs(np.linalg.norm(near-center)-marker_distance) > 4*surface.guard):
            raise ValueError("Application bottleneck/wall markers are inconsistent with the path or the STL surface")
        result["app_marker_clearance_mm"] = float(marker_distance)
        result["app_marker_path_offset_mm"] = float(connection)
        result["app_surface_marker_offset_mm"] = float(marker_surface_error)
    if args.exclude_diameter is not None:
        proof = exclude_diameter(vertices,faces,"XYZ".index(axis),lower,upper,
                                 args.exclude_diameter,args.coarse_step,args.refinements,args.recover_path)
        result["global_exclusion_check"] = proof
        if proof["excluded"]:
            result["global_diameter_upper_mm"] = args.exclude_diameter
            if result["path_diameter_lower_mm"] > args.exclude_diameter:
                raise ValueError("Witness path and global exclusion contradict each other")
        elif args.recover_path is not None:
            candidate = read_path(args.recover_path)
            result["recovered_path"] = verify_path(surface,candidate,"XYZ".index(axis),lower,upper,args.radius_tolerance)
            result["recovered_path_csv_sha256"] = hashlib.sha256(args.recover_path.read_bytes()).hexdigest()
    print(json.dumps(result,indent=2))
    if args.recover_path is not None and proof["excluded"]:
        raise SystemExit("The requested diameter was excluded; no candidate route was written.")
    if args.exclude_diameter is not None and not proof["excluded"] and args.recover_path is None:
        raise SystemExit("A potentially spanning cell component remains; this resolution cannot exclude the chosen diameter")
    if report and not result["app_lower_certified"]:
        raise SystemExit("App lower bound falls inside the measurement bracket; reduce --radius-tolerance")


if __name__ == "__main__":
    main()
