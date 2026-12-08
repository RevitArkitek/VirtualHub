"""Standalone tests for the export's progress reporting in ingetrazo_vr.py.

No IngeTrazo, no Qt: the module is imported with a stub `tools.base.Tool`, and the progress helpers
are driven directly. The sequence test is the one that matters — it replays what `export()` reports
and asserts the bar a dialog would draw only ever moves forward, finishes at 100%, and never shows
100% while work remains.

Run:  python tools/ingetrazo/test_progress.py
"""
from __future__ import annotations

import importlib.util
import sys
import types
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
PLUGIN = REPO / "plugins" / "ingetrazo" / "ingetrazo_vr.py"

# ---- stub the one IngeTrazo import the plugin makes at module level --------
tools = types.ModuleType("tools")
base = types.ModuleType("tools.base")


class Tool:            # the plugin only inherits from it
    name = ""
    shortcut = None
    description = ""
    uses_snap = False


base.Tool = Tool
sys.modules["tools"] = tools
sys.modules["tools.base"] = base

spec = importlib.util.spec_from_file_location("ingetrazo_vr_progress", PLUGIN)
assert spec and spec.loader, f"cannot load the plugin from {PLUGIN}"
vr = importlib.util.module_from_spec(spec)
spec.loader.exec_module(vr)

passed = failed = 0


def check(label, ok, detail=None):
    global passed, failed
    if ok:
        passed += 1
        print(f"  ok   {label}")
    else:
        failed += 1
        print(f"  FAIL {label}  {detail if detail is not None else ''}")


# ---------------------------------------------------------------------------
# 1. A face with no known end creeps forward and never claims to be finished
# ---------------------------------------------------------------------------
print("1. the unknown-length face walk")
creep = [vr._creep(n) for n in (512, 5_000, 20_000, 200_000, 2_000_000)]
check("creep rises with the count", creep == sorted(creep) and len(set(creep)) == len(creep))
check("creep stays below the end of its band", creep[-1] < 0.95, f"{creep[-1]:.3f}")


# ---------------------------------------------------------------------------
# 2. The throttle lets a changed message through
# ---------------------------------------------------------------------------
print("\n2. throttling")
calls = []
report = vr._Progress(lambda f, t=None: calls.append((f, t)), interval=10.0)
report(0.0, "writing scene.glb (this step cannot report progress)")
report(0.15, "scene.glb written")
check("a new stage paints even inside the throttle window",
      [t for _, t in calls] == ["writing scene.glb (this step cannot report progress)",
                                "scene.glb written"], calls)

seen = []
vr._Progress(lambda f, t=None: seen.append(f), interval=0.0)(0.5, "half")
check("an unthrottled report reaches the bar", seen == [0.5], seen)


# ---------------------------------------------------------------------------
# 3. A UI that throws cannot fail the export
# ---------------------------------------------------------------------------
print("\n3. a broken progress bar")
try:
    vr._Progress(lambda f, t=None: (_ for _ in ()).throw(RuntimeError("ui broke")),
                 interval=0.0)(0.5)
    check("a raising callback is swallowed", True)
except Exception as exc:                      # noqa: BLE001 - the point of the test
    check("a raising callback is swallowed", False, repr(exc))


# ---------------------------------------------------------------------------
# 4. The whole report sequence, in the bands export() actually uses
# ---------------------------------------------------------------------------
print("\n4. the bar across a whole export")
seq = []
p = vr._Progress(lambda f, t=None: seq.append(f))
p(0.0, "writing scene.glb")                                  # the opaque writer
p(0.15, "scene.glb written")
walk = vr._band(p, 0.15, 0.70)                               # collect_faces
for n in (512, 1_024, 5_000, 20_000, 200_000):
    walk(vr._creep(n), f"{n:,} faces read")
walk(1.0, "faces read")
manifest = vr._band(p, 0.70, 0.86)                           # build_manifest
for i in range(0, 3_000, 512):
    manifest(0.4 * i / 3_000, f"faces {i}")
manifest(1.0, "wall runs")
p(0.88, "writing colliders.json")
publish = vr._band(p, 0.90, 1.0)                             # publish_library
for i in range(4):
    publish(i / 4, f"copying file {i}")
p(1.0, "done")

print("       " + " ".join(f"{f * 100:.0f}" for f in seq))
check("the bar never steps backwards", seq == sorted(seq), seq)
check("everything is inside 0..1", all(0.0 <= f <= 1.0 for f in seq), seq)
check("it finishes at 100%", seq[-1] == 1.0, seq[-1])
check("it never reaches 100% while work remains", max(seq[:-1]) < 1.0, max(seq[:-1]))


# ---------------------------------------------------------------------------
# 5. build_manifest reports a real, climbing fraction
# ---------------------------------------------------------------------------
print("\n5. build_manifest over a small scene")


def face(poly, normal):
    return {"poly": poly, "holes": [], "normal": normal, "area": vr._poly_area(poly),
            "cls": "", "layer": "", "opening": False, "interior": False, "tris": None}


faces = [face([(0, 0, 0), (6, 0, 0), (6, 5, 0), (0, 5, 0)], (0, 0, 1)),
         face([(0, 0, 0), (6, 0, 0), (6, 0, 3), (0, 0, 3)], (0, -1, 0)),
         face([(0, 5, 0), (6, 5, 0), (6, 5, 3), (0, 5, 3)], (0, 1, 0))]

reports = []
vr.build_manifest(faces, progress=lambda f, t=None: reports.append((f, t)))
fractions = [f for f, _ in reports]
check("manifest progress climbs", fractions == sorted(fractions), fractions)
check("manifest progress ends at 1.0", fractions and fractions[-1] == 1.0, fractions)

print(f"\n{passed} passed, {failed} failed")
sys.exit(1 if failed else 0)
