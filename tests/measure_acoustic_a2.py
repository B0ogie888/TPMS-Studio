"""Compare absorption of the four A2 panels in Chen & Ren's Zenodo dataset v2.0."""

import argparse
import csv
import io
import json
import math
from pathlib import Path
from statistics import mean
from zipfile import ZipFile


CORES = ("0", "P", "G", "D")


def compare(read_bytes):
    def read_csv(name):
        return list(csv.DictReader(io.StringIO(read_bytes(name).decode("utf-8-sig"))))

    plates = [row for row in read_csv("metadata_facesheets.csv") if row["facesheet_id"] == "A2"]
    dimensions = {"specimen_diameter_mm": 100, "n_apertures": 9,
                  "small_aperture_measured_mm": 2.5, "large_aperture_measured_mm": 3.5,
                  "small_section_thickness_mm": 1, "large_section_thickness_mm": 1,
                  "aperture_pitch_mm": 20, "cavity_depth_mm": 20}
    if len(plates) != 1 or any(float(plates[0][key]) != value for key, value in dimensions.items()):
        raise ValueError("Expected face-sheet A2 from the v2.0 dataset")

    expected_ids = {"A2-" + code for code in CORES}
    panels = [row for row in read_csv("metadata_samples.csv") if row["facesheet_id"] == "A2"]
    if len(panels) != 4 or {row["sample_id"] for row in panels} != expected_ids:
        raise ValueError("Expected the empty cavity and three TPMS cores with face-sheet A2")
    for row in panels:
        if row["sample_id"] != "A2-" + row["core_type"] or int(row["n_replicates"]) != 3:
            raise ValueError("Unexpected core or acquisition count for " + row["sample_id"])

    results = {}
    for code in CORES:
        sample_id = "A2-" + code
        data = read_csv("data/mean/" + sample_id + ".csv")
        frequencies = [float(row["frequency_Hz"]) for row in data]
        if frequencies != list(range(50, 1601, 2)):
            raise ValueError(sample_id + ": expected 50 through 1600 Hz in increasing 2 Hz steps")
        alpha = {int(f): float(row["alpha"]) for f, row in zip(frequencies, data)}
        if not all(math.isfinite(value) for value in alpha.values()):
            raise ValueError(sample_id + ": non-finite absorption coefficient")
        peak = max(range(340, 1601, 2), key=alpha.get)
        results[sample_id] = {
            "alpha_at_592_hz": alpha[592],
            "peak_frequency_hz_in_340_to_1600_hz": peak,
            "alpha_at_peak": alpha[peak],
            "mean_alpha_500_to_800_hz": mean(alpha[f] for f in range(500, 801, 2)),
        }
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("dataset", type=Path, help="Original ZIP or extracted directory containing metadata_facesheets.csv")
    path = parser.parse_args().dataset
    if path.is_dir():
        results = compare(lambda name: (path / name).read_bytes())
    else:
        with ZipFile(path) as archive:
            results = compare(archive.read)
    print(json.dumps(results, indent=2, allow_nan=False))


if __name__ == "__main__":
    main()
