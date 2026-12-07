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
        public bool LogUntranslatedUi { get; set; } = true;
        public int MaxDebugLogs { get; set; } = 150;
    }

    internal sealed class CompiledTemplate
    {
        public Regex Pattern;
        public string KoFormat;
        public int ArgCount;
    }

    public static class OtogiCdnStore
    {
        public static MelonLogger.Instance Log;
        public static OtogiConfig Config = new OtogiConfig();
        public static string ModDataDir { get; private set; }
        public static string CdnCacheDir { get; private set; }
        public static string FontFilePath => Path.Combine(CdnCacheDir ?? "", "fonts", "NotoSansKR-Regular.ttf");

        private static readonly HttpClient Http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object DictLock = new object();

        private static Dictionary<string, string> _uiExact = new Dictionary<string, string>(StringComparer.Ordinal);
        private static Dictionary<string, string> _masterExact = new Dictionary<string, string>(StringComparer.Ordinal);
        private static Dictionary<string, string> _namesExact = new Dictionary<string, string>(StringComparer.Ordinal);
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
            _untranslatedLogPath = Path.Combine(ModDataDir, "untranslated_ui.jsonl");

            Directory.CreateDirectory(ModDataDir);
            Directory.CreateDirectory(CdnCacheDir);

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
                    File.WriteAllText(cfgPath, JsonSerializer.Serialize(Config, opts), Encoding.UTF8);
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
            var templates = CompileFormatTemplates(ui);

            lock (DictLock)
            {
                _uiExact = ui;
                _masterExact = master;
                _namesExact = names;
                _formatTemplates = templates;
            }

            Log?.Msg($"[OTOGI-CDN] Loaded local dictionaries: ui={ui.Count}, templates={templates.Count}, master={master.Count}, names={names.Count}");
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

                // Skip complex format specifiers like {0:MM月dd日} to avoid overly broad regexes
                bool hasComplexSpec = false;
                foreach (Match m in matches)
                {
                    if (m.Value.Contains(':')) { hasComplexSpec = true; break; }
                }
                if (hasComplexSpec) continue;

                try
                {
                    var sb = new StringBuilder("^");
                    var literalParts = new StringBuilder();
                    int lastIdx = 0;
                    var groupOrder = new List<int>();
                    foreach (Match m in matches)
                    {
                        string lit = jp.Substring(lastIdx, m.Index - lastIdx);
                        literalParts.Append(lit);
                        sb.Append(Regex.Escape(lit));
                        int argIdx = int.Parse(m.Groups[1].Value);
                        groupOrder.Add(argIdx);
                        sb.Append("([^\r\n]{1,64}?)");
                        lastIdx = m.Index + m.Length;
                    }
                    string tail = jp.Substring(lastIdx);
                    literalParts.Append(tail);
                    sb.Append(Regex.Escape(tail));
                    sb.Append("$");

                    string outsideLiterals = literalParts.ToString();
                    // Require meaningful Japanese literal anchors outside placeholders so regex can NEVER match arbitrary ASCII/numbers
                    if (outsideLiterals.Trim().Length < 2 || !ContainsJapanese(outsideLiterals))
                        continue;

                    var rx = new Regex(sb.ToString(), RegexOptions.Compiled | RegexOptions.Singleline);
                    list.Add(new CompiledTemplate
                    {
                        Pattern = rx,
                        KoFormat = ko,
                        ArgCount = groupOrder.Count
                    });
                }
                catch
                {
                    // Skip malformed regex templates safely
                }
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
                    foreach (string key in new[] { "ui", "ui_templates", "master", "names" })
                    {
                        if (coreObj.TryGetProperty(key, out var item))
                        {
                            if (await EnsureCdnFileAsync(baseUrl, item).ConfigureAwait(false))
                                anyChanged = true;
                        }
                    }
                }

                if (root.TryGetProperty("font", out var fontObj) && fontObj.ValueKind == JsonValueKind.Object)
                {
                    if (await EnsureCdnFileAsync(baseUrl, fontObj).ConfigureAwait(false))
                        anyChanged = true;
                }

                string localManifest = Path.Combine(CdnCacheDir, "manifest.json");
                File.WriteAllText(localManifest, rawManifest, Encoding.UTF8);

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

                // Trimmed lookup preserving outer whitespace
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

                // Dynamic string.Format template match (only when input actually contains Japanese)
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
                                // Also translate captured inner token if known (e.g. item/chara name)
                                if (_uiExact.TryGetValue(cap, out var capKo) || _namesExact.TryGetValue(cap, out capKo) || _masterExact.TryGetValue(cap, out capKo))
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

        public static void RecordUntranslated(string text, string objectPath)
        {
            if (!Config.LogUntranslatedUi || string.IsNullOrEmpty(text)) return;
            if (!ContainsJapanese(text)) return;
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
                    File.AppendAllText(_untranslatedLogPath, line + "\n", Encoding.UTF8);
                }
            }
            catch
            {
                // Non-critical diagnostic log
            }
        }
    }
}
