# rimworld-seamless-fixes

Lightweight Harmony compatibility and performance fixes for **RimWorld 1.7** when playing with **RimExodus (Seamless World)** alongside **Dubs Bad Hygiene** and/or **Weather Reimagined**.

All patch modules are independent and soft-activated at startup: only Harmony is required, and each module activates automatically if its target mod is present in the active load order.

---

## Problems Solved

### 1. Dubs Bad Hygiene — `IndexOutOfRangeException` Freezes & `Map.uniqueID` Collisions

When running *Dubs Bad Hygiene* (`Dubwise.DubsBadHygiene`) together with *RimExodus Seamless World*, multi-layer map frameworks (e.g. *Interstellar Framework*), or non-default map dimensions:

- **`Map.uniqueID` static cache collisions**: `DubUtils.Hygiene(Map)` and `DubUtils.PipeNet(Map)` cache `MapComponent_Hygiene` / `HygienePipeMapComp` by `map.uniqueID` in `loccachecomp` and `DBHComps`. Snapshot, preview, or pocket maps sharing an ID can return a `250x250` component (`62,500` cells) when querying a larger or distinct active `Map` instance.
- **Out-of-bounds seam lookups during `OnGUI` & ticks**: Hovering or rendering across seamless hexagon borders queries `GridLayer.ValueAt(IntVec3)` with coordinates outside `[0..Size)` of the focused map, throwing unhandled `IndexOutOfRangeException` every `OnGUI` frame and freezing input.

**What the patch does (`DubsBadHygieneSeamlessFix.cs`):**
- Verifies `object.ReferenceEquals(cached.map, map)` on `loccachecomp` and `DBHComps` hits, falling back to `map.GetComponent<T>()` and repairing the dictionary entry on collision.
- Auto-resizes `GridLayer.Grid` (all 9 hygiene grids), `CellBoolDrawer`, `DirtyFlags` (`17x17` sections), and `HygienePipeMapComp.PipeGrid` whenever `map.cellIndices.NumGridCells` changes.
- Guards `ValueAt`, `ValueAtFloat`, `GetCellBool`, `GetCellExtraColor`, `Dirtify`, `AddAt`, `AddAtCapped`, and `SetAt` with branch-minimal unsigned bounds checks.

### 2. Weather Reimagined — `250x250` Square Weather Cutoff Across Seamless Hexagons

When **`Hide weather under roofs`** is enabled in *Weather Reimagined* (`EvilEyeGuy.WeatherReimagined`), `LivingWeather.Freiflaeche.Bauen` builds its cached outdoor weather mesh strictly over `[0..map.Size.x] x [0..map.Size.z]` of `Find.CurrentMap`. On *RimExodus Seamless World*, rain, snow, fog, hazes, auroras, and ground splashes stop abruptly along a sharp `250x250` square border instead of covering neighboring hexagons, and ignore neighbor maps' roof grids in overlapping corner regions.

**What the patch does (`WeatherReimaginedSeamlessFix.cs`):**
- Partitions the active map, all ready neighboring hexagons (`SeamlessTileGraph.PopulateNeighbors`, excluding maps still running `IncrementalMapGenerator`), and outer unloaded margins using an exact **Voronoi half-plane bisector partition** with canonical endpoint ordering (bit-identical seam intersections, zero gaps, and zero double-alpha overlap).
- Preserves *Weather Reimagined*'s native `0.25`-cell eave and tree-crown geometry inside the focused hexagon's Voronoi cell.
- Merges each ready neighbor map's `RoofGrid` into horizontal strips (`IsCellCovered`, respecting *Weather Reimagined*'s **`Also under mountains`** setting) clipped to that neighbor's Voronoi cell with continuous world-space `UV = (x, z)` tiling.
- Keeps steady-state rendering at **zero per-frame allocations and zero per-frame mesh rebuilds**: the cached mesh only invalidates when a neighboring hexagon finishes generating, the focused map changes, or `RoofGrid.SetRoof` mutates a roof (coalesced with a `0.5s` debounce).
- Skips redundant `WetterMod.WetterZeichnen` calls during `MapRenderScope.NeighborActive` to prevent `Freiflaeche` cache thrashing if *RimExodus* native neighbor rendering is toggled on.

### 3. RimExodus 1.7 — Bright `250x250` Rectangular Weather & Night Lighting Seam

In RimWorld 1.7's Waylith renderer, `RimExodus.SeamlessTileRenderer` submits neighbor `SkyTintQuad` (`MatBases.LightOverlay`, native `renderQueue = 3100`) and neighbor `SectionLayer_FogOfWar` (native `renderQueue = 3175`) through `frameworkTerrain` (`BackgroundQueue`, before `renderQueue = 2000`). As a result, any weather overlay or mote rendered at `renderQueue = 3000..3002` (such as *Weather Reimagined*'s `WR_MoteTree` / `WR_MoteGround` rain, snow, and fog) is multiplied by overcast/night sky darkening inside `Find.CurrentMap`'s `[0..250] x [0..250]` square, while remaining undarkened and washed-out bright outside `[0..250] x [0..250]`.

**What the patch does (`RimExodusSkyTintSeamlessFix.cs`):**
- Submits neighbor `AddSkyTintQuad` (`MatBases.LightOverlay`) directly at its native `renderQueue = 3100` (`Graphics.DrawMesh`), matching `Find.CurrentMap`'s `SectionLayer_LightingOverlay` across `[0..Size)` boundaries during storms and at night.
- Submits neighbor `SectionLayer_FogOfWar` at its native `renderQueue = 3175` (after `LightOverlay`), preserving identical unexplored mountain fog colors (including *Fog Color Changer*) across map borders.

---

## Recommended In-Game Settings

- **Weather Reimagined**:
  - Keep **`Hide weather under roofs`** (and **`Also under mountains`**, if desired) **enabled** so roofs and caves stay dry across both active and neighboring hexagons.
  - Disable **`Prepare the map while loading`** to avoid a brief 1-second `Loading Progress` modal when *RimExodus* finishes generating an adjacent hexagon in the background.
- **RimExodus**:
  - Keep **`High-compatibility vanilla neighbor rendering`** **disabled** (default fast composite renderer).

---

## Installation

Clone (or download and extract) directly into your RimWorld `Mods/` folder:

```bash
cd "/path/to/Steam/steamapps/common/RimWorld/Mods"
git clone https://github.com/Ezyrath/rimworld-seamless-fixes.git
```

A prebuilt Release assembly (`1.7/Assemblies/SeamlessFixes.dll`) is included. Enable **RimWorld Seamless Fixes (DBH & Weather Reimagined)** (`ezyrath.seamlessfixes`) in your mod list **after**:

1. `Harmony` (`brrainz.harmony`)
2. `Dubs Bad Hygiene` (`Dubwise.DubsBadHygiene`) — *optional*
3. `RimExodus Framework` / `RimExodus` (`RimExodus.Framework`, `RimExodus.SeamlessWorld`) — *optional*
4. `Weather Reimagined` (`EvilEyeGuy.WeatherReimagined`) — *optional*

---

## Building from Source

Requires the `.NET 8+` SDK (`dotnet`).

When cloned inside `RimWorld/Mods/rimworld-seamless-fixes`, `Source/SeamlessFixes.csproj` automatically locates `RimWorld` and Workshop dependencies (`2009463077` for Harmony, `836308268` for Dubs Bad Hygiene). Common Linux (native & Flatpak Steam) and Windows Steam paths are also auto-detected, or can be overridden explicitly via `RimWorldDir` and `WorkshopDir`:

```bash
dotnet build -c Release Source/SeamlessFixes.csproj
```

Custom path override example:

```bash
dotnet build -c Release Source/SeamlessFixes.csproj \
  -p:RimWorldDir="/path/to/RimWorld" \
  -p:WorkshopDir="/path/to/steamapps/workshop/content/294100"
```

---

## License

Released under the [MIT License](LICENSE).
