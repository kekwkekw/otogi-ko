using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using HarmonyLib;
using Il2CppOtogi;
using Il2CppOtogi.ApiClients;

namespace OtogiMod
{
    public static class OtogiScenarioPatch
    {
        private static readonly Regex DigitsRx = new Regex(@"(\d{5,7})", RegexOptions.Compiled);

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            TryHook(harmony, typeof(StillPlayer), "LoadBgmAssets", prefix: nameof(StillLoadBgmPrefix));
            TryHook(harmony, typeof(StillMessagePanel), "Show", prefix: nameof(StillMessageShowPrefix));

            TryHook(harmony, typeof(RichAdventureModel), "StartAdventure", postfix: nameof(RichAdventureStartPostfix));
            TryHook(harmony, typeof(RichAdventureFrontPanel), "ShowTextBox", prefix: nameof(RichShowTextBoxPrefix));
            TryHook(harmony, typeof(RichAdventureLogCell), "Initialize", prefix: nameof(RichLogInitPrefix));

            TryHook(harmony, typeof(AdventurePlayer), "Play", prefix: nameof(ClassicAdventurePlayPrefix));
            TryHook(harmony, typeof(AdventurePlayer), "AdventurePlay", prefix: nameof(ClassicAdventurePlayListPrefix));
            TryHook(harmony, typeof(AdventureCharacterMessage), "Show", prefix: nameof(ClassicCharMsgShowPrefix));
            TryHook(harmony, typeof(AdventureNarrationMessage), "Show", prefix: nameof(ClassicNarrationShowPrefix));

            // KissMode
            var kissPanelType = AccessTools.TypeByName("Il2CppOtogi.KissMode.Kiss.KissCharacterPanelView");
            if (kissPanelType != null)
            {
                TryHook(harmony, kissPanelType, "InitializeAsync", prefix: nameof(KissInitPrefix));
                TryHook(harmony, kissPanelType, "SpeechAsync", prefix: nameof(KissSpeechPrefix));
            }
        }

        private static void TryHook(HarmonyLib.Harmony harmony, Type targetType, string methodName, string prefix = null, string postfix = null)
        {
            try
            {
                MethodInfo target = null;
                foreach (var m in targetType.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (m.Name == methodName)
                    {
                        target = m;
                        break;
                    }
                }
                if (target == null) return;

                var pre = prefix != null ? new HarmonyMethod(typeof(OtogiScenarioPatch), prefix) : null;
                var post = postfix != null ? new HarmonyMethod(typeof(OtogiScenarioPatch), postfix) : null;
                harmony.Patch(target, prefix: pre, postfix: post);
                OtogiCdnStore.Log?.Msg($"[OTOGI-SCENARIO] Hooked {targetType.Name}.{methodName}");
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-SCENARIO] Failed hooking {targetType?.Name}.{methodName}: {ex.Message}");
            }
        }

        // -----------------------------------------------------------------
        // 1. H-Scene (StillPlayer / StillMessagePanel)
        // -----------------------------------------------------------------
        private static void StillLoadBgmPrefix(MAdultViewModel mAdultViewModel)
        {
            try
            {
                if (mAdultViewModel == null || !OtogiCdnStore.Config.EnablePassiveScenarioCapture)
                    return;

                // Always prefer canonical mAdultId (matches FullList.csv chara/still/<id> and avoids StillPath collisions across episodes)
                string sid = mAdultViewModel.Id > 0 ? mAdultViewModel.Id.ToString() : null;
                if (string.IsNullOrEmpty(sid))
                {
                    var details = mAdultViewModel.MAdultDetails;
                    if (details != null)
                    {
                        for (int i = 0; i < details.Count; i++)
                        {
                            string sp = details[i]?.StillPath;
                            if (!string.IsNullOrEmpty(sp))
                            {
                                var m = DigitsRx.Match(sp);
                                if (m.Success) { sid = m.Groups[1].Value; break; }
                            }
                        }
                    }
                }
                if (string.IsNullOrEmpty(sid)) sid = "unknown";
                string json = mAdultViewModel.ToJson();
                OtogiCdnStore.SaveCapturedScenarioJson("still", sid, json);
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-SCENARIO] Still capture error: {ex.Message}");
            }
        }

        private static void StillMessageShowPrefix(ref string characterName, ref string text)
        {
            try
            {
                if (!string.IsNullOrEmpty(characterName) && OtogiCdnStore.TryTranslateName(characterName, out var koName))
                    characterName = koName;
                if (!string.IsNullOrEmpty(text) && OtogiCdnStore.TryTranslateScenarioLine(text, out var koText))
                    text = koText;
            }
            catch { }
        }

        // -----------------------------------------------------------------
        // 2. Rich Adventure (RichAdventureModel / RichAdventureFrontPanel)
        // -----------------------------------------------------------------
        private static void RichAdventureStartPostfix(RichAdventureModel __instance)
        {
            try
            {
                if (__instance == null || !OtogiCdnStore.Config.EnablePassiveScenarioCapture)
                    return;
                var arr = __instance._storyDetailViewModels;
                if (arr == null || arr.Length == 0) return;
                for (int i = 0; i < arr.Length; i++)
                {
                    var st = arr[i];
                    if (st == null) continue;
                    string sid = st.MSceneId.HasValue ? st.MSceneId.Value.ToString() : $"rich_{st.Order}";
                    OtogiCdnStore.SaveCapturedScenarioJson("adv", sid, st.ToJson());
                }
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-SCENARIO] RichAdventure capture error: {ex.Message}");
            }
        }

        private static void RichShowTextBoxPrefix(ref string name, ref string serif)
        {
            try
            {
                if (!string.IsNullOrEmpty(name) && OtogiCdnStore.TryTranslateName(name, out var koName))
                    name = koName;
                if (!string.IsNullOrEmpty(serif) && OtogiCdnStore.TryTranslateScenarioLine(serif, out var koSerif))
                    serif = koSerif;
            }
            catch { }
        }

        private static void RichLogInitPrefix(ref string name, ref string serif)
        {
            try
            {
                if (!string.IsNullOrEmpty(name) && OtogiCdnStore.TryTranslateName(name, out var koName))
                    name = koName;
                if (!string.IsNullOrEmpty(serif) && OtogiCdnStore.TryTranslateScenarioLine(serif, out var koSerif))
                    serif = koSerif;
            }
            catch { }
        }

        // -----------------------------------------------------------------
        // 3. Classic Adventure (AdventurePlayer / AdventureCharacterMessage)
        // -----------------------------------------------------------------
        private static void ClassicAdventurePlayPrefix(int mSceneId, Il2CppSystem.Collections.Generic.List<StoryDetailViewModel> storyDetailViewModels)
        {
            CaptureClassicStoryList(mSceneId, storyDetailViewModels);
        }

        private static void ClassicAdventurePlayListPrefix(Il2CppSystem.Collections.Generic.List<StoryDetailViewModel> mSceneViewModels)
        {
            CaptureClassicStoryList(0, mSceneViewModels);
        }

        private static void CaptureClassicStoryList(int fallbackSceneId, Il2CppSystem.Collections.Generic.List<StoryDetailViewModel> list)
        {
            try
            {
                if (list == null || list.Count == 0 || !OtogiCdnStore.Config.EnablePassiveScenarioCapture)
                    return;
                for (int i = 0; i < list.Count; i++)
                {
                    var st = list[i];
                    if (st == null) continue;
                    string sid = st.MSceneId.HasValue ? st.MSceneId.Value.ToString() : $"{fallbackSceneId}_{i}";
                    OtogiCdnStore.SaveCapturedScenarioJson("adv", sid, st.ToJson());
                }
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-SCENARIO] ClassicAdventure capture error: {ex.Message}");
            }
        }

        private static void ClassicCharMsgShowPrefix(MSceneDetailViewModel sceneDetailViewModel)
        {
            try
            {
                if (sceneDetailViewModel == null) return;
                string nm = sceneDetailViewModel.Name;
                if (!string.IsNullOrEmpty(nm) && OtogiCdnStore.TryTranslateName(nm, out var koName))
                    sceneDetailViewModel.Name = koName;

                string ph = sceneDetailViewModel.Phrase;
                if (!string.IsNullOrEmpty(ph) && OtogiCdnStore.TryTranslateScenarioLine(ph, out var koPh))
                    sceneDetailViewModel.Phrase = koPh;
            }
            catch { }
        }

        private static void ClassicNarrationShowPrefix(ref string text)
        {
            try
            {
                if (!string.IsNullOrEmpty(text) && OtogiCdnStore.TryTranslateScenarioLine(text, out var ko))
                    text = ko;
            }
            catch { }
        }

        // -----------------------------------------------------------------
        // 4. KissMode
        // -----------------------------------------------------------------
        private static void KissInitPrefix(KissModeSerifViewModel model, int mMonsterId)
        {
            try
            {
                if (model == null || !OtogiCdnStore.Config.EnablePassiveScenarioCapture)
                    return;
                int kid = model.MKissModeId != 0 ? model.MKissModeId : mMonsterId;
                var obj = new
                {
                    MKissModeId = kid,
                    StandBySerif = ToManagedArray(model.StandBySerif),
                    StandByVoiceFileName = ToManagedArray(model.StandByVoiceFileName),
                    KissingSerif = ToManagedArray(model.KissingSerif),
                    KissingVoiceFileName = ToManagedArray(model.KissingVoiceFileName),
                    AfterSerif = ToManagedArray(model.AfterSerif),
                    AfterVoiceFileName = ToManagedArray(model.AfterVoiceFileName),
                    GeneralKissingSerif = ToManagedArray(model.GeneralKissingSerif),
                    GeneralKissingVoiceFileName = ToManagedArray(model.GeneralKissingVoiceFileName),
                };
                string json = JsonSerializer.Serialize(obj, new JsonSerializerOptions { WriteIndented = true });
                OtogiCdnStore.SaveCapturedScenarioJson("kiss", kid.ToString(), json);
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-SCENARIO] KissMode capture error: {ex.Message}");
            }
        }

        private static void KissSpeechPrefix(ref string text)
        {
            try
            {
                if (!string.IsNullOrEmpty(text) && OtogiCdnStore.TryTranslateScenarioLine(text, out var ko))
                    text = ko;
            }
            catch { }
        }

        private static string[] ToManagedArray(Il2CppInterop.Runtime.InteropTypes.Arrays.Il2CppStringArray arr)
        {
            if (arr == null) return Array.Empty<string>();
            var res = new string[arr.Length];
            for (int i = 0; i < arr.Length; i++) res[i] = arr[i] ?? "";
            return res;
        }
    }
}
