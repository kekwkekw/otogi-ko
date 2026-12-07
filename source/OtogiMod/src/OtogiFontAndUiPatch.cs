using System;
using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace OtogiMod
{
    public static class OtogiFontPatch
    {
        public static Font KoreanFont;
        private static bool _initAttempted;

        public static void ReloadFontFromDisk()
        {
            _initAttempted = false;
            EnsureKoreanFontLoaded();
        }

        public static void EnsureKoreanFontLoaded()
        {
            if (KoreanFont != null || _initAttempted)
                return;
            _initAttempted = true;

            try
            {
                string bundledPath = OtogiCdnStore.FontFilePath;
                if (!string.IsNullOrEmpty(bundledPath) && File.Exists(bundledPath))
                {
                    var f = TryCreateFontFromPath(bundledPath);
                    if (f != null)
                    {
                        f.hideFlags = HideFlags.HideAndDontSave;
                        KoreanFont = f;
                        OtogiCdnStore.Log?.Msg($"[OTOGI-FONT] Loaded bundled NotoSansKR font: {bundledPath}");
                        return;
                    }
                }

                string[] osCandidates =
                {
                    "Noto Sans CJK KR",
                    "NotoSansCJK-Regular",
                    "SamsungKorean",
                    "Droid Sans Fallback",
                    "Roboto"
                };
                var osFont = Font.CreateDynamicFontFromOSFont(osCandidates, 32);
                if (osFont != null)
                {
                    osFont.hideFlags = HideFlags.HideAndDontSave;
                    KoreanFont = osFont;
                    OtogiCdnStore.Log?.Msg($"[OTOGI-FONT] Loaded OS Korean font: {osFont.name}");
                    return;
                }

                var paths = Font.GetPathsToOSFonts();
                if (paths != null)
                {
                    foreach (var p in paths)
                    {
                        if (string.IsNullOrEmpty(p)) continue;
                        if (p.IndexOf("KR", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            p.IndexOf("Korean", StringComparison.OrdinalIgnoreCase) >= 0 ||
                            p.IndexOf("CJK", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            var f = TryCreateFontFromPath(p);
                            if (f != null)
                            {
                                f.hideFlags = HideFlags.HideAndDontSave;
                                KoreanFont = f;
                                OtogiCdnStore.Log?.Msg($"[OTOGI-FONT] Loaded OS font from path: {p}");
                                return;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-FONT] Font init error: {ex.Message}");
            }
        }

        private static Font TryCreateFontFromPath(string path)
        {
            try
            {
                var f = new Font();
                Font.Internal_CreateFontFromPath(f, path);
                return f;
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-FONT] Internal_CreateFontFromPath failed ({path}): {ex.Message}");
                return null;
            }
        }

        public static void EnsureLegacyFont(Text uiText)
        {
            if (uiText == null) return;
            EnsureKoreanFontLoaded();
            if (KoreanFont == null) return;

            try
            {
                if (uiText.font == null || !uiText.font.HasCharacter('가'))
                {
                    uiText.font = KoreanFont;
                }
            }
            catch
            {
                // Ignore destroyed or unsupported Text components
            }
        }
    }

    public static class OtogiUiTextPatch
    {
        private static readonly HashSet<string> LoggedHits = new HashSet<string>(StringComparer.Ordinal);

        public static void Apply(HarmonyLib.Harmony harmony)
        {
            try
            {
                var setText = AccessTools.PropertySetter(typeof(Text), "text");
                if (setText != null)
                {
                    harmony.Patch(setText, prefix: new HarmonyMethod(typeof(OtogiUiTextPatch), nameof(SetTextPrefix)));
                    OtogiCdnStore.Log?.Msg("[OTOGI-UI] Hooked UnityEngine.UI.Text.set_text");
                }

                var onEnable = AccessTools.Method(typeof(Text), "OnEnable");
                if (onEnable != null)
                {
                    harmony.Patch(onEnable, postfix: new HarmonyMethod(typeof(OtogiUiTextPatch), nameof(OnEnablePostfix)));
                    OtogiCdnStore.Log?.Msg("[OTOGI-UI] Hooked UnityEngine.UI.Text.OnEnable");
                }
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Error($"[OTOGI-UI] Harmony apply failed: {ex}");
            }
        }

        public static void RefreshActiveTexts()
        {
            try
            {
                var allTexts = UnityEngine.Object.FindObjectsOfType<Text>(false);
                if (allTexts == null) return;
                int updated = 0;
                for (int i = 0; i < allTexts.Length; i++)
                {
                    var t = allTexts[i];
                    if (t == null) continue;
                    string cur = t.text;
                    if (string.IsNullOrEmpty(cur)) continue;
                    if (OtogiCdnStore.ContainsHangul(cur) && !OtogiCdnStore.ContainsJapanese(cur))
                    {
                        OtogiFontPatch.EnsureLegacyFont(t);
                        continue;
                    }
                    if (OtogiCdnStore.TryTranslate(cur, out var ko))
                    {
                        t.text = ko;
                        OtogiFontPatch.EnsureLegacyFont(t);
                        updated++;
                    }
                    else if (OtogiCdnStore.ContainsJapanese(cur))
                    {
                        OtogiCdnStore.RecordUntranslated(cur, SafeObjName(t));
                    }
                }
                if (updated > 0)
                    OtogiCdnStore.Log?.Msg($"[OTOGI-UI] Refreshed {updated} active UI.Text components.");
            }
            catch (Exception ex)
            {
                OtogiCdnStore.Log?.Warning($"[OTOGI-UI] RefreshActiveTexts error: {ex.Message}");
            }
        }

        private static bool IsPureKorean(string s)
        {
            return OtogiCdnStore.ContainsHangul(s) && !OtogiCdnStore.ContainsJapanese(s);
        }

        private static void SetTextPrefix(Text __instance, ref string value)
        {
            try
            {
                if (string.IsNullOrEmpty(value)) return;
                if (IsPureKorean(value))
                {
                    OtogiFontPatch.EnsureLegacyFont(__instance);
                    return;
                }

                if (OtogiCdnStore.TryTranslate(value, out var ko))
                {
                    LogHit("set_text", value, ko);
                    value = ko;
                    if (OtogiCdnStore.ContainsHangul(value))
                        OtogiFontPatch.EnsureLegacyFont(__instance);
                }
                else if (OtogiCdnStore.ContainsJapanese(value))
                {
                    OtogiCdnStore.RecordUntranslated(value, SafeObjName(__instance));
                }
            }
            catch
            {
                // Keep UI safe
            }
        }

        private static void OnEnablePostfix(Text __instance)
        {
            try
            {
                if (__instance == null) return;
                string cur = __instance.text;
                if (string.IsNullOrEmpty(cur)) return;

                if (!IsPureKorean(cur))
                {
                    if (OtogiCdnStore.TryTranslate(cur, out var ko))
                    {
                        LogHit("OnEnable", cur, ko);
                        __instance.text = ko;
                        cur = ko;
                    }
                    else if (OtogiCdnStore.ContainsJapanese(cur))
                    {
                        OtogiCdnStore.RecordUntranslated(cur, SafeObjName(__instance));
                    }
                }

                if (OtogiCdnStore.ContainsHangul(cur))
                    OtogiFontPatch.EnsureLegacyFont(__instance);
            }
            catch
            {
                // Keep UI safe
            }
        }

        private static string SafeObjName(Text t)
        {
            try
            {
                if (t == null || t.gameObject == null) return "";
                var p = t.transform?.parent;
                return p != null ? $"{p.name}/{t.gameObject.name}" : t.gameObject.name;
            }
            catch
            {
                return "";
            }
        }

        private static void LogHit(string src, string jp, string ko)
        {
            int max = OtogiCdnStore.Config?.MaxDebugLogs ?? 150;
            if (LoggedHits.Count >= max || !LoggedHits.Add(jp)) return;
            OtogiCdnStore.Log?.Msg($"[OTOGI-UI] ({src}) \"{jp.Replace("\n", "\\n")}\" -> \"{ko.Replace("\n", "\\n")}\"");
        }
    }
}
