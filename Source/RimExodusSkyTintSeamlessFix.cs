using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Verse;

namespace SeamlessFixes
{
    /// <summary>
    /// Fixes RimExodus 1.7 Waylith render-queue ordering for neighbor sky-tint (MatBases.LightOverlay, queue 3100)
    /// and neighbor SectionLayer_FogOfWar (queue 3175).
    ///
    /// By default in 1.7, RimExodus submits neighbor SkyTintQuad and FogOfWar through frameworkTerrain
    /// (BackgroundQueue, before queue 2000) instead of their native render queues (3100 / 3175).
    /// That leaves all weather overlays and motes at queue 3000..3002 undarkened outside Find.CurrentMap's
    /// [0..Size.x] x [0..Size.z] square, creating a sharp bright rectangular border during storms and at night.
    /// </summary>
    public static class RimExodusSkyTintSeamlessFix
    {
        private static Func<bool> isFrameworkEnabledFunc;
        private static Func<Mesh> getSkyTintQuadMeshFunc;
        private static Mesh fallbackSkyTintQuadMesh;

        public static bool TryInstall(Harmony harmony)
        {
            try
            {
                Type rendererType = AccessTools.TypeByName("RimExodus.SeamlessTileRenderer");
                if (rendererType == null)
                {
                    return false;
                }

                Type frameworkType = AccessTools.TypeByName("RimExodus.SeamlessFramework");
                if (frameworkType != null)
                {
                    MethodInfo enabledGetter = AccessTools.PropertyGetter(frameworkType, "Enabled");
                    if (enabledGetter != null && enabledGetter.ReturnType == typeof(bool))
                    {
                        isFrameworkEnabledFunc = (Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>), enabledGetter);
                    }
                }

                MethodInfo quadGetter = AccessTools.PropertyGetter(rendererType, "SkyTintQuadMesh");
                if (quadGetter != null && quadGetter.IsStatic && quadGetter.ReturnType == typeof(Mesh))
                {
                    getSkyTintQuadMeshFunc = (Func<Mesh>)Delegate.CreateDelegate(typeof(Func<Mesh>), quadGetter);
                }

                MethodInfo addSkyTintQuadMethod = AccessTools.Method(
                    rendererType,
                    "AddSkyTintQuad",
                    new Type[] { typeof(Rect), typeof(float) });

                MethodInfo collectLayerMethod = AccessTools.Method(
                    rendererType,
                    "CollectLayer",
                    new Type[] { typeof(Section), typeof(Matrix4x4), typeof(Type), typeof(Material) });

                if (addSkyTintQuadMethod == null)
                {
                    Log.Warning("[SeamlessFixes] RimExodus detected, but SeamlessTileRenderer.AddSkyTintQuad signature changed; skipping sky-tint queue patch.");
                    return false;
                }

                harmony.Patch(
                    addSkyTintQuadMethod,
                    prefix: new HarmonyMethod(typeof(RimExodusSkyTintSeamlessFix), nameof(AddSkyTintQuad_Prefix)));

                if (collectLayerMethod != null)
                {
                    harmony.Patch(
                        collectLayerMethod,
                        prefix: new HarmonyMethod(typeof(RimExodusSkyTintSeamlessFix), nameof(CollectLayer_Prefix)));
                }

                Log.Message("[SeamlessFixes] RimExodus neighbor LightOverlay (3100) & FogOfWar (3175) render-queue alignment patch active.");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning("[SeamlessFixes] Failed to initialize RimExodus sky-tint queue patch: " + ex);
                return false;
            }
        }

        public static bool AddSkyTintQuad_Prefix(Rect rect, float y)
        {
            if (isFrameworkEnabledFunc != null && !isFrameworkEnabledFunc())
            {
                return true;
            }

            Mesh quad = getSkyTintQuadMeshFunc != null ? getSkyTintQuadMeshFunc() : GetFallbackSkyTintQuadMesh();
            Material mat = MatBases.LightOverlay;
            if (quad == null || mat == null)
            {
                return false;
            }

            Matrix4x4 matrix = Matrix4x4.TRS(
                new Vector3(rect.center.x, y, rect.center.y),
                Quaternion.identity,
                new Vector3(rect.width, 1f, rect.height));

            Graphics.DrawMesh(quad, matrix, mat, 0);
            return false;
        }

        public static bool CollectLayer_Prefix(Section section, Matrix4x4 matrix, Type layerType, Material overrideMaterial)
        {
            if (layerType != typeof(SectionLayer_FogOfWar))
            {
                return true;
            }

            if (isFrameworkEnabledFunc != null && !isFrameworkEnabledFunc())
            {
                return true;
            }

            if (section == null)
            {
                return false;
            }

            SectionLayer layer = section.GetLayer(typeof(SectionLayer_FogOfWar));
            if (layer == null || !layer.Visible || layer.subMeshes == null)
            {
                return false;
            }

            List<LayerSubMesh> subMeshes = layer.subMeshes;
            int count = subMeshes.Count;
            for (int i = 0; i < count; i++)
            {
                LayerSubMesh sm = subMeshes[i];
                if (sm == null || !sm.finalized || sm.disabled || sm.mesh == null) continue;
                Material mat = overrideMaterial != null ? overrideMaterial : sm.material;
                if (mat == null) continue;
                Graphics.DrawMesh(sm.mesh, matrix, mat, sm.renderLayer);
            }

            return false;
        }

        private static Mesh GetFallbackSkyTintQuadMesh()
        {
            if (fallbackSkyTintQuadMesh == null)
            {
                fallbackSkyTintQuadMesh = new Mesh
                {
                    name = "SeamlessFixes_SkyTintQuad",
                    vertices = new Vector3[]
                    {
                        new Vector3(-0.5f, 0f, -0.5f),
                        new Vector3(-0.5f, 0f, 0.5f),
                        new Vector3(0.5f, 0f, 0.5f),
                        new Vector3(0.5f, 0f, -0.5f)
                    },
                    colors32 = new Color32[]
                    {
                        new Color32(0, 0, 0, 0),
                        new Color32(0, 0, 0, 0),
                        new Color32(0, 0, 0, 0),
                        new Color32(0, 0, 0, 0)
                    },
                    triangles = new int[] { 0, 1, 2, 0, 2, 3 }
                };
            }
            return fallbackSkyTintQuadMesh;
        }
    }
}
