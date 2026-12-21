using System;
using HarmonyLib;
using Verse;

namespace SeamlessFixes
{
    [StaticConstructorOnStartup]
    public static class SeamlessFixesBootstrap
    {
        public const string HarmonyId = "ezyrath.seamlessfixes";

        static SeamlessFixesBootstrap()
        {
            var harmony = new Harmony(HarmonyId);

            bool dbhPatched = false;
            if (AccessTools.TypeByName("DubsBadHygiene.DubUtils") != null)
            {
                try
                {
                    DubsBadHygieneSeamlessFix.Install(harmony);
                    dbhPatched = true;
                }
                catch (Exception ex)
                {
                    Log.Warning("[SeamlessFixes] Failed to initialize Dubs Bad Hygiene seamless patches: " + ex);
                }
            }

            bool rxSkyPatched = RimExodusSkyTintSeamlessFix.TryInstall(harmony);
            bool wrPatched = WeatherReimaginedSeamlessFix.TryInstall(harmony);

            Log.Message($"[SeamlessFixes] Initialized (DubsBadHygiene={dbhPatched}, RimExodusSkyTint={rxSkyPatched}, WeatherReimagined={wrPatched}).");
        }
    }
}
