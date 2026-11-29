"""Measure material outside a source solid using two closed, outward-oriented binary STLs in mm."""

import argparse
import hashlib
import json
import math
from pathlib import Path
import struct

import numpy as np
from igl.copyleft import cgal


def read_stl(path):
    data = path.read_bytes()
    if len(data) < 84:
        raise ValueError(f"{path}: incomplete binary STL header")
    count, = struct.unpack_from("<I", data, 80)
    if count == 0 or len(data) != 84 + 50 * count:
        raise ValueError(f"{path}: expected a nonempty binary STL")
    facet = np.dtype([("normal", "<f4", 3), ("points", "<f4", (3, 3)), ("attribute", "<u2")])
    corners = np.frombuffer(data, dtype=facet, offset=84)["points"].reshape(-1, 3)
    if not np.isfinite(corners).all():
        raise ValueError(f"{path}: non-finite coordinates")
    points, indices = np.unique(corners, axis=0, return_inverse=True)
    return points.astype(np.float64), indices.reshape(-1, 3).astype(np.int64), hashlib.sha256(data).hexdigest()


def volume(points, faces):
    if len(faces) == 0:
        return 0.0
    triangles = points[faces] - points[faces[0, 0]]
    cross = np.cross(triangles[:, 1], triangles[:, 2])
    return math.fsum(np.einsum("ij,ij->i", triangles[:, 0], cross)) / 6


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("source", type=Path)
    parser.add_argument("export", type=Path)
    args = parser.parse_args()
    source, source_faces, source_hash = read_stl(args.source)
    child, child_faces, child_hash = read_stl(args.export)
    source_volume = volume(source, source_faces)
    child_volume = volume(child, child_faces)
    if min(source_volume, child_volume) <= 0:
        raise ValueError("Expected positive oriented material volumes in both STL files")
    points, faces, _ = cgal.mesh_boolean(child, child_faces, source, source_faces, "difference")
    outside = volume(points, faces)
    print(json.dumps({
        "source_sha256": source_hash, "export_sha256": child_hash,
        "source_triangles": len(source_faces), "export_triangles": len(child_faces),
        "source_mm3": source_volume, "export_mm3": child_volume,
        "difference_empty": len(faces) == 0, "difference_triangles": len(faces),
        "outside_mm3": outside, "outside_percent": 100 * outside / child_volume,
    }, indent=2))


if __name__ == "__main__":
    main()
