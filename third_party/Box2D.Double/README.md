# Box2D.NetStandard Double-Precision Source Fork

[简体中文](README.zh-CN.md)

This directory holds the buildable source of the rigid-body physics dependency for Noita World Lite. Upstream is based on the `netstandard2.1` assembly of `Box2D.NetStandard/2.4.7-alpha`; its MIT copyright notice and full license text live in [LICENSE.Box2D.txt](LICENSE.Box2D.txt). Project modifications are licensed under **GPL-3.0-only**.

The SHA-256 manifest of all tracked source files and upstream baselines is stored in [source-manifest.json](source-manifest.json) (upstream NuGet assembly SHA-256 `94f1903594b0ba12084b582b9ea66c5f0f1da4b7d232cd31b2554d2abd29628f`; earlier single-precision patched baseline `00aa8f85edee65b102f490ea42beba93dab5878fe26c56b1722fd1a06cc5c81d`).

## Technical Highlights

- **Double-precision physics core**: Rigid-body solving uses `double` vectors, matrices, and scalars while preserving revolute joint sign fixes, `max(low, min(value, high))` clamping for negative max torque, per-point contact solving with two-point manifolds, and mass distribution around the polygon vertex average. `FloatCompatibility.cs` preserves `float` readback compatibility for the host while the core operates through `*Precise` APIs; coordinate scaling, material density, and joint bridging live in `NoitaWorldLite/Core/Physics`.
- **Low-allocation island, manifold, and TOI solver paths**: `WorldManifold`, contact position/velocity constraints, and distance simplex vertices/indices use zero-allocation inline/struct layouts; `Contact` reuses transient manifolds across pool cycles with conservative bounding-overlap rejection; `SolveTOI` uses an indexed min-heap, cached per-body sweep/inverse-rotation transforms, conservative swept-AABB pre-rejection, a single-mover scalar position loop, and native 512-iteration / 512-failed-evaluation bounds with per-body TOI tracking (`LastToiIteration` / `LastToiCount`), alongside exact `2°/s` (`2π/180`) `AngularSleepTolerance` (reusing normal and TOI islands, TOI capacity `64/32`, `6/2` solver iterations).
- **Broadphase dynamic pruning, contact indexing & stack clipping**: Broadphase tracks per-subtree dynamic occupancy to skip static-static pair queries and looks up existing contacts by fixture and child-shape index while preserving original linked-list traversal for solving and listener callbacks; polygon-polygon and edge-polygon contact clipping reuse two stack-allocated vertex buffers without altering manifold points, contact IDs, or solver inputs.

## Reproducible Build & Verification

`global.json` pins .NET SDK `8.0.428` with deterministic compilation, path mapping, and LF line endings. From the repository root, run [build_box2d.py](../../tools/build_box2d.py):

```powershell
# Verify source manifest hashes, rebuild, and check the distributed Box2D.NetStandard.dll
python -I tools/build_box2d.py --check
```

Omitting `--check` updates `NoitaWorldLite/lib/Box2D.NetStandard.dll` in place, or pass `--out` to write to a separate path for comparison. The deterministic SHA-256 of the distributed DLL is `3928e58c762c8644fdecdd101f9ebcae7603f4649f3dbf070ec07be541e06815`.
