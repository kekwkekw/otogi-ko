using System;
using MelonLoader;

[assembly: MelonInfo(typeof(OtogiMod.OtogiModMain), "OtogiMod", "0.2.1", "kekwkekw")]
[assembly: MelonGame]

namespace OtogiMod
{
    public sealed class OtogiModMain : MelonMod
    {
        private volatile bool _needsMainThreadRefresh;

        public override void OnInitializeMelon()
        {
            LoggerInstance.Msg("=== OtogiMod v0.2.1 Initializing (Otogi Frontier R KO) ===");
            OtogiCdnStore.Initialize(LoggerInstance);
            OtogiCdnStore.OnDictionariesUpdated += () => { _needsMainThreadRefresh = true; };

            OtogiUiTextPatch.Apply(HarmonyInstance);
            OtogiScenarioPatch.Apply(HarmonyInstance);
            LoggerInstance.Msg("=== OtogiMod v0.2.1 Ready ===");
        }

        public override void OnSceneWasLoaded(int buildIndex, string sceneName)
        {
            LoggerInstance.Msg($"[OTOGI-SCENE] Loaded #{buildIndex}: {sceneName}");
            OtogiFontPatch.EnsureKoreanFontLoaded();
            OtogiUiTextPatch.RefreshActiveTexts();
        }

        public override void OnUpdate()
        {
            if (_needsMainThreadRefresh)
            {
                _needsMainThreadRefresh = false;
                OtogiFontPatch.ReloadFontFromDisk();
                OtogiUiTextPatch.RefreshActiveTexts();
            }
        }
    }
}
