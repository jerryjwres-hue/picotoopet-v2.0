"""CPU-only: the shipped flux-tools/scripts directory must import standalone.

The Windows app copies the CPU preparation/collection scripts into a flat
``flux-tools/scripts`` folder and runs them with ``python -B -E -s``. There is
no ``scripts`` package on ``sys.path`` there, so any ``from scripts.x import``
fails only AFTER the GPU runner finished (the collector is imported lazily),
leaving the draft marker behind. Never runs a GPU, Comfy or the Windows app.
"""

from __future__ import annotations

import re
import shutil
import subprocess
import sys
import tempfile
import unittest
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
CSPROJ = ROOT / "windows/desktop/src/PicotooPet.Desktop/PicotooPet.Desktop.csproj"


def _shipped_flux_scripts() -> list[Path]:
    text = CSPROJ.read_text(encoding="utf-8")
    for include in re.findall(r'<Content Include="([^"]+)">\s*<Link>flux-tools\\scripts\\', text):
        names = [item.replace("\\", "/").rsplit("/", 1)[-1] for item in include.split(";")]
        return [ROOT / "scripts" / name for name in names]
    raise AssertionError("flux-tools/scripts Content item not found in csproj")


def _probe(body: str, decoy: bool) -> str:
    """Optionally append a directory holding an empty ``scripts`` folder.

    On Windows a Python install's ``Scripts`` folder is on ``sys.path``'s
    parent chain and resolves as a namespace package (case-insensitive file
    system), so ``import scripts`` succeeds while ``scripts.<module>`` fails.
    """
    if not decoy:
        return body
    setup = ("import os, sys, tempfile\n"
             "_decoy = tempfile.mkdtemp()\n"
             "os.mkdir(os.path.join(_decoy, 'scripts'))\n"
             "sys.path.append(_decoy)\n")
    return setup + body


class ShippedFluxToolsLayoutTests(unittest.TestCase):
    def test_every_shipped_module_imports_from_flat_directory(self) -> None:
        files = _shipped_flux_scripts()
        self.assertIn("comfy_png_embedded_evidence.py", [f.name for f in files])
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "flux-tools" / "scripts"
            target.mkdir(parents=True)
            for source in files:
                shutil.copy2(source, target / source.name)
            for source in files:
                module = source.stem
                for decoy in (False, True):
                    result = subprocess.run(
                        [sys.executable, "-B", "-E", "-s", "-c", _probe(f"import {module}", decoy)],
                        cwd=target, capture_output=True, text=True, timeout=120, check=False,
                    )
                    self.assertEqual(result.returncode, 0,
                                     f"{module} decoy={decoy}: {result.stderr[-800:]}")

    def test_collector_lazy_png_evidence_import_resolves_in_flat_directory(self) -> None:
        files = _shipped_flux_scripts()
        with tempfile.TemporaryDirectory() as temporary:
            target = Path(temporary) / "flux-tools" / "scripts"
            target.mkdir(parents=True)
            for source in files:
                shutil.copy2(source, target / source.name)
            probe = ("import collect_local_keyframe_outputs\n"
                     "from comfy_png_embedded_evidence import recover_embedded_png\n"
                     "print(recover_embedded_png.__module__)\n")
            for decoy in (False, True):
                result = subprocess.run(
                    [sys.executable, "-B", "-E", "-s", "-c", _probe(probe, decoy)],
                    cwd=target, capture_output=True, text=True, timeout=120, check=False,
                )
                self.assertEqual(result.returncode, 0, f"decoy={decoy}: {result.stderr[-800:]}")
                self.assertEqual(result.stdout.strip(), "comfy_png_embedded_evidence")


if __name__ == "__main__":
    unittest.main()
