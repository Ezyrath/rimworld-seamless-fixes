using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using Verse;

namespace SeamlessFixes
{
    /// <summary>
    /// Extends Weather Reimagined's cached outdoor/roofed weather meshes (LivingWeather.Freiflaeche)
    /// across RimExodus seamless neighboring hexagons using an exact Voronoi half-plane partition,
    /// preserving per-map roof and mountain cutouts with zero square borders and zero per-frame mesh rebuilds.
    /// </summary>
    public static class WeatherReimaginedSeamlessFix
    {
        private struct HalfPlane
        {
            public Vector2 Mid;
            public Vector2 Normal;
            public float Sign; // +1f: keep EvalRaw <= 0; -1f: keep EvalRaw >= 0

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public float EvalRaw(Vector2 p)
            {
                return (p.x - Mid.x) * Normal.x + (p.y - Mid.y) * Normal.y;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public bool IsInside(float raw)
            {
                return raw * Sign <= 0f;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            public Vector2 Intersect(Vector2 p0, float raw0, Vector2 p1, float raw1)
            {
                Vector2 neg, pos;
                float rNeg, rPos;
                if (raw0 <= raw1)
                {
                    neg = p0; rNeg = raw0;
                    pos = p1; rPos = raw1;
                }
                else
                {
                    neg = p1; rNeg = raw1;
                    pos = p0; rPos = raw0;
                }

                float denom = rPos - rNeg;
                if (denom <= 1e-12f) return neg;
                float t = (-rNeg) / denom;
                if (t <= 0f) return neg;
                if (t >= 1f) return pos;
                return new Vector2(neg.x + (pos.x - neg.x) * t, neg.y + (pos.y - neg.y) * t);
            }
        }

        private struct SiteInfo
        {
            public Map Map;
            public int OffsetX;
            public int OffsetZ;
            public int SizeX;
            public int SizeZ;
            public Vector2 Center;
            public float VMinX;
            public float VMinZ;
            public float VMaxX;
            public float VMaxZ;
            public int PlaneStart;
            public int PlaneCount;
            public bool HasCell;
        }

        // Direct references to LivingWeather.Freiflaeche static readonly collections
        private static List<Vector3> wrVerts;
        private static List<Vector2> wrUvs;
        private static List<int> wrTris;
        private static Action wrFrischClearAction;
        private static FieldInfo wrBergeField;

        // Optional RimExodus reflection hooks
        private static bool rimExodusAvailable;
        private static MethodInfo populateNeighborsMethod;
        private static IList neighborBoxList;
        private static object[] populateArgs;
        private static FieldInfo neighborMapField;
        private static FieldInfo neighborOffsetField;
        private static Func<bool> isAnyGeneratingFunc;
        private static Func<Map, bool> isMapGeneratingFunc;
        private static Func<bool> isNeighborRenderScopeActiveFunc;

        // Fast zero-allocation per-frame invalidation tracking
        private static int lastCheckFrame = -1;
        private static int lastPeriodicPollFrame = -999;
        private static Map lastHostMap;
        private static int lastMapsCount = -1;
        private static bool lastWasGenerating;
        private static bool lastBergeSetting;
        private static ulong lastTopologyHash;

        private static int roofMutationEpoch;
        private static int appliedRoofEpoch;
        private static float lastRoofApplyRealtime = -10f;

        // Reusable geometry scratch buffers (main thread only)
        private static readonly List<SiteInfo> sites = new List<SiteInfo>(8);
        private static readonly List<HalfPlane> allPlanes = new List<HalfPlane>(48);
        private static readonly List<Vector3> origVerts = new List<Vector3>(16384);
        private static readonly List<int> origTris = new List<int>(32768);
        private static readonly List<Vector3> outVerts = new List<Vector3>(32768);
        private static readonly List<Vector2> outUvs = new List<Vector2>(32768);
        private static readonly List<int> outTris = new List<int>(65536);

        private static Vector2[] clipBufA = new Vector2[32];
        private static Vector2[] clipBufB = new Vector2[32];

        public static bool TryInstall(Harmony harmony)
        {
            try
            {
                Type freiflaecheType = AccessTools.TypeByName("LivingWeather.Freiflaeche");
                if (freiflaecheType == null)
                {
                    return false; // Weather Reimagined is not active
                }

                wrVerts = AccessTools.Field(freiflaecheType, "sammelEcken")?.GetValue(null) as List<Vector3>;
                wrUvs = AccessTools.Field(freiflaecheType, "sammelUv")?.GetValue(null) as List<Vector2>;
                wrTris = AccessTools.Field(freiflaecheType, "sammelDreiecke")?.GetValue(null) as List<int>;

                object frischObj = AccessTools.Field(freiflaecheType, "frisch")?.GetValue(null);
                MethodInfo frischClearMethod = frischObj?.GetType().GetMethod(
                    "Clear",
                    BindingFlags.Public | BindingFlags.Instance,
                    null,
                    Type.EmptyTypes,
                    null);
                if (frischObj != null && frischClearMethod != null)
                {
                    wrFrischClearAction = (Action)Delegate.CreateDelegate(typeof(Action), frischObj, frischClearMethod);
                }
                wrBergeField = AccessTools.Field(freiflaecheType, "Berge");

                MethodInfo fuerMethod = AccessTools.Method(
                    freiflaecheType,
                    "Fuer",
                    new Type[] { typeof(Map), typeof(bool), typeof(bool), typeof(bool) });
                MethodInfo bauenMethod = AccessTools.Method(
                    freiflaecheType,
                    "Bauen",
                    new Type[] { typeof(Map), typeof(bool), typeof(bool), typeof(bool), typeof(Mesh) });

                if (wrVerts == null || wrUvs == null || wrTris == null ||
                    wrFrischClearAction == null ||
                    fuerMethod == null || bauenMethod == null)
                {
                    Log.Warning("[SeamlessFixes] Weather Reimagined detected, but LivingWeather.Freiflaeche signature changed; skipping seamless weather patch.");
                    return false;
                }

                BindRimExodusOptional(harmony);

                harmony.Patch(
                    fuerMethod,
                    prefix: new HarmonyMethod(typeof(WeatherReimaginedSeamlessFix), nameof(Freiflaeche_Fuer_Prefix)));

                harmony.Patch(
                    bauenMethod,
                    postfix: new HarmonyMethod(typeof(WeatherReimaginedSeamlessFix), nameof(Freiflaeche_Bauen_Postfix)));

                MethodInfo setRoofMethod = AccessTools.Method(
                    typeof(RoofGrid),
                    nameof(RoofGrid.SetRoof),
                    new Type[] { typeof(IntVec3), typeof(RoofDef) });
                if (setRoofMethod != null)
                {
                    harmony.Patch(
                        setRoofMethod,
                        postfix: new HarmonyMethod(typeof(WeatherReimaginedSeamlessFix), nameof(RoofGrid_SetRoof_Postfix)));
                }

                Log.Message("[SeamlessFixes] Weather Reimagined seamless multi-hexagon weather mesh patch active (RimExodus integration: " + rimExodusAvailable + ").");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[SeamlessFixes] Failed to initialize Weather Reimagined seamless patch: " + ex);
                return false;
            }
        }

        private static void BindRimExodusOptional(Harmony harmony)
        {
            Type tileGraphType = AccessTools.TypeByName("RimExodus.SeamlessTileGraph");
            Type neighborInfoType = AccessTools.TypeByName("RimExodus.SeamlessTileGraph+NeighborInfo");
            if (tileGraphType != null && neighborInfoType != null)
            {
                Type listType = typeof(List<>).MakeGenericType(neighborInfoType);
                MethodInfo popMethod = AccessTools.Method(tileGraphType, "PopulateNeighbors", new Type[] { typeof(Map), listType });
                FieldInfo mapField = AccessTools.Field(neighborInfoType, "map");
                FieldInfo offsetField = AccessTools.Field(neighborInfoType, "offset");

                if (popMethod != null && mapField != null && offsetField != null)
                {
                    populateNeighborsMethod = popMethod;
                    neighborBoxList = (IList)Activator.CreateInstance(listType);
                    populateArgs = new object[] { null, neighborBoxList };
                    neighborMapField = mapField;
                    neighborOffsetField = offsetField;
                    rimExodusAvailable = true;
                }
            }

            Type incGenType = AccessTools.TypeByName("RimExodus.IncrementalMapGenerator");
            if (incGenType != null)
            {
                MethodInfo anyGenGetter = AccessTools.PropertyGetter(incGenType, "IsAnyGenerating");
                if (anyGenGetter != null && anyGenGetter.ReturnType == typeof(bool))
                {
                    isAnyGeneratingFunc = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), anyGenGetter);
                }

                MethodInfo mapGenMethod = AccessTools.Method(incGenType, "IsGenerating", new Type[] { typeof(Map) });
                if (mapGenMethod != null && mapGenMethod.ReturnType == typeof(bool))
                {
                    isMapGeneratingFunc = (Func<Map, bool>)Delegate.CreateDelegate(typeof(Func<Map, bool>), mapGenMethod);
                }
            }

            // Guard against Freiflaeche cache thrashing if RimExodus nativeNeighborRendering is ever enabled
            Type scopeType = AccessTools.TypeByName("RimExodus.Maps.MapRenderScope");
            Type wetterModType = AccessTools.TypeByName("LivingWeather.WetterMod");
            if (scopeType != null && wetterModType != null)
            {
                MethodInfo neighborActiveGetter = AccessTools.PropertyGetter(scopeType, "NeighborActive");
                MethodInfo wetterZeichnenMethod = AccessTools.Method(wetterModType, "WetterZeichnen", new Type[] { typeof(Map) });
                if (neighborActiveGetter != null && neighborActiveGetter.ReturnType == typeof(bool) && wetterZeichnenMethod != null)
                {
                    isNeighborRenderScopeActiveFunc = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), neighborActiveGetter);
                    harmony.Patch(
                        wetterZeichnenMethod,
                        prefix: new HarmonyMethod(typeof(WeatherReimaginedSeamlessFix), nameof(WetterZeichnen_SkipNeighborScope_Prefix)));
                }
            }
        }

        public static bool WetterZeichnen_SkipNeighborScope_Prefix()
        {
            return isNeighborRenderScopeActiveFunc == null || !isNeighborRenderScopeActiveFunc();
        }

        public static void RoofGrid_SetRoof_Postfix()
        {
            roofMutationEpoch++;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool GetBergeEnabled()
        {
            return wrBergeField == null || (bool)wrBergeField.GetValue(null);
        }

        public static void Freiflaeche_Fuer_Prefix(Map map)
        {
            if (map == null || map.Disposed) return;

            int frame = Time.frameCount;
            if (frame == lastCheckFrame && object.ReferenceEquals(map, lastHostMap))
            {
                return;
            }
            lastCheckFrame = frame;

            int mapsCount = Current.Game?.Maps?.Count ?? 0;
            bool anyGen = isAnyGeneratingFunc != null && isAnyGeneratingFunc();
            bool berge = GetBergeEnabled();

            bool roofDirty = false;
            if (roofMutationEpoch != appliedRoofEpoch)
            {
                float now = Time.realtimeSinceStartup;
                if (now - lastRoofApplyRealtime >= 0.5f)
                {
                    appliedRoofEpoch = roofMutationEpoch;
                    lastRoofApplyRealtime = now;
                    roofDirty = true;
                }
            }

            bool mustPollTopology =
                !object.ReferenceEquals(map, lastHostMap) ||
                mapsCount != lastMapsCount ||
                anyGen != lastWasGenerating ||
                berge != lastBergeSetting ||
                roofDirty ||
                (frame - lastPeriodicPollFrame >= 120);

            if (!mustPollTopology)
            {
                return;
            }

            lastHostMap = map;
            lastMapsCount = mapsCount;
            lastWasGenerating = anyGen;
            lastBergeSetting = berge;
            lastPeriodicPollFrame = frame;

            ulong hash = ComputeTopologyHash(map, berge, appliedRoofEpoch);
            if (hash != lastTopologyHash)
            {
                lastTopologyHash = hash;
                wrFrischClearAction();
            }
        }

        private static ulong ComputeTopologyHash(Map hostMap, bool berge, int roofEpoch)
        {
            ulong h = 14695981039346656037UL;
            h = Mix(h, hostMap.uniqueID);
            h = Mix(h, berge ? 1 : 0);
            h = Mix(h, roofEpoch);

            if (rimExodusAvailable)
            {
                neighborBoxList.Clear();
                populateArgs[0] = hostMap;
                populateNeighborsMethod.Invoke(null, populateArgs);
                populateArgs[0] = null;

                int count = neighborBoxList.Count;
                for (int i = 0; i < count; i++)
                {
                    object item = neighborBoxList[i];
                    Map nMap = neighborMapField.GetValue(item) as Map;
                    if (nMap == null || nMap.Disposed || object.ReferenceEquals(nMap, hostMap)) continue;
                    if (isMapGeneratingFunc != null && isMapGeneratingFunc(nMap)) continue;

                    IntVec3 off = (IntVec3)neighborOffsetField.GetValue(item);
                    h = Mix(h, nMap.uniqueID);
                    h = Mix(h, off.x);
                    h = Mix(h, off.z);
                }
                neighborBoxList.Clear();
            }

            return h;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong Mix(ulong h, int val)
        {
            return (h ^ (uint)val) * 1099511628211UL;
        }

        public static void Freiflaeche_Bauen_Postfix(Map map, bool ueberdacht, bool nurGebaut, bool baum, Mesh __result)
        {
            if (map == null || map.Disposed || __result == null) return;

            try
            {
                BuildSeamlessMesh(map, ueberdacht, nurGebaut, baum, __result);
            }
            catch (Exception ex)
            {
                Log.ErrorOnce("[SeamlessFixes] Seamless weather mesh build failed: " + ex, 94182731);
            }
        }

        private static void BuildSeamlessMesh(Map hostMap, bool ueberdacht, bool nurGebaut, bool baum, Mesh mesh)
        {
            sites.Clear();
            allPlanes.Clear();

            IntVec3 hostSize = hostMap.Size;
            int hostX = hostSize.x;
            int hostZ = hostSize.z;
            if (hostX <= 0 || hostZ <= 0) return;

            sites.Add(new SiteInfo
            {
                Map = hostMap,
                OffsetX = 0,
                OffsetZ = 0,
                SizeX = hostX,
                SizeZ = hostZ,
                Center = new Vector2(hostX * 0.5f, hostZ * 0.5f)
            });

            if (rimExodusAvailable)
            {
                neighborBoxList.Clear();
                populateArgs[0] = hostMap;
                populateNeighborsMethod.Invoke(null, populateArgs);
                populateArgs[0] = null;

                int nCount = neighborBoxList.Count;
                for (int i = 0; i < nCount; i++)
                {
                    object item = neighborBoxList[i];
                    Map nMap = neighborMapField.GetValue(item) as Map;
                    if (nMap == null || nMap.Disposed || object.ReferenceEquals(nMap, hostMap)) continue;
                    if (isMapGeneratingFunc != null && isMapGeneratingFunc(nMap)) continue;

                    bool duplicate = false;
                    for (int k = 1; k < sites.Count; k++)
                    {
                        if (object.ReferenceEquals(sites[k].Map, nMap))
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (duplicate) continue;

                    IntVec3 off = (IntVec3)neighborOffsetField.GetValue(item);
                    IntVec3 nSize = nMap.Size;
                    if (nSize.x <= 0 || nSize.z <= 0) continue;

                    sites.Add(new SiteInfo
                    {
                        Map = nMap,
                        OffsetX = off.x,
                        OffsetZ = off.z,
                        SizeX = nSize.x,
                        SizeZ = nSize.z,
                        Center = new Vector2(off.x + nSize.x * 0.5f, off.z + nSize.z * 0.5f)
                    });
                }
                neighborBoxList.Clear();
            }

            int siteCount = sites.Count;
            if (baum && siteCount <= 1)
            {
                // Single-map crown sub-mesh needs no outer skirt or neighbor clipping
                return;
            }

            float pad = Mathf.Max(800f, Mathf.Max(hostX, hostZ) * 2f);
            float extMinX = -pad;
            float extMinZ = -pad;
            float extMaxX = hostX + pad;
            float extMaxZ = hostZ + pad;

            for (int i = 1; i < siteCount; i++)
            {
                SiteInfo s = sites[i];
                if (s.OffsetX - 256f < extMinX) extMinX = s.OffsetX - 256f;
                if (s.OffsetZ - 256f < extMinZ) extMinZ = s.OffsetZ - 256f;
                if (s.OffsetX + s.SizeX + 256f > extMaxX) extMaxX = s.OffsetX + s.SizeX + 256f;
                if (s.OffsetZ + s.SizeZ + 256f > extMaxZ) extMaxZ = s.OffsetZ + s.SizeZ + 256f;
            }

            // Build Voronoi half-planes and AABBs for each site within [extMinX..extMaxX] x [extMinZ..extMaxZ]
            for (int i = 0; i < siteCount; i++)
            {
                SiteInfo site = sites[i];
                int planeStart = allPlanes.Count;

                clipBufA[0] = new Vector2(extMinX, extMinZ);
                clipBufA[1] = new Vector2(extMinX, extMaxZ);
                clipBufA[2] = new Vector2(extMaxX, extMaxZ);
                clipBufA[3] = new Vector2(extMaxX, extMinZ);
                int polyLen = 4;

                for (int j = 0; j < siteCount; j++)
                {
                    if (i == j) continue;

                    int a = i < j ? i : j;
                    int b = i < j ? j : i;
                    Vector2 ca = sites[a].Center;
                    Vector2 cb = sites[b].Center;
                    Vector2 normal = cb - ca;
                    if (normal.sqrMagnitude < 0.001f) continue;

                    HalfPlane hp = new HalfPlane
                    {
                        Mid = (ca + cb) * 0.5f,
                        Normal = normal,
                        Sign = (i == a) ? 1f : -1f
                    };

                    allPlanes.Add(hp);
                    polyLen = ClipPolygonByHalfPlane(clipBufA, polyLen, hp, ref clipBufB);
                    Vector2[] swap = clipBufA;
                    clipBufA = clipBufB;
                    clipBufB = swap;
                    if (polyLen < 3) break;
                }

                site.PlaneStart = planeStart;
                site.PlaneCount = allPlanes.Count - planeStart;
                site.HasCell = polyLen >= 3;

                if (site.HasCell)
                {
                    float minX = clipBufA[0].x, maxX = minX;
                    float minZ = clipBufA[0].y, maxZ = minZ;
                    for (int v = 1; v < polyLen; v++)
                    {
                        Vector2 p = clipBufA[v];
                        if (p.x < minX) minX = p.x;
                        if (p.x > maxX) maxX = p.x;
                        if (p.y < minZ) minZ = p.y;
                        if (p.y > maxZ) maxZ = p.y;
                    }
                    site.VMinX = minX;
                    site.VMaxX = maxX;
                    site.VMinZ = minZ;
                    site.VMaxZ = maxZ;
                }
                sites[i] = site;
            }

            // Snapshot original host map geometry built by Weather Reimagined (includes eaves & tree sub-cells)
            origVerts.Clear();
            origVerts.AddRange(wrVerts);
            origTris.Clear();
            origTris.AddRange(wrTris);

            outVerts.Clear();
            outUvs.Clear();
            outTris.Clear();

            // 1. Emit Site 0 (hostMap)
            SiteInfo hostSite = sites[0];
            if (hostSite.HasCell)
            {
                if (hostSite.PlaneCount == 0)
                {
                    // Fast path: 0 neighbors -> copy original host geometry untouched
                    int vCount = origVerts.Count;
                    for (int v = 0; v < vCount; v++)
                    {
                        Vector3 pos = origVerts[v];
                        outVerts.Add(pos);
                        outUvs.Add(new Vector2(pos.x, pos.z));
                    }
                    outTris.AddRange(origTris);
                }
                else
                {
                    int triLen = origTris.Count;
                    for (int t = 0; t + 2 < triLen; t += 3)
                    {
                        Vector3 a3 = origVerts[origTris[t]];
                        Vector3 b3 = origVerts[origTris[t + 1]];
                        Vector3 c3 = origVerts[origTris[t + 2]];
                        EmitClippedTriangle(
                            new Vector2(a3.x, a3.z),
                            new Vector2(b3.x, b3.z),
                            new Vector2(c3.x, c3.z),
                            hostSite.PlaneStart,
                            hostSite.PlaneCount);
                    }
                }

                if (!ueberdacht && !baum)
                {
                    EmitOuterMarginQuads(hostSite, extMinX, extMinZ, extMaxX, extMaxZ);
                }
            }

            // 2. Emit Neighbor Sites (1 .. siteCount - 1)
            if (!baum)
            {
                bool berge = GetBergeEnabled();
                for (int i = 1; i < siteCount; i++)
                {
                    SiteInfo nSite = sites[i];
                    if (!nSite.HasCell) continue;

                    EmitNeighborMapStrips(nSite, ueberdacht, nurGebaut, berge);

                    if (!ueberdacht)
                    {
                        EmitOuterMarginQuads(nSite, extMinX, extMinZ, extMaxX, extMaxZ);
                    }
                }
            }

            // Upload unified seamless mesh
            mesh.Clear();
            mesh.indexFormat = outVerts.Count > 65000 ? IndexFormat.UInt32 : IndexFormat.UInt16;
            mesh.SetVertices(outVerts);
            mesh.SetUVs(0, outUvs);
            mesh.SetTriangles(outTris, 0);
            mesh.RecalculateNormals();
            mesh.RecalculateBounds();
        }

        private static void EmitNeighborMapStrips(SiteInfo site, bool ueberdacht, bool nurGebaut, bool berge)
        {
            RoofGrid roofGrid = site.Map.roofGrid;
            if (roofGrid == null) return;

            int nx = site.SizeX;
            int nz = site.SizeZ;
            int ox = site.OffsetX;
            int oz = site.OffsetZ;

            int xMin = Mathf.Clamp(Mathf.FloorToInt(site.VMinX - ox), 0, nx);
            int xMax = Mathf.Clamp(Mathf.CeilToInt(site.VMaxX - ox), 0, nx);
            int zMin = Mathf.Clamp(Mathf.FloorToInt(site.VMinZ - oz), 0, nz);
            int zMax = Mathf.Clamp(Mathf.CeilToInt(site.VMaxZ - oz), 0, nz);

            if (xMin >= xMax || zMin >= zMax) return;

            for (int z = zMin; z < zMax; z++)
            {
                int rowBase = z * nx;
                int x = xMin;
                while (x < xMax)
                {
                    if (IsCellCovered(roofGrid, rowBase + x, nurGebaut, berge) != ueberdacht)
                    {
                        x++;
                        continue;
                    }

                    int runStart = x;
                    x++;
                    while (x < xMax && IsCellCovered(roofGrid, rowBase + x, nurGebaut, berge) == ueberdacht)
                    {
                        x++;
                    }

                    EmitClippedQuad(
                        ox + runStart,
                        oz + z,
                        ox + x,
                        oz + z + 1,
                        site.PlaneStart,
                        site.PlaneCount);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsCellCovered(RoofGrid roofGrid, int cellIndex, bool nurGebaut, bool berge)
        {
            RoofDef roof = roofGrid.RoofAt(cellIndex);
            if (roof == null) return false;
            if (nurGebaut && !berge) return !roof.isNatural;
            return true;
        }

        private static void EmitOuterMarginQuads(SiteInfo site, float extMinX, float extMinZ, float extMaxX, float extMaxZ)
        {
            float boxMinX = site.OffsetX;
            float boxMinZ = site.OffsetZ;
            float boxMaxX = site.OffsetX + site.SizeX;
            float boxMaxZ = site.OffsetZ + site.SizeZ;

            // 4 disjoint margin rectangles partitioning ExtRect \ SiteMapBox
            if (extMinX < boxMinX)
            {
                EmitClippedQuad(extMinX, extMinZ, boxMinX, extMaxZ, site.PlaneStart, site.PlaneCount);
            }
            if (boxMaxX < extMaxX)
            {
                EmitClippedQuad(boxMaxX, extMinZ, extMaxX, extMaxZ, site.PlaneStart, site.PlaneCount);
            }
            float midMinX = Mathf.Max(extMinX, boxMinX);
            float midMaxX = Mathf.Min(extMaxX, boxMaxX);
            if (midMinX < midMaxX)
            {
                if (extMinZ < boxMinZ)
                {
                    EmitClippedQuad(midMinX, extMinZ, midMaxX, boxMinZ, site.PlaneStart, site.PlaneCount);
                }
                if (boxMaxZ < extMaxZ)
                {
                    EmitClippedQuad(midMinX, boxMaxZ, midMaxX, extMaxZ, site.PlaneStart, site.PlaneCount);
                }
            }
        }

        private static void EmitClippedTriangle(Vector2 p0, Vector2 p1, Vector2 p2, int planeStart, int planeCount)
        {
            bool allInside = true;
            int planeEnd = planeStart + planeCount;
            for (int p = planeStart; p < planeEnd; p++)
            {
                HalfPlane hp = allPlanes[p];
                bool in0 = hp.IsInside(hp.EvalRaw(p0));
                bool in1 = hp.IsInside(hp.EvalRaw(p1));
                bool in2 = hp.IsInside(hp.EvalRaw(p2));
                if (!in0 && !in1 && !in2)
                {
                    return; // Fast reject: triangle completely outside half-plane
                }
                if (!in0 || !in1 || !in2)
                {
                    allInside = false;
                }
            }

            if (allInside)
            {
                int baseIdx = outVerts.Count;
                outVerts.Add(new Vector3(p0.x, 0f, p0.y));
                outVerts.Add(new Vector3(p1.x, 0f, p1.y));
                outVerts.Add(new Vector3(p2.x, 0f, p2.y));
                outUvs.Add(p0);
                outUvs.Add(p1);
                outUvs.Add(p2);
                outTris.Add(baseIdx);
                outTris.Add(baseIdx + 1);
                outTris.Add(baseIdx + 2);
                return;
            }

            clipBufA[0] = p0;
            clipBufA[1] = p1;
            clipBufA[2] = p2;
            int len = 3;

            for (int p = planeStart; p < planeEnd; p++)
            {
                len = ClipPolygonByHalfPlane(clipBufA, len, allPlanes[p], ref clipBufB);
                Vector2[] swap = clipBufA;
                clipBufA = clipBufB;
                clipBufB = swap;
                if (len < 3) return;
            }

            EmitConvexFan(clipBufA, len);
        }

        private static void EmitClippedQuad(float x0, float z0, float x1, float z1, int planeStart, int planeCount)
        {
            if (x1 <= x0 || z1 <= z0) return;

            // Clockwise order in (X, Z) so Unity top-down normal points +Y (matches Freiflaeche.Streifen)
            Vector2 p0 = new Vector2(x0, z0);
            Vector2 p1 = new Vector2(x0, z1);
            Vector2 p2 = new Vector2(x1, z1);
            Vector2 p3 = new Vector2(x1, z0);

            bool allInside = true;
            int planeEnd = planeStart + planeCount;
            for (int p = planeStart; p < planeEnd; p++)
            {
                HalfPlane hp = allPlanes[p];
                bool in0 = hp.IsInside(hp.EvalRaw(p0));
                bool in1 = hp.IsInside(hp.EvalRaw(p1));
                bool in2 = hp.IsInside(hp.EvalRaw(p2));
                bool in3 = hp.IsInside(hp.EvalRaw(p3));
                if (!in0 && !in1 && !in2 && !in3)
                {
                    return; // Fast reject
                }
                if (!in0 || !in1 || !in2 || !in3)
                {
                    allInside = false;
                }
            }

            if (allInside)
            {
                int baseIdx = outVerts.Count;
                outVerts.Add(new Vector3(x0, 0f, z0));
                outVerts.Add(new Vector3(x0, 0f, z1));
                outVerts.Add(new Vector3(x1, 0f, z1));
                outVerts.Add(new Vector3(x1, 0f, z0));
                outUvs.Add(p0);
                outUvs.Add(p1);
                outUvs.Add(p2);
                outUvs.Add(p3);
                outTris.Add(baseIdx);
                outTris.Add(baseIdx + 1);
                outTris.Add(baseIdx + 2);
                outTris.Add(baseIdx);
                outTris.Add(baseIdx + 2);
                outTris.Add(baseIdx + 3);
                return;
            }

            clipBufA[0] = p0;
            clipBufA[1] = p1;
            clipBufA[2] = p2;
            clipBufA[3] = p3;
            int len = 4;

            for (int p = planeStart; p < planeEnd; p++)
            {
                len = ClipPolygonByHalfPlane(clipBufA, len, allPlanes[p], ref clipBufB);
                Vector2[] swap = clipBufA;
                clipBufA = clipBufB;
                clipBufB = swap;
                if (len < 3) return;
            }

            EmitConvexFan(clipBufA, len);
        }

        private static int ClipPolygonByHalfPlane(Vector2[] input, int count, HalfPlane hp, ref Vector2[] output)
        {
            if (count < 3) return 0;
            if (output.Length < count + 4)
            {
                Array.Resize(ref output, (count + 4) * 2);
            }

            int outCount = 0;
            Vector2 prev = input[count - 1];
            float prevRaw = hp.EvalRaw(prev);
            bool prevIn = hp.IsInside(prevRaw);

            for (int i = 0; i < count; i++)
            {
                Vector2 curr = input[i];
                float currRaw = hp.EvalRaw(curr);
                bool currIn = hp.IsInside(currRaw);

                if (currIn)
                {
                    if (!prevIn)
                    {
                        output[outCount++] = hp.Intersect(prev, prevRaw, curr, currRaw);
                    }
                    output[outCount++] = curr;
                }
                else if (prevIn)
                {
                    output[outCount++] = hp.Intersect(prev, prevRaw, curr, currRaw);
                }

                prev = curr;
                prevRaw = currRaw;
                prevIn = currIn;
            }

            return outCount;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void EmitConvexFan(Vector2[] poly, int len)
        {
            if (len < 3) return;
            int baseIdx = outVerts.Count;
            for (int i = 0; i < len; i++)
            {
                Vector2 p = poly[i];
                outVerts.Add(new Vector3(p.x, 0f, p.y));
                outUvs.Add(p);
            }
            for (int i = 1; i < len - 1; i++)
            {
                outTris.Add(baseIdx);
                outTris.Add(baseIdx + i);
                outTris.Add(baseIdx + i + 1);
            }
        }
    }
}
