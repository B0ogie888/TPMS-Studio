"""Exclude sphere diameters between two full Z sections of a binary STL pore domain."""

import argparse
import json
from pathlib import Path

import igl
import numpy as np
from igl.copyleft import cgal
from scipy.ndimage import label
from scipy.sparse import coo_matrix
from scipy.sparse.csgraph import connected_components

from measure_containment import read_stl
from measure_morph_clearance import Surface


def possible_crossing(surface, xy, widths, z, radius):
    """A tile is impossible only if its entire closed area has clearance below radius."""
    half = widths / 2
    for _ in range(26):
        points = np.column_stack((xy, np.full(len(xy), z)))
        distances = surface.distances(points)[0]
        if np.any(distances >= radius):
            return True
        keep = distances + np.linalg.norm(half) + surface.guard >= radius
        if not np.any(keep):
            return False
        half = half / 2
        offsets = np.array([[-1, -1], [-1, 1], [1, -1], [1, 1]]) * half
        xy = (xy[keep, None, :] + offsets).reshape(-1, 2)
    return True  # Unresolved tiles keep this connection open.


def check_diameter(surface, origin, widths, signed_clearance, cut_heights, diameter):
    radius = diameter / 2
    possible = signed_clearance + np.linalg.norm(widths) / 2 + surface.guard >= radius
    cut_indices = np.floor((cut_heights - origin[2]) / widths[2]).astype(int)
    layers = [0, *cut_indices, possible.shape[2] - 1]
    bottom, top = [], []
    count = 0
    for first, last in zip(layers, layers[1:]):
        # The coarse layer containing a cut belongs to both neighbouring slabs.
        # Face, edge and vertex contacts are allowed, enclosing all continuous routes.
        indices, size = label(possible[:, :, first:last + 1], np.ones((3, 3, 3)))
        for layer, output in ((indices[:, :, 0], bottom), (indices[:, :, -1], top)):
            output.append(np.where(layer, layer + count, 0))
        count += size

    start, end = count + 1, count + 2
    edges = [(start, int(k)) for k in np.unique(bottom[0]) if k]
    edges.extend((int(k), end) for k in np.unique(top[-1]) if k)
    cuts = []
    for i, z in enumerate(cut_heights):
        lower, upper = top[i], bottom[i + 1]
        ids = np.argwhere((lower > 0) & (upper > 0))
        pairs = np.stack((lower[tuple(ids.T)], upper[tuple(ids.T)]), axis=1)
        before = len(edges)
        groups = np.unique(pairs, axis=0)
        for pair in groups:
            cells = ids[np.all(pairs == pair, axis=1)]
            xy = origin[:2] + (cells + .5) * widths[:2]
            if possible_crossing(surface, xy, widths[:2], z, radius):
                edges.append(tuple(pair))
        cuts.append(dict(z_mm=float(z), candidate_links=len(groups), possible_links=len(edges) - before))
    rows, cols = zip(*edges) if edges else ([], [])
    graph = coo_matrix((np.ones(len(edges), dtype=bool), (rows, cols)), shape=(end + 1, end + 1))
    _, components = connected_components(graph, directed=False)
    return dict(diameter_mm=diameter, excluded=bool(components[start] != components[end]), cuts=cuts)


def audit(host_path, material_path, sections, step, cut_heights, diameters):
    host_v, host_f, host_sha = read_stl(host_path)
    material_v, material_f, material_sha = read_stl(material_path)
    vertices, faces, _ = cgal.mesh_boolean(host_v, host_f, material_v, material_f, "difference")
    surface = Surface(vertices, faces)
    origin, maximum = vertices.min(axis=0), vertices.max(axis=0)
    if not origin[2] < sections[0] < sections[1] < maximum[2]:
        raise ValueError("Expected increasing sections inside the host extent")
    origin[2], maximum[2] = sections
    shape = np.ceil((maximum - origin) / step).astype(int)
    widths = (maximum - origin) / shape
    cut_heights = np.array(sorted(set(cut_heights)))
    if np.any((cut_heights <= sections[0]) | (cut_heights >= sections[1])):
        raise ValueError("All transverse cuts must lie between the endpoint sections")
    signed = np.empty(shape)
    # Limit the temporary point arrays. Positive is inside the exact host-minus-material Boolean.
    for first in range(0, shape[0], 32):
        chunk = signed[first:first + 32]
        ids = np.indices(chunk.shape).reshape(3, -1).T + [first, 0, 0]
        points = np.ascontiguousarray(origin + (ids + .5) * widths)
        distances = igl.signed_distance(points, vertices, faces, igl.SignedDistanceType.SIGNED_DISTANCE_TYPE_PSEUDONORMAL)[0]
        chunk[:] = -distances.reshape(chunk.shape)
    checks = [check_diameter(surface, origin, widths, signed, cut_heights, d) for d in diameters]
    return dict(host_sha256=host_sha, material_sha256=material_sha, section_z_mm=sections,
                requested_step_mm=step, actual_step_mm=widths.tolist(), cuts_z_mm=cut_heights.tolist(), checks=checks)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("host", type=Path)
    parser.add_argument("material", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--sections", type=float, nargs=2, required=True)
    parser.add_argument("--step", type=float, required=True)
    parser.add_argument("--cuts", type=float, nargs="+", required=True)
    parser.add_argument("--diameters", type=float, nargs="+", required=True)
    args = parser.parse_args()
    if not np.isfinite([*args.sections, args.step, *args.cuts, *args.diameters]).all() or min(args.step, *args.diameters) <= 0:
        parser.error("Expected finite coordinates and positive step and diameters")
    if args.output.resolve() in {args.host.resolve(), args.material.resolve()}:
        parser.error("The report must be separate from the input STLs")
    report = audit(args.host, args.material, args.sections, args.step, args.cuts, args.diameters)
    args.output.write_text(json.dumps(report, indent=2, allow_nan=False) + "\n", encoding="utf-8")
    for check in report["checks"]:
        print(check["diameter_mm"], "excluded" if check["excluded"] else "inconclusive")


if __name__ == "__main__":
    main()
