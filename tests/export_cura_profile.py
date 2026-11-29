"""Export a factory 0.4 mm nozzle PLA profile from Cura Desktop 5.11 on Windows.

    python tests/export_cura_profile.py --cura "C:/Program Files/UltiMaker Cura 5.11.0" \
        --printer ender3 --out results/ender3-profile

Pass the resulting directory to verify_cura_sleeves.py --profile-dir. The headless
application uses private, temporary configuration and its own settings resolver.
"""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile
import traceback


PROFILES = {
    "ender3": ("creality_ender3", "0.4mm Nozzle", "generic_pla_175", "standard"),
    "ultimaker2plus-connect": ("ultimaker2_plus_connect", "0.4 mm", "generic_pla", "draft"),
}
QUALITY_IDS = {"ender3": ("standard", "adaptive", "super", "low"), "ultimaker2plus-connect": ("draft",)}


def getMetaData():
    """Cura plugin entry point."""
    return {}


def register(app):
    """Runs inside the isolated headless Cura process."""
    from PyQt6.QtCore import QTimer
    from UM.Extension import Extension
    from UM.Scene.SceneNode import SceneNode
    import pyArcus

    machine, nozzle, material, _ = PROFILES[os.environ["TPMS_QA_PRINTER"]]
    quality = os.environ["TPMS_QA_QUALITY"]
    scratch = Path(os.environ["TPMS_QA_SCRATCH"])

    class ProfileExport(Extension):
        def __init__(self):
            super().__init__()
            app.initializationFinished.connect(lambda: app.callLater(self.configure))

        def fail(self):
            (scratch / "error.txt").write_text(traceback.format_exc(), encoding="utf-8")
            app.exit()

        def configure(self):
            try:
                manager = app.getMachineManager()
                if not manager.addMachine(machine):
                    raise ValueError(f"Missing factory printer {machine}")
                manager.setVariantByName("0", nozzle)
                manager.setMaterialById("0", material)
                manager.setQualityGroupByQualityType(quality)
                # MachineManager propagates its stack changes on the event loop.
                QTimer.singleShot(1000, self.capture)
            except Exception:
                self.fail()

        def capture(self):
            try:
                from CuraEngineBackend.StartSliceJob import StartSliceJob
                global_stack = app.getGlobalContainerStack()
                extruder, = app.getExtruderManager().getActiveExtruderStacks()
                if (global_stack.getBottom().getId() != machine or extruder.variant.getName() != nozzle or
                        extruder.material.getMetaDataEntry("base_file") != material or
                        global_stack.quality.getMetaDataEntry("quality_type") != quality):
                    raise ValueError("The requested factory stack was not selected")
                # A selectable object tells Cura this single extruder is used.
                root = app.getController().getScene().getRoot()
                node = SceneNode(root)
                node.setSelectable(True)
                socket = pyArcus.Socket()
                if not socket.registerAllMessageTypes(os.fsencode(Path(os.environ["TPMS_QA_CURA_PROTO"]).as_posix())):
                    raise ValueError("Cura.proto could not be loaded")
                message = socket.createMessage("cura.proto.Slice")
                job = StartSliceJob(message)
                job._buildGlobalSettingsMessage(global_stack)
                job._buildExtruderMessage(extruder)
                for name, settings in (
                    ("global", message.getMessage("global_settings")),
                    ("extruder", message.getRepeatedMessage("extruders", 0).getMessage("settings")),
                ):
                    values = {}
                    for index in range(settings.repeatedMessageCount("settings")):
                        item = settings.getRepeatedMessage("settings", index)
                        values[item.name] = {"default_value": item.value.decode("utf-8")}
                    definition = {"name": name, "version": 2, "settings": values}
                    (scratch / (name + ".def.json")).write_text(
                        json.dumps(definition, indent=2, sort_keys=True) + "\n", encoding="utf-8")
                containers = {name: [c.getId() for c in stack.getContainers()] for name, stack in
                              (("global", global_stack), ("extruder", extruder))}
                (scratch / "containers.json").write_text(json.dumps(containers, indent=2) + "\n", encoding="utf-8")
                app.exit()
            except Exception:
                self.fail()

    return {"extension": ProfileExport()}


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cura", type=Path, required=True, help="Cura Desktop 5.11 installation directory")
    parser.add_argument("--printer", choices=PROFILES, required=True)
    parser.add_argument("--quality", help="Factory quality ID (Ender-3: standard, adaptive, super, low; 2+ Connect: draft)")
    parser.add_argument("--out", type=Path, required=True)
    args = parser.parse_args()
    quality = args.quality or PROFILES[args.printer][3]
    if quality not in QUALITY_IDS[args.printer]:
        parser.error(f"Unsupported factory quality for {args.printer}: {quality}")
    cura = args.cura.resolve()
    # Cura's separate native crash reporter can briefly hold its private lock file after exit.
    with tempfile.TemporaryDirectory(prefix="tpms-cura-profile-", ignore_cleanup_errors=True) as folder:
        scratch = Path(folder)
        config, cache = scratch / "config", scratch / "cache"
        plugin = config / "cura/5.11/plugins/TpmsProfileExport"
        plugin.mkdir(parents=True)
        cache.mkdir()
        shutil.copyfile(__file__, plugin / "__init__.py")
        metadata = dict(name="TPMS profile export", author="TPMS Studio", version="1.0.0", api=8,
                        description="Capture a single CuraEngine settings message for regression checks.")
        (plugin / "plugin.json").write_text(json.dumps(metadata), encoding="utf-8")
        env = dict(os.environ, APPDATA=str(config), LOCALAPPDATA=str(cache), TPMS_QA_SCRATCH=folder,
                   TPMS_QA_PRINTER=args.printer, TPMS_QA_QUALITY=quality,
                   TPMS_QA_CURA_PROTO=str(cura / "share/cura/plugins/CuraEngineBackend/Cura.proto"))
        info = subprocess.STARTUPINFO()
        info.dwFlags |= subprocess.STARTF_USESHOWWINDOW
        result = subprocess.run([str(cura / "UltiMaker-Cura.exe"), "--headless"], env=env,
                                startupinfo=info, timeout=150, check=False)
        if (scratch / "error.txt").is_file():
            raise RuntimeError((scratch / "error.txt").read_text(encoding="utf-8"))
        if result.returncode or not (scratch / "containers.json").is_file():
            raise RuntimeError(f"Cura profile capture failed (exit code {result.returncode})")
        args.out.mkdir(parents=True, exist_ok=True)
        for filename in ("global.def.json", "extruder.def.json", "containers.json"):
            shutil.copyfile(scratch / filename, args.out / filename)
    print(args.out.resolve())


if __name__ == "__main__":
    main()
