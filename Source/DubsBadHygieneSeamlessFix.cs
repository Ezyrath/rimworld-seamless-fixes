using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using DubsBadHygiene;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace SeamlessFixes
{
    /// <summary>
    /// Isolated Dubs Bad Hygiene compatibility module.
    /// Loaded lazily only when DubsBadHygiene.DubUtils is present in the active mod list,
    /// keeping direct zero-overhead native type access when active while avoiding hard DLL errors when absent.
    /// </summary>
    internal static class DubsBadHygieneSeamlessFix
    {
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Install(Harmony harmony)
        {
            harmony.CreateClassProcessor(typeof(Patch_DubUtils_Hygiene)).Patch();
            harmony.CreateClassProcessor(typeof(Patch_DubUtils_PipeNet)).Patch();
            harmony.CreateClassProcessor(typeof(Patch_MapComponent_Hygiene_FinalizeInit)).Patch();
            harmony.CreateClassProcessor(typeof(Patch_GridLayer)).Patch();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnsureGridLayer(GridLayer layer)
        {
            if (layer == null) return;
            Map map = layer.map;
            if (map == null) return;

            int expectedCells = map.cellIndices.NumGridCells;
            if (expectedCells <= 0) return;

            float[] grid = layer.Grid;
            if (grid == null || grid.Length != expectedCells)
            {
                var resized = new float[expectedCells];
                if (grid != null && grid.Length > 0)
                {
                    Array.Copy(grid, resized, Math.Min(grid.Length, expectedCells));
                }
                layer.Grid = resized;

                IntVec3 size = map.Size;
                if (size.x > 0 && size.z > 0)
                {
                    layer.Drawer = new CellBoolDrawer(layer, size.x, size.z, 0.33f);
                }
            }

            IntVec3 mapSize = map.Size;
            if (mapSize.x > 0 && mapSize.z > 0)
            {
                int secX = (mapSize.x + 16) / 17;
                int secZ = (mapSize.z + 16) / 17;
                bool[,] dirty = layer.DirtyFlags;
                if (dirty == null || dirty.GetLength(0) != secX || dirty.GetLength(1) != secZ)
                {
                    layer.DirtyFlags = new bool[secX, secZ];
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnsureAllHygieneGrids(MapComponent_Hygiene comp)
        {
            if (comp == null || comp.map == null) return;
            int expected = comp.map.cellIndices.NumGridCells;
            if (expected <= 0) return;

            // Fast O(1) check on primary grids; only touch all 9 grids if mismatched.
            if (comp.SewageGrid?.Grid != null &&
                comp.SewageGrid.Grid.Length == expected &&
                comp.IrrigationGrid?.Grid != null &&
                comp.IrrigationGrid.Grid.Length == expected &&
                comp.WaterGrid?.Grid != null &&
                comp.WaterGrid.Grid.Length == expected)
            {
                return;
            }

            EnsureGridLayer(comp.WaterGrid);
            EnsureGridLayer(comp.DeepWaterGrid);
            EnsureGridLayer(comp.IceGrid);
            EnsureGridLayer(comp.IceUserGrid);
            EnsureGridLayer(comp.DeepUserGrid);
            EnsureGridLayer(comp.WaterUserGrid);
            EnsureGridLayer(comp.SewageGrid);
            EnsureGridLayer(comp.FertilizerGrid);
            EnsureGridLayer(comp.IrrigationGrid);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal static void EnsurePipeGrid(HygienePipeMapComp comp)
        {
            if (comp == null || comp.map == null) return;
            int expected = comp.map.cellIndices.NumGridCells;
            if (expected <= 0) return;

            int[,] pipeGrid = comp.PipeGrid;
            if (pipeGrid != null && pipeGrid.GetLength(1) == expected) return;

            int rows = pipeGrid != null ? pipeGrid.GetLength(0) : Enum.GetValues(typeof(PipeType)).Length;
            var resized = new int[rows, expected];
            if (pipeGrid != null)
            {
                int copyCols = Math.Min(pipeGrid.GetLength(1), expected);
                for (int r = 0; r < rows; r++)
                {
                    for (int c = 0; c < copyCols; c++)
                    {
                        resized[r, c] = pipeGrid[r, c];
                    }
                }
            }
            comp.PipeGrid = resized;
        }
    }

    /// <summary>
    /// Prevents Map.uniqueID collisions (e.g. RimExodus snapshot/pocket maps or multi-layer generation)
    /// from returning another Map's 250x250 MapComponent_Hygiene when querying a larger or active Map.
    /// </summary>
    [HarmonyPatch(typeof(DubUtils), nameof(DubUtils.Hygiene), new Type[] { typeof(Map) })]
    internal static class Patch_DubUtils_Hygiene
    {
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Prefix(Map map, ref MapComponent_Hygiene __result)
        {
            if (map == null)
            {
                __result = null;
                return false;
            }

            MapComponent_Hygiene cached = MapComponent_Hygiene.loccachecomp;
            if (cached != null && object.ReferenceEquals(cached.map, map))
            {
                DubsBadHygieneSeamlessFix.EnsureAllHygieneGrids(cached);
                __result = cached;
                return false;
            }

            MapComponent_Hygiene resolved = null;
            Dictionary<int, MapComponent_Hygiene> dict = MapComponent_Hygiene.DBHComps;
            if (dict != null && dict.TryGetValue(map.uniqueID, out MapComponent_Hygiene candidate) &&
                candidate != null && object.ReferenceEquals(candidate.map, map))
            {
                resolved = candidate;
            }
            else
            {
                resolved = map.GetComponent<MapComponent_Hygiene>();
                if (resolved != null && dict != null && map.uniqueID >= 0)
                {
                    dict[map.uniqueID] = resolved;
                }
            }

            if (resolved != null)
            {
                DubsBadHygieneSeamlessFix.EnsureAllHygieneGrids(resolved);
                MapComponent_Hygiene.loccachecomp = resolved;
            }

            __result = resolved;
            return false;
        }
    }

    [HarmonyPatch(typeof(DubUtils), nameof(DubUtils.PipeNet), new Type[] { typeof(Map) })]
    internal static class Patch_DubUtils_PipeNet
    {
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Prefix(Map map, ref HygienePipeMapComp __result)
        {
            if (map == null)
            {
                __result = null;
                return false;
            }

            HygienePipeMapComp cached = HygienePipeMapComp.loccachecomp;
            if (cached != null && object.ReferenceEquals(cached.map, map))
            {
                DubsBadHygieneSeamlessFix.EnsurePipeGrid(cached);
                __result = cached;
                return false;
            }

            HygienePipeMapComp resolved = null;
            Dictionary<int, HygienePipeMapComp> dict = HygienePipeMapComp.DBHComps;
            if (dict != null && dict.TryGetValue(map.uniqueID, out HygienePipeMapComp candidate) &&
                candidate != null && object.ReferenceEquals(candidate.map, map))
            {
                resolved = candidate;
            }
            else
            {
                resolved = map.GetComponent<HygienePipeMapComp>();
                if (resolved != null && dict != null && map.uniqueID >= 0)
                {
                    dict[map.uniqueID] = resolved;
                }
            }

            if (resolved != null)
            {
                DubsBadHygieneSeamlessFix.EnsurePipeGrid(resolved);
                HygienePipeMapComp.loccachecomp = resolved;
            }

            __result = resolved;
            return false;
        }
    }

    [HarmonyPatch(typeof(MapComponent_Hygiene), nameof(MapComponent_Hygiene.FinalizeInit))]
    internal static class Patch_MapComponent_Hygiene_FinalizeInit
    {
        [HarmonyPrefix]
        public static void Prefix(MapComponent_Hygiene __instance)
        {
            if (__instance == null) return;
            DubsBadHygieneSeamlessFix.EnsureAllHygieneGrids(__instance);
            if (__instance.map != null && __instance.map.uniqueID >= 0 && MapComponent_Hygiene.DBHComps != null)
            {
                MapComponent_Hygiene.DBHComps[__instance.map.uniqueID] = __instance;
            }
        }
    }

    /// <summary>
    /// Bounds-checked and auto-healing GridLayer accessors so out-of-bounds seam coordinates
    /// or mid-generation resized maps never crash OnGUI or map ticks.
    /// </summary>
    [HarmonyPatch(typeof(GridLayer))]
    internal static class Patch_GridLayer
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryResolveIndex(GridLayer layer, IntVec3 c, out float[] grid, out int index)
        {
            grid = layer.Grid;
            index = -1;
            Map map = layer.map;
            if (map == null) return false;

            IntVec3 size = map.Size;
            if ((uint)c.x >= (uint)size.x || (uint)c.z >= (uint)size.z)
            {
                return false;
            }

            int expected = size.x * size.z;
            if (grid == null || grid.Length != expected)
            {
                DubsBadHygieneSeamlessFix.EnsureGridLayer(layer);
                grid = layer.Grid;
                if (grid == null) return false;
            }

            index = c.z * size.x + c.x;
            return (uint)index < (uint)grid.Length;
        }

        [HarmonyPatch(nameof(GridLayer.ValueAt), new Type[] { typeof(IntVec3) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ValueAt_Cell(GridLayer __instance, IntVec3 c, ref int __result)
        {
            __result = TryResolveIndex(__instance, c, out float[] grid, out int idx) ? (int)grid[idx] : 0;
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.ValueAtFloat), new Type[] { typeof(IntVec3) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ValueAtFloat_Cell(GridLayer __instance, IntVec3 c, ref float __result)
        {
            __result = TryResolveIndex(__instance, c, out float[] grid, out int idx) ? grid[idx] : 0f;
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.ValueAt), new Type[] { typeof(int) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ValueAt_Index(GridLayer __instance, int c, ref int __result)
        {
            float[] grid = __instance.Grid;
            if (grid == null || (__instance.map != null && grid.Length != __instance.map.cellIndices.NumGridCells))
            {
                DubsBadHygieneSeamlessFix.EnsureGridLayer(__instance);
                grid = __instance.Grid;
            }
            __result = (grid != null && (uint)c < (uint)grid.Length) ? (int)grid[c] : 0;
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.ValueAtFloat), new Type[] { typeof(int) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool ValueAtFloat_Index(GridLayer __instance, int c, ref float __result)
        {
            float[] grid = __instance.Grid;
            if (grid == null || (__instance.map != null && grid.Length != __instance.map.cellIndices.NumGridCells))
            {
                DubsBadHygieneSeamlessFix.EnsureGridLayer(__instance);
                grid = __instance.Grid;
            }
            __result = (grid != null && (uint)c < (uint)grid.Length) ? grid[c] : 0f;
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.GetCellBool), new Type[] { typeof(int) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool GetCellBool_Index(GridLayer __instance, int index, ref bool __result)
        {
            float[] grid = __instance.Grid;
            __result = grid != null && (uint)index < (uint)grid.Length && grid[index] > 0f;
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.GetCellExtraColor), new Type[] { typeof(int) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool GetCellExtraColor_Index(GridLayer __instance, int index, ref Color __result)
        {
            float[] grid = __instance.Grid;
            float val = (grid != null && (uint)index < (uint)grid.Length) ? grid[index] : 0f;
            float t = GenMath.LerpDoubleClamped(0f, __instance.GridLimit, 0f, 1f, val);
            __result = Color.Lerp(__instance.GridColourClear, __instance.GridColour, t);
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.Dirtify), new Type[] { typeof(IntVec3) })]
        [HarmonyPrefix]
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public static bool Dirtify_Safe(GridLayer __instance, IntVec3 c)
        {
            Map map = __instance?.map;
            if (map?.mapDrawer == null) return false;
            IntVec3 size = map.Size;
            if ((uint)c.x >= (uint)size.x || (uint)c.z >= (uint)size.z) return false;

            DubsBadHygieneSeamlessFix.EnsureGridLayer(__instance);
            bool[,] flags = __instance.DirtyFlags;
            if (flags == null) return false;

            int secX = c.x / 17;
            int secZ = c.z / 17;
            if ((uint)secX < (uint)flags.GetLength(0) && (uint)secZ < (uint)flags.GetLength(1))
            {
                flags[secX, secZ] = true;
            }
            return false;
        }

        [HarmonyPatch(nameof(GridLayer.AddAt))]
        [HarmonyPrefix]
        public static bool AddAt_Guard(GridLayer __instance, IntVec3 c)
        {
            return TryResolveIndex(__instance, c, out _, out _);
        }

        [HarmonyPatch(nameof(GridLayer.AddAtCapped))]
        [HarmonyPrefix]
        public static bool AddAtCapped_Guard(GridLayer __instance, IntVec3 c)
        {
            return TryResolveIndex(__instance, c, out _, out _);
        }

        [HarmonyPatch(nameof(GridLayer.SetAt))]
        [HarmonyPrefix]
        public static bool SetAt_Guard(GridLayer __instance, IntVec3 c)
        {
            return TryResolveIndex(__instance, c, out _, out _);
        }
    }
}
