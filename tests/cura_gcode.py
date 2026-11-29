"""Measure model deposition in Cura G-code using only the Python standard library."""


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
