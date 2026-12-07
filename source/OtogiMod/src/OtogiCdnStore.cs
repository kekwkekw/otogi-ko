using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using MelonLoader;
using MelonLoader.Utils;

namespace OtogiMod
{
    public sealed class OtogiConfig
    {
        public string CdnBaseUrl { get; set; } = "https://raw.githubusercontent.com/kekwkekw/otogi-ko/main";
        public bool EnableOnlineSync { get; set; } = true;
        public bool EnableUiTranslation { get; set; } = true;
        public bool EnableMasterTranslation { get; set; } = true;
        public bool EnableScenarioTranslation { get; set; } = true;
        public bool EnablePassiveScenarioCapture { get; set; } = true;
        public bool LogUntranslatedUi { get; set; } = true;
        public int MaxDebugLogs { get; set; } = 150;
    }

    internal sealed class CompiledTemplate
    {
        public Regex Pattern;
        public string KoFormat;
    }

    public static class OtogiCdnStore
    {
        public static MelonLogger.Instance Log;
        public static OtogiConfig Config = new OtogiConfig();
        public static string ModDataDir { get; private set; }
        public static string CdnCacheDir { get; private set; }
        public static string CapturedScenariosDir { get; private set; }
        public static string FontFilePath => Path.Combine(CdnCacheDir ?? "", "fonts", "NotoSansKR-Regular.ttf");

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);
        private static readonly object DictLock = new object();

        private static Dictionary<string, string> _uiExact = new Dictionary<string, string>(StringComparer.Ordinal);
        private static Dictionary<string, string> _masterExact = new Dictionary<string, string>(StringComparer.Ordinal);
        private static Dictionary<string, string> _namesExact = new Dictionary<string, string>(StringComparer.Ordinal);
        private static Dictionary<string, string> _scenarioBySrcHash = new Dictionary<string, string>(StringComparer.Ordinal);
        private static List<CompiledTemplate> _formatTemplates = new List<CompiledTemplate>();

        private static readonly ConcurrentDictionary<string, byte> SeenUntranslated = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private static readonly object UntrLogLock = new object();
        private static string _untranslatedLogPath;

        private static readonly Regex PlaceholderRx = new Regex(@"\{(\d+)(?::[^}]*)?\}", RegexOptions.Compiled);

        public static event Action OnDictionariesUpdated;

        public static void Initialize(MelonLogger.Instance logger)
        {
            Log = logger;
            ModDataDir = Path.Combine(MelonEnvironment.UserDataDirectory, "OtogiMod");
            CdnCacheDir = Path.Combine(ModDataDir, "cdn");
            CapturedScenariosDir = Path.Combine(ModDataDir, "captured_scenarios");
            _untranslatedLogPath = Path.Combine(ModDataDir, "untranslated_ui.jsonl");

            Directory.CreateDirectory(ModDataDir);
            Directory.CreateDirectory(CdnCacheDir);
            Directory.CreateDirectory(CapturedScenariosDir);

            LoadOrCreateConfig();
            LoadLocalDictionaries();

            if (Config.EnableOnlineSync && !string.IsNullOrWhiteSpace(Config.CdnBaseUrl))
            {
                Task.Run(SyncFromCdnAsync);
            }
        }

        private static void LoadOrCreateConfig()
        {
            string cfgPath = Path.Combine(ModDataDir, "config.json");
            try
            {
                if (File.Exists(cfgPath))
                {
                    var loaded = JsonSerializer.Deserialize<OtogiConfig>(File.ReadAllText(cfgPath, Encoding.UTF8));
                    if (loaded != null) Config = loaded;
                }
                else
                {
                    var opts = new JsonSerializerOptions { WriteIndented = true };
                    File.WriteAllText(cfgPath, JsonSerializer.Serialize(Config, opts), Utf8NoBom);
                }
            }
            catch (Exception ex)
            {
                Log?.Warning($"[OTOGI-CFG] Failed to load config.json: {ex.Message}");
            }
        }

        public static void LoadLocalDictionaries()
        {
            var ui = LoadStringDict(Path.Combine(CdnCacheDir, "translations", "ko", "ui.json"));
            var master = LoadStringDict(Path.Combine(CdnCacheDir, "translations", "ko", "master.json"));
            var names = LoadStringDict(Path.Combine(CdnCacheDir, "translations", "ko", "names.json"));
            var explicitPatterns = LoadExplicitPatterns(Path.Combine(CdnCacheDir, "translations", "ko", "ui_templates.json"));
            var autoTemplates = CompileFormatTemplates(ui);
            explicitPatterns.AddRange(autoTemplates);
            var scenarioHashes = LoadScenarioHashDict(Path.Combine(CdnCacheDir, "translations", "ko", "scenarios"));

            lock (DictLock)
            {
                _uiExact = ui;
                _masterExact = master;
                _namesExact = names;
                _formatTemplates = explicitPatterns;
                _scenarioBySrcHash = scenarioHashes;
            }

            Log?.Msg($"[OTOGI-CDN] Loaded dictionaries: ui={ui.Count}, templates={explicitPatterns.Count}, master={master.Count}, names={names.Count}, scenarios={scenarioHashes.Count}");
        }

        private static Dictionary<string, string> LoadStringDict(string path)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!File.Exists(path)) return dict;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (doc.RootElement.ValueKind != JsonValueKind.Object) return dict;
                foreach (var prop in doc.RootElement.EnumerateObject())
                {
                    if (prop.Value.ValueKind == JsonValueKind.String)
                    {
                        string val = prop.Value.GetString();
                        if (!string.IsNullOrEmpty(prop.Name) && !string.IsNullOrEmpty(val))
                        {
                            dict[prop.Name] = val;
                            string norm = prop.Name.Replace("\r\n", "\n");
                            if (!dict.ContainsKey(norm))
                                dict[norm] = val.Replace("\r\n", "\n");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log?.Warning($"[OTOGI-CDN] Failed reading {path}: {ex.Message}");
            }
            return dict;
        }

        private static List<CompiledTemplate> LoadExplicitPatterns(string path)
        {
            var list = new List<CompiledTemplate>();
            if (!File.Exists(path)) return list;
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path, Encoding.UTF8));
                if (!doc.RootElement.TryGetProperty("patterns", out var arr) || arr.ValueKind != JsonValueKind.Array)
                    return list;
                foreach (var el in arr.EnumerateArray())
                {
                    string rxStr = el.TryGetProperty("source_regex", out var r) ? r.GetString() : null;
                    string koFmt = el.TryGetProperty("ko_format", out var k) ? k.GetString() : null;
                    if (string.IsNullOrEmpty(rxStr) || string.IsNullOrEmpty(koFmt)) continue;
                    try
                    {
                        list.Add(new CompiledTemplate
                        {
                            Pattern = new Regex(rxStr, RegexOptions.Compiled | RegexOptions.Singleline),
                            KoFormat = koFmt
                        });
                    }
                    catch { }
                }
            }
            catch (Exception ex)
            {
                Log?.Warning($"[OTOGI-CDN] Failed reading patterns {path}: {ex.Message}");
            }
            return list;
        }

        private static Dictionary<string, string> LoadScenarioHashDict(string scenariosRoot)
        {
            var dict = new Dictionary<string, string>(StringComparer.Ordinal);
            if (!Directory.Exists(scenariosRoot)) return dict;
            try
            {
                foreach (var file in Directory.GetFiles(scenariosRoot, "*.json", SearchOption.AllDirectories))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(File.ReadAllText(file, Encoding.UTF8));
                        if (!doc.RootElement.TryGetProperty("lines", out var linesObj) || linesObj.ValueKind != JsonValueKind.Object)
                            continue;
                        foreach (var prop in linesObj.EnumerateObject())
                        {
                            var v = prop.Value;
                            string sh = v.TryGetProperty("src_hash", out var shEl) ? shEl.GetString() : null;
                            string ko = v.TryGetProperty("ko", out var koEl) ? koEl.GetString() : null;
                            if (!string.IsNullOrEmpty(sh) && !string.IsNullOrEmpty(ko))
                                dict[sh] = ko;
                        }
                    }
                    catch { }
                }
            }
            catch { }
            return dict;
        }

        private static List<CompiledTemplate> CompileFormatTemplates(Dictionary<string, string> uiDict)
        {
            var list = new List<CompiledTemplate>();
            foreach (var kv in uiDict)
            {
                string jp = kv.Key;
                string ko = kv.Value;
                if (!jp.Contains("{0}")) continue;
                if (jp.Length < 4 || jp.Length > 260) continue;

                var matches = PlaceholderRx.Matches(jp);
                if (matches.Count == 0 || matches.Count > 4) continue;

                bool hasComplexSpec = false;
                foreach (Match m in matches)
                {
                    if (m.Value.Contains(':')) { hasComplexSpec = true; break; }
                }
                if (hasComplexSpec) continue;

                try
                {
                    var literalParts = new StringBuilder();
                    int lastIdx = 0;
                    foreach (Match m in matches)
                    {
                        literalParts.Append(jp.Substring(lastIdx, m.Index - lastIdx));
                        lastIdx = m.Index + m.Length;
                    }
                    literalParts.Append(jp.Substring(lastIdx));

                    string outsideLiterals = literalParts.ToString();
                    string trimmedLit = outsideLiterals.Trim();
                    if (trimmedLit.Length < 2 || !ContainsJapanese(trimmedLit))
                        continue;

                    // Short literals (<= 3 chars, e.g. "記憶{0}", "セット{0}", "{0}位") must only capture numbers/alnum
                    // so they never hijack prose like "記憶に残る傷" -> "기억 に残る傷".
                    string captureGroup = trimmedLit.Length <= 3 ? "([0-9,./+-]+)" : "([^\r\n]{1,64}?)";

                    var sb = new StringBuilder("^");
                    lastIdx = 0;
                    foreach (Match m in matches)
                    {
                        string lit = jp.Substring(lastIdx, m.Index - lastIdx);
                        sb.Append(Regex.Escape(lit));
                        sb.Append(captureGroup);
                        lastIdx = m.Index + m.Length;
                    }
                    sb.Append(Regex.Escape(jp.Substring(lastIdx)));
                    sb.Append("$");

                    var rx = new Regex(sb.ToString(), RegexOptions.Compiled | RegexOptions.Singleline);
                    list.Add(new CompiledTemplate
                    {
                        Pattern = rx,
                        KoFormat = ko
                    });
                }
                catch { }
            }

            list.Sort((a, b) => b.KoFormat.Length.CompareTo(a.KoFormat.Length));
            return list;
        }

        private static async Task SyncFromCdnAsync()
        {
            string baseUrl = Config.CdnBaseUrl.TrimEnd('/');
            string manifestUrl = $"{baseUrl}/manifest.json";
            try
            {
                Log?.Msg($"[OTOGI-CDN] Checking manifest: {manifestUrl}");
                string rawManifest = await Http.GetStringAsync(manifestUrl).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(rawManifest);
                var root = doc.RootElement;

                bool anyChanged = false;

                if (root.TryGetProperty("core", out var coreObj) && coreObj.ValueKind == JsonValueKind.Object)
                {
                    foreach (string key in new[] { "ui", "ui_templates", "master", "names", "scenario_index" })
                    {
                        if (coreObj.TryGetProperty(key, out var item))
                        {
                            if (await EnsureCdnFileAsync(baseUrl, item).ConfigureAwait(false))
                                anyChanged = true;
                        }
                    }
                }

                // Sync individual scenario files listed in scenario_index.json if present
                string scIdxPath = Path.Combine(CdnCacheDir, "translations", "ko", "scenario_index.json");
                if (File.Exists(scIdxPath))
                {
                    try
                    {
                        using var scDoc = JsonDocument.Parse(File.ReadAllText(scIdxPath, Encoding.UTF8));
                        if (scDoc.RootElement.ValueKind == JsonValueKind.Object)
                        {
                            foreach (var prop in scDoc.RootElement.EnumerateObject())
                            {
                                if (await EnsureCdnFileAsync(baseUrl, prop.Value).ConfigureAwait(false))
                                    anyChanged = true;
                            }
                        }
                    }
                    catch { }
                }

                if (root.TryGetProperty("font", out var fontObj) && fontObj.ValueKind == JsonValueKind.Object)
                {
                    if (await EnsureCdnFileAsync(baseUrl, fontObj).ConfigureAwait(false))
                        anyChanged = true;
                }

                string localManifest = Path.Combine(CdnCacheDir, "manifest.json");
                File.WriteAllText(localManifest, rawManifest, Utf8NoBom);

                if (anyChanged)
                {
                    LoadLocalDictionaries();
                    OnDictionariesUpdated?.Invoke();
                    Log?.Msg("[OTOGI-CDN] Online CDN sync updated local cache.");
                }
                else
                {
                    Log?.Msg("[OTOGI-CDN] Local cache is already up to date.");
                }
            }
            catch (Exception ex)
            {
                Log?.Warning($"[OTOGI-CDN] Online sync skipped (using local cache): {ex.Message}");
            }
        }

        private static async Task<bool> EnsureCdnFileAsync(string baseUrl, JsonElement item)
        {
            if (!item.TryGetProperty("path", out var pathEl)) return false;
            string relPath = pathEl.GetString();
            string expectedSha = item.TryGetProperty("sha256", out var shaEl) ? shaEl.GetString() : null;
            if (string.IsNullOrEmpty(relPath)) return false;

            string localPath = Path.Combine(CdnCacheDir, relPath.Replace('/', Path.DirectorySeparatorChar));
            if (File.Exists(localPath) && !string.IsNullOrEmpty(expectedSha))
            {
                if (string.Equals(ComputeFileSha256(localPath), expectedSha, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            string url = $"{baseUrl}/{relPath.TrimStart('/')}";
            byte[] bytes = await Http.GetByteArrayAsync(url).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(expectedSha))
            {
                string actualSha = ComputeBytesSha256(bytes);
                if (!string.Equals(actualSha, expectedSha, StringComparison.OrdinalIgnoreCase))
                {
                    Log?.Warning($"[OTOGI-CDN] Checksum mismatch for {relPath}, skipping.");
                    return false;
                }
            }

            Directory.CreateDirectory(Path.GetDirectoryName(localPath));
            File.WriteAllBytes(localPath, bytes);
            Log?.Msg($"[OTOGI-CDN] Downloaded {relPath} ({bytes.Length} bytes)");
            return true;
        }

        private static string ComputeFileSha256(string path)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(path);
            return Convert.ToHexString(sha.ComputeHash(fs)).ToLowerInvariant();
        }

        private static string ComputeBytesSha256(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return Convert.ToHexString(sha.ComputeHash(bytes)).ToLowerInvariant();
        }

        public static string Sha256Short16(string text)
        {
            using var sha = SHA256.Create();
            byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(text ?? ""));
            return Convert.ToHexString(hash).ToLowerInvariant().Substring(0, 16);
        }

        public static bool ContainsHangul(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= '\uAC00' && c <= '\uD7A3') || (c >= '\u1100' && c <= '\u11FF') || (c >= '\u3130' && c <= '\u318F'))
                    return true;
            }
            return false;
        }

        public static bool ContainsJapanese(string s)
        {
            if (string.IsNullOrEmpty(s)) return false;
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if ((c >= '\u3040' && c <= '\u309F') || (c >= '\u30A0' && c <= '\u30FF') || (c >= '\u4E00' && c <= '\u9FFF'))
                    return true;
            }
            return false;
        }

        public static bool TryTranslateScenarioLine(string rawLine, out string koLine)
        {
            koLine = null;
            if (!Config.EnableScenarioTranslation || string.IsNullOrEmpty(rawLine)) return false;
            string norm = rawLine.Replace("\r\n", "\n");
            string h16 = Sha256Short16(norm);
            lock (DictLock)
            {
                if (_scenarioBySrcHash.TryGetValue(h16, out koLine))
                    return true;
                if (_uiExact.TryGetValue(norm, out koLine))
                    return true;
            }
            return false;
        }

        public static bool TryTranslateName(string rawName, out string koName)
        {
            koName = null;
            if (string.IsNullOrEmpty(rawName)) return false;
            string norm = rawName.Trim();
            lock (DictLock)
            {
                if (_namesExact.TryGetValue(norm, out koName))
                    return true;
                if (_uiExact.TryGetValue(norm, out koName))
                    return true;
                if (_masterExact.TryGetValue(norm, out koName))
                    return true;
            }
            return false;
        }

        public static bool TryTranslate(string raw, out string translated)
        {
            translated = null;
            if (string.IsNullOrEmpty(raw)) return false;

            string norm = raw.Replace("\r\n", "\n");
            lock (DictLock)
            {
                if (Config.EnableUiTranslation && _uiExact.TryGetValue(norm, out translated))
                    return true;
                if (Config.EnableMasterTranslation)
                {
                    if (_masterExact.TryGetValue(norm, out translated))
                        return true;
                    if (_namesExact.TryGetValue(norm, out translated))
                        return true;
                }

                string trimmed = norm.Trim();
                if (trimmed.Length > 0 && trimmed.Length != norm.Length)
                {
                    string hit = null;
                    if (Config.EnableUiTranslation && _uiExact.TryGetValue(trimmed, out hit)) { }
                    else if (Config.EnableMasterTranslation && (_masterExact.TryGetValue(trimmed, out hit) || _namesExact.TryGetValue(trimmed, out hit))) { }

                    if (hit != null)
                    {
                        int lead = norm.IndexOf(trimmed, StringComparison.Ordinal);
                        string prefix = lead > 0 ? norm.Substring(0, lead) : "";
                        string suffix = (lead + trimmed.Length < norm.Length) ? norm.Substring(lead + trimmed.Length) : "";
                        translated = prefix + hit + suffix;
                        return true;
                    }
                }

                // Line-wrap fallback for short icon labels (e.g. wrapped skill/item names like "アブ\nソルート\nヴォイス")
                if (norm.Length <= 40 && norm.IndexOf('\n') >= 0 && ContainsJapanese(norm))
                {
                    string flat = norm.Replace("\n", "").Trim();
                    if (flat.Length > 0)
                    {
                        if (Config.EnableUiTranslation && _uiExact.TryGetValue(flat, out translated))
                            return true;
                        if (Config.EnableMasterTranslation && (_masterExact.TryGetValue(flat, out translated) || _namesExact.TryGetValue(flat, out translated)))
                            return true;
                    }
                }

                // Truncated character name fallback (e.g. "マウラ真鯉ve..", "ノア花嫁202..")
                if (Config.EnableMasterTranslation && norm.EndsWith("..", StringComparison.Ordinal) && norm.Length >= 5 && norm.Length <= 24 && _namesExact.Count > 0)
                {
                    string pref = norm.Substring(0, norm.Length - 2);
                    if (pref.Length >= 3 && ContainsJapanese(pref))
                    {
                        foreach (var kv in _namesExact)
                        {
                            if (kv.Key.StartsWith(pref, StringComparison.Ordinal))
                            {
                                translated = kv.Value;
                                return true;
                            }
                        }
                    }
                }

                if (Config.EnableUiTranslation && _formatTemplates.Count > 0 && norm.Length <= 260 && ContainsJapanese(norm))
                {
                    for (int i = 0; i < _formatTemplates.Count; i++)
                    {
                        var tpl = _formatTemplates[i];
                        var m = tpl.Pattern.Match(norm);
                        if (m.Success)
                        {
                            string res = tpl.KoFormat;
                            for (int g = 1; g < m.Groups.Count; g++)
                            {
                                string cap = m.Groups[g].Value;
                                string capTrim = cap.Trim();
                                if (_uiExact.TryGetValue(capTrim, out var capKo) || _namesExact.TryGetValue(capTrim, out capKo) || _masterExact.TryGetValue(capTrim, out capKo))
                                    cap = capKo;
                                res = res.Replace("{" + (g - 1) + "}", cap);
                            }
                            translated = res;
                            return true;
                        }
                    }
                }
            }

            return false;
        }

        public static void SaveCapturedScenarioJson(string kind, string id, string rawJson)
        {
            if (!Config.EnablePassiveScenarioCapture || string.IsNullOrEmpty(rawJson)) return;
            try
            {
                string safeId = Regex.Replace(id ?? "unknown", @"[^a-zA-Z0-9_-]", "_");
                string dir = Path.Combine(CapturedScenariosDir, kind);
                Directory.CreateDirectory(dir);
                string outPath = Path.Combine(dir, $"{safeId}.json");
                if (!File.Exists(outPath))
                {
                    File.WriteAllText(outPath, rawJson, Utf8NoBom);
                    Log?.Msg($"[OTOGI-CAPTURE] Saved {kind}/{safeId}.json ({rawJson.Length} chars)");
                }
            }
            catch (Exception ex)
            {
                Log?.Warning($"[OTOGI-CAPTURE] Failed saving {kind}/{id}: {ex.Message}");
            }
        }

        public static void RecordUntranslated(string text, string objectPath)
        {
            if (!Config.LogUntranslatedUi || string.IsNullOrEmpty(text)) return;
            if (!ContainsJapanese(text)) return;
            // Skip already-partially-translated strings or lines containing Korean player nicknames
            if (ContainsHangul(text)) return;
            // Suppress 1-by-1 typewriter substrings and other players' helper nicknames
            if (!string.IsNullOrEmpty(objectPath) &&
                (objectPath.Contains("CharacterText") ||
                 (objectPath.Contains("MessageText") && objectPath.Contains("Still")) ||
                 objectPath.Contains("HeplerParts/NameLabel") ||
                 objectPath.Contains("HelperParts/NameLabel")))
            {
                return;
            }

            string norm = text.Replace("\r\n", "\n");
            if (!SeenUntranslated.TryAdd(norm, 1)) return;

            try
            {
                string line = JsonSerializer.Serialize(new
                {
                    jp = norm,
                    obj = objectPath ?? "",
                    ts = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ")
                });
                lock (UntrLogLock)
                {
                    File.AppendAllText(_untranslatedLogPath, line + "\n", Utf8NoBom);
                }
            }
            catch { }
        }
    }
}
