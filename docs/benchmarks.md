# Benchmarks

The production brief's targets, measured on synthetic fixtures without Revit. They are
engineering hypotheses: a miss is listed with its reason, never hidden by doing less work.
Inside Revit the API calls add time that these numbers do not include; the local metrics
(`metrics` tool) measure that part on real use.

## How to run

```powershell
$env:REVITFLUX_BENCH = "1"; $env:REVITFLUX_BENCH_OUT = "$env:TEMP\rf-bench.jsonl"
dotnet test src/RevitFlux.Tests/RevitFlux.Tests.csproj -c "Debug R24" --filter "FullyQualifiedName~BenchmarkTests"
```

Without `REVITFLUX_BENCH=1` the five benchmarks are skipped, so CI stays deterministic: the
test run reports them as 5 skipped. Cold is the first run in the process. Warm is p50/p95
(nearest rank) of the next 30 runs, or 60 for the canvas.

## Machine

13th Gen Intel Core i9-13980HX (32 logical CPUs), 64 GB, Windows 11 Enterprise 26200, .NET 8,
Debug build, on battery and power settings as found. Measured 2026-12-17 at 0.3.0 (milestone 6),
with other programs running. Canvas numbers are from four runs; the others from two.

## Results

| Scenario | Target | Cold | Warm p50 | Warm p95 | Met |
|---|---|---|---|---|---|
| Project brief from a 200,000-element index (index built in 280–320 ms) | p95 < 250 ms, < 4 KiB | 25 ms | 7.1 ms | 8–9 ms | yes |
| Background indexing, 50,000 elements at ~20 µs each, 25 ms slices | slices ~25 ms, no overruns | 14–25 ms | 25.0 ms | 25.0 ms, 0 overruns, 42–43 slices | yes |
| Slider drag on a preview branch of 200 tool calls | < 200 ms, zero transactions | 17–22 ms | 2.2–2.7 ms | 4.9–5.8 ms | yes (a preview has no runner: it cannot write) |
| Canvas 200 nodes / 396 wires: select a node | input feedback p95 < 50 ms | 17–46 ms | 14–20 ms | 17–40 ms | yes |
| Canvas: zoom step | frame p95 < 33 ms | 1–13 ms | 0.3–3.6 ms | 0.4–4.7 ms | yes |
| Canvas: rebuild every wire (paste, delete, undo) | p95 < 50 ms | 53–81 ms | 55–60 ms | 78–103 ms | **no** |
| Canvas: open the 200-node graph | none in the brief | 800–840 ms | | | (reported) |
| Drawing package plan, 12 rooms | < 250 ms | 20–27 ms | 0.7–0.9 ms | 0.9–1.8 ms | yes |
| 10 room packages vs one call per step (modelled) | ≥ 70% fewer client round trips | | | 5 calls vs 160 (96.9% fewer), plan reply 1,982 bytes | yes (modelled) |

## Misses and reasons

- **Rebuilding every wire** (78–103 ms p95). `NodeCanvas.RefreshWires` throws away and rebuilds
  two WPF paths per wire. That happens only when the graph's structure changes (paste,
  duplicate, delete, undo, load). Selecting, dragging, hovering and zooming don't rebuild:
  selection restyles the wires, and a drag moves only the touched wires. Next step: reuse the
  existing paths when a wire's ends are unchanged.
- **The 10-room comparison is modelled, not measured.** It counts the steps the plan says
  replace the one-by-one route (per room: one sheet, plus create, crop and place for each of
  the 5 views). Measuring the clicks and rework of an architect needs the host test.

## Found and fixed by measuring

- Selecting one node on a 200-node canvas took **p95 423 ms** (target 50). Every selection
  rebuilt all 396 wires and all 200 rows of the Layers list. Now the wires are only restyled,
  only cards whose state changed are touched, and the layer rows just move their highlight
  when the nodes are unchanged: **p95 17–40 ms**.

## Not measured yet

- The same scenarios on the original revision (a4e9417): the brief, preview, index and
  package code did not exist there, so there is nothing to compare except the canvas.
  Canvas selection before this fix is the only before/after pair above.
- Anything that runs Revit's API: queue wait, regeneration, preview rollback and verification
  inside Revit. The add-in records these per call (`~/.revitflux/metrics`, `metrics` tool) once
  installed.
- 100/150/200% display scaling, touch and pen input on the canvas.
- A model provider's latency is never part of these numbers, nor of the server's metrics.
