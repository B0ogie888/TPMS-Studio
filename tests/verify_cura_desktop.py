"""Exercise an isolated Cura Desktop installation through its real Arcus backend.

The same file is loaded as a plugin only inside a private temporary Cura profile.
"""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import tempfile
import traceback


def getMetaData():
    return {}


def register(app):
    from PyQt6.QtCore import QTimer
    from UM.Backend.Backend import BackendState
    from UM.Extension import Extension

    dest = Path(os.environ["TPMS_SMOKE_OUTPUT"])
    model = Path(os.environ["TPMS_SMOKE_MODEL"])

    class DesktopCheck(Extension):
        def __init__(self):
            super().__init__()
            self.slicing = False
            self.finished = False
            app.initializationFinished.connect(lambda: app.callLater(self.configure))

        def configure(self):
            try:
                manager = app.getMachineManager()
                if not manager.addMachine("creality_ender3"):
                    raise RuntimeError("Factory Ender-3 definition missing")
                manager.setVariantByName("0", "0.4mm Nozzle")
                manager.setMaterialById("0", "generic_pla_175")
                manager.setQualityGroupByQualityType("standard")
                app.getPreferences().setValue("general/auto_slice", False)
                app.fileCompleted.connect(self.loaded)
                app.getBackend().backendConnected.connect(self.capture_process)
                app.getBackend().backendStateChange.connect(self.state_changed)
                QTimer.singleShot(240000, lambda: self.fail("Cura did not complete the requested slice"))
            except Exception:
                self.fail(traceback.format_exc())

        def fail(self, text):
            if not self.finished:
                self.finished = True
                (dest / "error.txt").write_text(text, encoding="utf-8")
                try:
                    (dest / "backend.log").write_bytes(b"".join(app.getBackend().getLog()))
                finally:
                    app.exit()

        def loaded(self, filename):
            if Path(filename).resolve() == model:
                QTimer.singleShot(1000, self.slice)

        def slice(self):
            try:
                self.slicing = True
                app.getBackend().forceSlice()
            except Exception:
                self.fail(traceback.format_exc())

        def capture_process(self, *args):
            proc = app.getBackend()._process
            if proc is not None:
                self.engine_command = list(proc.args)
                self.engine_pid = proc.pid

        def state_changed(self, state):
            self.capture_process()
            if not self.slicing or self.finished:
                return
            if state == BackendState.Done:
                # The Done signal is emitted just before the final G-code metadata substitution.
                QTimer.singleShot(350, self.capture)
            elif state == BackendState.Error:
                self.fail("Cura Desktop reported BackendState.Error")

        def capture(self):
            if self.finished:
                return
            try:
                backend = app.getBackend()
                scene = app.getController().getScene()
                code = "".join(scene.gcode_dict[0])
                if ";LAYER:" not in code:
                    raise ValueError("No G-code layers from the desktop engine")
                (dest / "model.gcode").write_text(code, encoding="ascii", errors="replace")
                command = [str(part) for part in self.engine_command]
                (dest / "backend.log").write_bytes(b"".join(backend.getLog()))
                (dest / "desktop.json").write_text(json.dumps(dict(
                    model=str(model), engine_command=command, engine_pid=self.engine_pid,
                    printer=app.getGlobalContainerStack().getBottom().getId(),
                    quality=app.getGlobalContainerStack().quality.getMetaDataEntry("quality_type"),
                    preference=app.getPreferences().getValue("backend/location"),
                ), indent=2), encoding="utf-8")
                self.finished = True
                app.exit()
            except Exception:
                self.fail(traceback.format_exc())

    return {"extension": DesktopCheck()}


def file_hash(path):
    return hashlib.sha256(path.read_bytes()).hexdigest() if path.exists() else None


def main():
    # The plugin also imports this module inside Cura, where test helpers are absent.
    from cura_gcode import deposition_by_layer

    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--launcher", required=True, type=Path)
    parser.add_argument("--cura", type=Path, default=Path("C:/Program Files/UltiMaker Cura 5.11.0"))
    parser.add_argument("--model", required=True, type=Path)
    parser.add_argument("--out", required=True, type=Path)
    parser.add_argument("--expected-version", default="5.11.0-tpms.1")
    parser.add_argument("--offscreen", action="store_true", help="Use the private headless profile on a Windows runner without a display")
    opts = parser.parse_args()
    out = opts.out.resolve()
    out.mkdir(parents=True, exist_ok=False)
    launcher = opts.launcher.resolve(strict=True)
    engine = (launcher.parent / "engine/CuraEngine.exe").resolve(strict=True)
    real_prefs = Path(os.environ["APPDATA"]) / "cura/5.11/cura.cfg"
    original = file_hash(real_prefs)
    with tempfile.TemporaryDirectory(prefix="tpms-cura-desktop-", ignore_cleanup_errors=True) as base:
        private = Path(base) / "TPMS Studio/Cura Desktop 5.11/config/cura/5.11"
        plugin = private / "plugins/TpmsDesktopCheck"
        plugin.mkdir(parents=True)
        shutil.copyfile(__file__, plugin / "__init__.py")
        metadata = dict(name="TPMS desktop integration check", author="TPMS Studio",
                        description="Slice one real model using an isolated Desktop profile.", api=8, version="1.0.0")
        (plugin / "plugin.json").write_text(json.dumps(metadata), encoding="utf-8")
        env = dict(os.environ, TPMS_CURA_INSTALL=str(opts.cura.resolve()), TPMS_CURA_PROFILE_BASE=base,
                   TPMS_SMOKE_OUTPUT=str(out), TPMS_SMOKE_MODEL=str(opts.model.resolve(strict=True)))
        if opts.offscreen:
            # Cura's normal GL autodetection creates a QWindow even with --headless.
            # In an offscreen session there is no viewport. Select Cura's published
            # force_modern setting so the unused preflight does not require a display.
            (private / "cura.cfg").write_text("[view]\nopengl_version_detect = force_modern\n", encoding="utf-8")
            env.update(QT_QPA_PLATFORM="offscreen", QT_QUICK_BACKEND="software", QT_OPENGL="software")
        # The real desktop command line opens an STL with spaces in the path.
        try:
            with (out / "launcher.log").open("wb") as launcher_log, subprocess.Popen(
                [str(launcher), "--headless", env["TPMS_SMOKE_MODEL"]], env=env,
                stdout=launcher_log, stderr=subprocess.STDOUT
            ) as proc:
                try:
                    exit_code = proc.wait(timeout=360)
                except subprocess.TimeoutExpired:
                    # The launcher waits for Desktop, which owns the Arcus backend.
                    # Stop only this test's process tree so all three release their logs.
                    subprocess.run(["taskkill.exe", "/PID", str(proc.pid), "/T", "/F"],
                                   stdout=launcher_log, stderr=subprocess.STDOUT, check=False)
                    (out / "error.txt").write_text("Cura Desktop timed out after 360 seconds", encoding="utf-8")
                    raise
        finally:
            # The Windows distribution redirects early Python output one directory
            # above the versioned profile, before the FileLogger plugin can start.
            for log in (private / "cura.log", private.parent / "stdout.log", private.parent / "stderr.log"):
                if log.is_file():
                    shutil.copyfile(log, out / log.name)
        (out / "process.json").write_text(json.dumps({"exit_code": exit_code, "hex_code": f"0x{exit_code & 0xffffffff:08X}",
                                                       "headless": True, "offscreen": opts.offscreen}), encoding="utf-8")
        if exit_code or (out / "error.txt").exists() or not (out / "desktop.json").exists():
            error = out / "error.txt"
            detail = error.read_text(encoding="utf-8") if error.exists() else "no completed Desktop report"
            raise RuntimeError(f"Cura exited with {exit_code} (0x{exit_code & 0xffffffff:08X}): {detail}; see {out}")
    if file_hash(real_prefs) != original:
        raise RuntimeError("User Cura preferences changed during the test")
    report = json.loads((out / "desktop.json").read_text(encoding="utf-8"))
    cmd = report["engine_command"]
    if Path(cmd[0]).resolve() != engine or Path(report["preference"]).resolve() != engine or cmd[1] != "connect":
        raise ValueError("Unexpected engine actually launched: " + repr(cmd))
    version, counts, expected, z = deposition_by_layer(out / "model.gcode")
    if not counts or expected != len(counts) or list(counts) != list(range(expected)) or not all(counts.values()):
        raise ValueError("Missing model extrusion on one or more G-code layers")
    if len(z) != expected:
        raise ValueError("Missing model extrusion Z coordinate")
    if version != "Cura_SteamEngine " + opts.expected_version:
        raise ValueError("Unexpected engine version in desktop G-code")
    log = (out / "backend.log").read_text(encoding="utf-8", errors="replace")
    if not log.strip():
        raise ValueError("The actual Cura backend log is empty")
    errors = [ln for ln in log.splitlines() if re.search(r"\[(?:warn(?:ing)?|error|critical|fatal)\]|reversing even", ln, re.I)]
    report.update(layers=expected, model_layer_z_mm=z, model_extrusion_moves=sum(counts.values()),
                  minimum_model_moves_per_layer=min(counts.values()), engine_version=opts.expected_version,
                  model_sha256=file_hash(opts.model),
                  engine_sha256=file_hash(engine), real_preferences_unchanged=True,
                  diagnostics=errors)
    (out / "desktop.json").write_text(json.dumps(report, indent=2), encoding="utf-8")
    print(json.dumps(report, ensure_ascii=True))
    if errors:
        raise SystemExit(1)


if __name__ == "__main__":
    main()
