// uModUpdateMonitor - manual uMod plugin update checker for Rust/Oxide.
// Checks uMod's documented per-plugin JSON endpoint and direct .cs download URL.
// Validated downloads are written to oxide/plugins, where Oxide may load them automatically.
using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Newtonsoft.Json.Linq;
using Oxide.Core;
using Oxide.Core.Libraries;
using Oxide.Core.Plugins;
using UnityEngine.Networking;

namespace Oxide.Plugins
{
    [Info("uMod Update Monitor", "Codex", "1.0.0")]
    [Description("Checks uMod for plugin updates and downloads validated source files to the plugins directory.")]
    public class uModUpdateMonitor : RustPlugin
    {
        private const string PermCheck = "umodupdatemonitor.check";
        private const string PermDownload = "umodupdatemonitor.download";
        private const string PermDownloadAll = "umodupdatemonitor.downloadall";
        private const string PermAdmin = "umodupdatemonitor.admin";
        private Settings config;
        private readonly Dictionary<string, PluginRecord> records = new Dictionary<string, PluginRecord>(StringComparer.OrdinalIgnoreCase);
        private readonly Queue<Plugin> checkQueue = new Queue<Plugin>();
        private readonly Queue<PluginRecord> downloadQueue = new Queue<PluginRecord>();
        private Timer periodicTimer;
        private Timer requestTimer;
        private UnityEngine.Coroutine activeRequest;
        private bool busy;
        private bool bulkConfirmationPending;
        private double bulkConfirmationExpires;
        private double nextRequestAllowedAt;
        private double rateLimitUntil;
        private bool unloading;

        private class Settings
        {
            public bool AutomaticChecks = true;
            public bool CheckOnStartup = false;
            public int CheckIntervalMinutes = 60;
            public float RequestSpacingSeconds = 2f;
            public float RequestTimeoutSeconds = 20f;
            public float RateLimitCooldownSeconds = 60f;
            public int RetryAttempts = 3;
            public float RetryDelaySeconds = 5f;
            public bool VerifyFileHashes = true;
            public int MaximumDownloadBytes = 2097152;
            public bool ManualDownloadsEnabled = true;
            public bool RequireBulkConfirmation = true;
            public bool LogCheckResults = true;
            public string CheckLogFile = "uModUpdateMonitor-checks.log";
            public List<string> IgnorePlugins = new List<string>();
        }

        private class PluginRecord
        {
            public string Name;
            public string InstalledVersion;
            public string LatestVersion;
            public string Slug;
            public string FileName;
            public bool HasUpdate;
            public bool MetadataAvailable;
            public string MetadataIssue;
            public string LatestChecksum;
            public bool HashChecked;
            public bool HashMatches;
            public string HashIssue;
        }

        protected override void LoadDefaultConfig() { config = new Settings(); SaveConfig(); }
        protected override void LoadConfig()
        {
            base.LoadConfig();
            bool changed = false;
            try
            {
                JObject saved = Config.ReadObject<JObject>();
                if (saved == null) throw new Exception("Empty configuration");
                JObject defaults = JObject.FromObject(new Settings());
                foreach (JProperty property in defaults.Properties())
                {
                    if (saved.Property(property.Name) == null)
                    {
                        saved[property.Name] = property.Value.DeepClone();
                        changed = true;
                    }
                }
                config = saved.ToObject<Settings>();
                if (config == null) throw new Exception("Empty configuration");
            }
            catch
            {
                PrintWarning("Invalid config; writing safe defaults.");
                config = new Settings();
                changed = true;
            }

            int checkInterval = Math.Max(5, config.CheckIntervalMinutes);
            float spacing = Math.Max(1f, config.RequestSpacingSeconds);
            float timeout = Math.Max(5f, config.RequestTimeoutSeconds);
            float cooldown = Math.Max(1f, config.RateLimitCooldownSeconds);
            int attempts = Math.Max(1, Math.Min(10, config.RetryAttempts));
            float retryDelay = Math.Max(0.5f, config.RetryDelaySeconds);
            int maxBytes = Math.Max(32768, config.MaximumDownloadBytes);
            string logFile = Path.GetFileName(string.IsNullOrWhiteSpace(config.CheckLogFile) ? "uModUpdateMonitor-checks.log" : config.CheckLogFile);
            if (checkInterval != config.CheckIntervalMinutes || spacing != config.RequestSpacingSeconds || timeout != config.RequestTimeoutSeconds || cooldown != config.RateLimitCooldownSeconds || attempts != config.RetryAttempts || retryDelay != config.RetryDelaySeconds || maxBytes != config.MaximumDownloadBytes || logFile != config.CheckLogFile) changed = true;
            config.CheckIntervalMinutes = checkInterval;
            config.RequestSpacingSeconds = spacing;
            config.RequestTimeoutSeconds = timeout;
            config.RateLimitCooldownSeconds = cooldown;
            config.RetryAttempts = attempts;
            config.RetryDelaySeconds = retryDelay;
            config.MaximumDownloadBytes = maxBytes;
            config.CheckLogFile = logFile;
            if (changed) SaveConfig();
        }
        protected override void SaveConfig() { Config.WriteObject(config, true); }

        private void Init()
        {
            permission.RegisterPermission(PermCheck, this);
            permission.RegisterPermission(PermDownload, this);
            permission.RegisterPermission(PermDownloadAll, this);
            permission.RegisterPermission(PermAdmin, this);
            cmd.AddChatCommand("umodupdates", this, nameof(ChatCommand));
            cmd.AddConsoleCommand("umodupdates", this, nameof(ConsoleCommand));
        }

        private void OnServerInitialized()
        {
            if (config.AutomaticChecks)
                periodicTimer = timer.Every(config.CheckIntervalMinutes * 60f, () => StartCheck(null, false));
            if (config.CheckOnStartup)
                timer.Once(10f, () => StartCheck(null, false));
        }

        private void Unload()
        {
            unloading = true;
            periodicTimer?.Destroy(); requestTimer?.Destroy();
            if (activeRequest != null && ServerMgr.Instance != null) ServerMgr.Instance.StopCoroutine(activeRequest);
            checkQueue.Clear(); downloadQueue.Clear();
        }

        private void ChatCommand(BasePlayer player, string command, string[] args) { HandleCommand(player, args); }
        private void ConsoleCommand(ConsoleSystem.Arg arg)
        {
            // ConsoleSystem.Arg has no Player() accessor on several Rust/Oxide builds.
            // The issuing in-game/RCON player is available through the connection; null means server console.
            BasePlayer caller = arg != null && arg.Connection != null ? arg.Connection.player as BasePlayer : null;
            string[] commandArgs = new string[0];
            if (arg != null && arg.Args != null)
                commandArgs = arg.Args.Select(value => value.ToString()).ToArray();
            HandleCommand(caller, commandArgs);
        }

        private bool Allowed(BasePlayer player)
        {
            // Command output can include installed plugin names and update details, so keep
            // all player-facing monitor actions behind the dedicated admin permission.
            return player == null || player.IsAdmin || permission.UserHasPermission(player.UserIDString, PermAdmin);
        }
        private void Reply(BasePlayer player, string message)
        {
            if (player != null) SendReply(player, "<color=#8bd3ff>[uMod Updates]</color> " + message);
            else Puts("[uMod Updates] " + message);
        }

        private void HandleCommand(BasePlayer player, string[] args)
        {
            if (args.Length == 0 || args[0].Equals("check", StringComparison.OrdinalIgnoreCase))
            {
                if (!Allowed(player)) { Reply(player, "You need administrator access to use this command."); return; }
                StartCheck(player, true); return;
            }
            if (args[0].Equals("list", StringComparison.OrdinalIgnoreCase))
            {
                if (!Allowed(player)) { Reply(player, "You need administrator access to use this command."); return; }
                ListUpdates(player); return;
            }
            if (args[0].Equals("download", StringComparison.OrdinalIgnoreCase) && args.Length >= 2)
            {
                if (!config.ManualDownloadsEnabled || !Allowed(player)) { Reply(player, "Downloads are disabled or you need administrator access."); return; }
                if (args[1].Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    if (!Allowed(player)) { Reply(player, "You need administrator access to use this command."); return; }
                    if (config.RequireBulkConfirmation && (!bulkConfirmationPending || UnityEngine.Time.realtimeSinceStartup > bulkConfirmationExpires))
                    {
                        bulkConfirmationPending = true; bulkConfirmationExpires = UnityEngine.Time.realtimeSinceStartup + 30f;
                        Reply(player, "This will download every detected update to oxide/plugins. Confirm within 30 seconds with /umodupdates download all confirm."); return;
                    }
                    if (args.Length < 3 || !args[2].Equals("confirm", StringComparison.OrdinalIgnoreCase))
                    { Reply(player, "Confirm with /umodupdates download all confirm."); return; }
                    bulkConfirmationPending = false; QueueAllDownloads(player); return;
                }
                QueueSingleDownload(player, string.Join(" ", args.Skip(1))); return;
            }
            Reply(player, "Commands: /umodupdates [check|list], /umodupdates download <plugin>, /umodupdates download all [confirm]");
        }

        private List<Plugin> InstalledPlugins()
        {
            return plugins.GetAll().Where(p => p != null && p != this).OrderBy(p => p.Name).ToList();
        }

        private void StartCheck(BasePlayer requester, bool announce)
        {
            if (busy) { if (announce) Reply(requester, "A check or download is already running."); return; }
            busy = true; records.Clear(); checkQueue.Clear();
            foreach (Plugin p in InstalledPlugins())
            {
                if (config.IgnorePlugins.Any(x => x.Equals(p.Name, StringComparison.OrdinalIgnoreCase))) continue;
                string file = Path.GetFileName(p.Filename ?? (p.Name + ".cs"));
                records[p.Name] = new PluginRecord { Name = p.Name, InstalledVersion = p.Version.ToString(), Slug = Slugify(p.Name), FileName = file };
                checkQueue.Enqueue(p);
            }
            if (announce) Reply(requester, "Checking " + checkQueue.Count + " installed plugins. Requests are spaced to respect uMod limits.");
            ProcessNextCheck(requester);
        }

        private string Slugify(string name)
        {
            return string.Join("-", (name ?? "").Trim().ToLowerInvariant().Split(new[] { ' ', '-', '_' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private void ProcessNextCheck(BasePlayer requester)
        {
            if (checkQueue.Count == 0)
            {
                busy = false;
                WriteCheckLog();
                ListUpdates(requester);
                return;
            }
            Plugin p = checkQueue.Dequeue();
            PluginRecord rec = records[p.Name];
            List<string> metadataUrls = BuildMetadataUrls(rec);
            RequestMetadata(rec, requester, metadataUrls, 0);
        }

        private List<string> BuildMetadataUrls(PluginRecord rec)
        {
            List<string> names = new List<string>();
            string displayName = TitleCaseName(rec.Name);
            string fileName = TitleCaseName(Path.GetFileNameWithoutExtension(rec.FileName));
            if (!string.IsNullOrWhiteSpace(displayName)) names.Add(displayName);
            if (!string.IsNullOrWhiteSpace(fileName) && !names.Contains(fileName, StringComparer.OrdinalIgnoreCase)) names.Add(fileName);

            List<string> urls = new List<string>();
            foreach (string name in names)
            {
                string escaped = Uri.EscapeDataString(name);
                urls.Add("https://umod.org/plugins/" + escaped + ".json");
                urls.Add("https://assets.umod.org/plugins/" + escaped + ".json");
            }
            return urls;
        }

        private void RequestMetadata(PluginRecord rec, BasePlayer requester, List<string> urls, int index)
        {
            if (index >= urls.Count)
            {
                rec.MetadataIssue = "metadata not found or latest version unavailable";
                PrintWarning("Could not verify " + rec.Name + ": " + rec.MetadataIssue + ". Tried " + urls.Count + " uMod metadata URL(s).");
                ScheduleNextRequest(() => ProcessNextCheck(requester));
                return;
            }

            SendWithRetry(urls[index], (code, body, responseBytes) =>
            {
                if (code >= 200 && code < 300 && !string.IsNullOrEmpty(body))
                {
                    try
                    {
                        JObject json = JObject.Parse(body);
                        string latest = (string)(json["latest_release_version"] ?? json["latest_release_version_formatted"] ?? json.SelectToken("latest_release.version") ?? json["version"] ?? json.SelectToken("release.version"));
                        if (!string.IsNullOrWhiteSpace(latest))
                        {
                            rec.MetadataAvailable = true;
                            rec.LatestVersion = latest.Trim();
                            rec.HasUpdate = CompareVersions(rec.InstalledVersion, rec.LatestVersion) < 0;
                            rec.LatestChecksum = (string)(json["latest_release_version_checksum"] ?? json.SelectToken("latest_release.checksum"));
                            if (config.VerifyFileHashes) VerifyFileHash(rec, requester);
                            else ScheduleNextRequest(() => ProcessNextCheck(requester));
                            return;
                        }
                        rec.MetadataIssue = "metadata had no recognized latest version";
                    }
                    catch (Exception e) { rec.MetadataIssue = "could not parse metadata: " + e.Message; }
                }
                else rec.MetadataIssue = "HTTP " + code;

                RequestMetadata(rec, requester, urls, index + 1);
            });
        }

        private void VerifyFileHash(PluginRecord rec, BasePlayer requester)
        {
            string pluginDirectory = Interface.Oxide.PluginDirectory;
            string localPath = string.IsNullOrWhiteSpace(pluginDirectory) ? null : Path.Combine(pluginDirectory, Path.GetFileName(rec.FileName));
            byte[] localBytes;
            try
            {
                if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath)) throw new FileNotFoundException("Installed plugin source file was not found.");
                localBytes = File.ReadAllBytes(localPath);
            }
            catch (Exception e)
            {
                rec.HashIssue = e.Message;
                ScheduleNextRequest(() => ProcessNextCheck(requester));
                return;
            }

            string checksum = rec.LatestChecksum;
            string algorithm, expected;
            if (TryParseChecksum(checksum, out algorithm, out expected))
            {
                rec.HashChecked = true;
                rec.HashMatches = string.Equals(ComputeHash(localBytes, algorithm), expected, StringComparison.OrdinalIgnoreCase);
                ScheduleNextRequest(() => ProcessNextCheck(requester));
                return;
            }

            string sourceName = TitleCaseName(Path.GetFileNameWithoutExtension(rec.FileName));
            if (string.IsNullOrWhiteSpace(sourceName)) sourceName = TitleCaseName(rec.Name);
            string sourceUrl = "https://umod.org/plugins/" + Uri.EscapeDataString(sourceName) + ".cs";
            SendWithRetry(sourceUrl, (code, body, responseBytes) =>
            {
                if (code < 200 || code >= 300 || string.IsNullOrEmpty(body))
                {
                    rec.HashIssue = "Could not fetch uMod source for comparison (HTTP " + code + ").";
                }
                else if (!LooksLikePlugin(body))
                {
                    rec.HashIssue = "uMod response was not recognizable plugin source.";
                }
                else if (responseBytes == null || responseBytes.Length == 0 || responseBytes.Length > config.MaximumDownloadBytes)
                {
                    rec.HashIssue = "uMod source was empty or exceeded the configured size limit.";
                }
                else
                {
                    rec.HashChecked = true;
                    rec.HashMatches = string.Equals(ComputeHash(localBytes, "SHA256"), ComputeHash(responseBytes, "SHA256"), StringComparison.OrdinalIgnoreCase);
                }
                ScheduleNextRequest(() => ProcessNextCheck(requester));
            });
        }

        private bool TryParseChecksum(string value, out string algorithm, out string checksum)
        {
            algorithm = null;
            checksum = null;
            if (string.IsNullOrWhiteSpace(value)) return false;
            string candidate = value.Trim();
            int colon = candidate.IndexOf(':');
            if (colon >= 0)
            {
                string prefix = candidate.Substring(0, colon).Trim().ToUpperInvariant().Replace("-", "");
                candidate = candidate.Substring(colon + 1).Trim();
                if (prefix == "MD5" || prefix == "SHA1" || prefix == "SHA256") algorithm = prefix;
            }
            if (algorithm == null)
            {
                if (candidate.Length == 32) algorithm = "MD5";
                else if (candidate.Length == 40) algorithm = "SHA1";
                else if (candidate.Length == 64) algorithm = "SHA256";
            }
            if (algorithm == null || candidate.Any(c => !Uri.IsHexDigit(c))) return false;
            checksum = candidate;
            return true;
        }

        private string ComputeHash(byte[] bytes, string algorithm)
        {
            using (HashAlgorithm hasher = algorithm == "MD5" ? (HashAlgorithm)MD5.Create() : algorithm == "SHA1" ? (HashAlgorithm)SHA1.Create() : SHA256.Create())
            {
                byte[] digest = hasher.ComputeHash(bytes);
                StringBuilder result = new StringBuilder(digest.Length * 2);
                foreach (byte value in digest) result.Append(value.ToString("x2"));
                return result.ToString();
            }
        }

        private int CompareVersions(string a, string b)
        {
            System.Version va, vb;
            if (System.Version.TryParse(a, out va) && System.Version.TryParse(b, out vb)) return va.CompareTo(vb);
            int[] na = ParseVersionParts(a), nb = ParseVersionParts(b);
            if (na.Length > 0 && nb.Length > 0)
            {
                for (int i = 0; i < Math.Max(na.Length, nb.Length); i++)
                {
                    int left = i < na.Length ? na[i] : 0;
                    int right = i < nb.Length ? nb[i] : 0;
                    if (left != right) return left.CompareTo(right);
                }
                return 0;
            }
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private int[] ParseVersionParts(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return new int[0];
            string normalized = value.Trim().TrimStart('v', 'V');
            string[] pieces = normalized.Split('.');
            List<int> parts = new List<int>();
            foreach (string piece in pieces)
            {
                string digits = new string(piece.TakeWhile(char.IsDigit).ToArray());
                int part;
                if (digits.Length == 0 || !int.TryParse(digits, out part)) break;
                parts.Add(part);
            }
            return parts.ToArray();
        }

        private void WriteCheckLog()
        {
            if (!config.LogCheckResults) return;
            try
            {
                string logPath = Path.Combine(Interface.Oxide.DataDirectory, config.CheckLogFile);
                Directory.CreateDirectory(Interface.Oxide.DataDirectory);
                List<PluginRecord> updates = records.Values.Where(r => r.HasUpdate).OrderBy(r => r.Name).ToList();
                using (StreamWriter writer = new StreamWriter(logPath, true, new System.Text.UTF8Encoding(false)))
                {
                    int unavailable = records.Values.Count(r => !r.MetadataAvailable);
                    int matches = records.Values.Count(r => r.MetadataAvailable && r.HashChecked && r.HashMatches);
                    int different = records.Values.Count(r => r.MetadataAvailable && r.HashChecked && !r.HashMatches);
                    int hashUnavailable = records.Values.Count(r => r.MetadataAvailable && config.VerifyFileHashes && !r.HashChecked);
                    writer.WriteLine("[{0:yyyy-MM-dd HH:mm:ss} UTC] Check complete; {1} plugin(s) checked, {2} metadata unavailable, {3} update(s) found, {4} file hash(es) match, {5} differ, {6} hash(es) unavailable.", DateTime.UtcNow, records.Count, unavailable, updates.Count, matches, different, hashUnavailable);
                    foreach (PluginRecord r in records.Values.Where(x => x.MetadataAvailable).OrderBy(x => x.Name))
                        writer.WriteLine("  {0} {1}: installed {2}, uMod {3}{4}", VersionStatus(r), r.Name, r.InstalledVersion, r.LatestVersion, HashStatusDetail(r));
                    foreach (PluginRecord r in records.Values.Where(x => !x.MetadataAvailable).OrderBy(x => x.Name))
                        writer.WriteLine("  UNVERIFIED {0}: {1}", r.Name, r.MetadataIssue ?? "metadata unavailable");
                    if (updates.Count == 0) writer.WriteLine("  No updates found.");
                }
            }
            catch (Exception e) { PrintWarning("Could not write check log: " + e.Message); }
        }

        private void ListUpdates(BasePlayer player)
        {
            var updates = records.Values.Where(r => r.HasUpdate).OrderBy(r => r.Name).ToList();
            int unavailable = records.Values.Count(r => !r.MetadataAvailable);
            int different = records.Values.Count(r => r.MetadataAvailable && r.HashChecked && !r.HashMatches);
            int matches = records.Values.Count(r => r.MetadataAvailable && r.HashChecked && r.HashMatches);
            if (updates.Count == 0)
            {
                Reply(player, unavailable == 0
                    ? "No updates found among " + records.Count + " plugins with readable uMod metadata."
                    : "No updates confirmed among " + (records.Count - unavailable) + " verified plugin(s).");
                if (config.VerifyFileHashes) Reply(player, "File comparison: " + matches + " match(es), " + different + " differ; differing files are not automatically considered outdated.");
                ReplyCheckDetails(player);
                if (unavailable > 0) ReplyUnverified(unavailable, player);
                return;
            }
            Reply(player, "Updates available (" + updates.Count + "). Use /umodupdates download <plugin> or download all:");
            if (config.VerifyFileHashes) Reply(player, "File comparison: " + matches + " match(es), " + different + " differ; version determines whether an update is available.");
            foreach (PluginRecord r in updates) Reply(player, r.Name + " " + r.InstalledVersion + " -> " + r.LatestVersion);
            ReplyCheckDetails(player);
            if (unavailable > 0) ReplyUnverified(unavailable, player);
        }

        private void ReplyCheckDetails(BasePlayer player)
        {
            IEnumerable<PluginRecord> checkedRecords = records.Values.Where(r => r.MetadataAvailable).OrderBy(r => r.Name);
            int shown = 0;
            foreach (PluginRecord r in checkedRecords)
            {
                if (player != null && shown >= 15) break;
                Reply(player, VersionStatus(r) + " " + r.Name + ": installed " + r.InstalledVersion + ", uMod " + r.LatestVersion + HashStatusDetail(r));
                shown++;
            }
            int total = records.Values.Count(r => r.MetadataAvailable);
            if (player != null && total > shown) Reply(player, "Showing " + shown + " of " + total + " version comparisons; full results are in the check log.");
        }

        private string VersionStatus(PluginRecord rec)
        {
            if (rec.HasUpdate) return "UPDATE";
            int comparison = CompareVersions(rec.InstalledVersion, rec.LatestVersion);
            if (comparison > 0) return "AHEAD OF uMod";
            if (!config.VerifyFileHashes) return "VERSION MATCH";
            if (!rec.HashChecked) return "HASH UNKNOWN";
            return rec.HashMatches ? "HASH MATCH" : "HASH DIFFERENT";
        }

        private string HashStatusDetail(PluginRecord rec)
        {
            if (!config.VerifyFileHashes) return "";
            if (rec.HashChecked) return rec.HashMatches ? " (file hash matches)" : " (file differs from current uMod source)";
            return " (file hash unavailable: " + (rec.HashIssue ?? "not checked") + ")";
        }

        private void ReplyUnverified(int unavailable, BasePlayer player)
        {
            List<string> names = records.Values.Where(r => !r.MetadataAvailable).OrderBy(r => r.Name).Select(r => r.Name).Take(5).ToList();
            string suffix = unavailable > names.Count ? " and " + (unavailable - names.Count) + " more" : "";
            Reply(player, "Metadata unavailable for " + unavailable + " plugin(s); not verified: " + string.Join(", ", names) + suffix + ". See the check log for details.");
        }

        private void QueueSingleDownload(BasePlayer player, string name)
        {
            PluginRecord rec;
            if (!records.TryGetValue(name, out rec) || !rec.HasUpdate) { Reply(player, "No detected update for that plugin. Run /umodupdates check first."); return; }
            QueueDownload(rec, player);
        }
        private void QueueAllDownloads(BasePlayer player)
        {
            foreach (PluginRecord r in records.Values.Where(x => x.HasUpdate).OrderBy(x => x.Name)) downloadQueue.Enqueue(r);
            if (downloadQueue.Count == 0) { Reply(player, "There are no detected updates to download."); return; }
            Reply(player, "Downloading " + downloadQueue.Count + " validated plugin file(s) to oxide/plugins. Existing files will be backed up first.");
            ProcessNextDownload(player);
        }
        private void QueueDownload(PluginRecord rec, BasePlayer player)
        {
            if (busy) { Reply(player, "A check or download is already running."); return; }
            busy = true; downloadQueue.Enqueue(rec); ProcessNextDownload(player);
        }

        private void ProcessNextDownload(BasePlayer player)
        {
            if (downloadQueue.Count == 0) { busy = false; Reply(player, "Staging queue finished."); return; }
            PluginRecord rec = downloadQueue.Dequeue();
            string sourceName = TitleCaseName(Path.GetFileNameWithoutExtension(rec.FileName));
            if (string.IsNullOrWhiteSpace(sourceName)) sourceName = TitleCaseName(rec.Name);
            string url = "https://umod.org/plugins/" + Uri.EscapeDataString(sourceName) + ".cs";
            SendWithRetry(url, (code, body, responseBytes) =>
            {
                try
                {
                    if (code == 429) throw new Exception("uMod rate limit (HTTP 429); retry later.");
                    if (code < 200 || code >= 300) throw new Exception("HTTP " + code);
                    if (string.IsNullOrEmpty(body) || body.Length > config.MaximumDownloadBytes) throw new Exception("empty or oversized response");
                    if (!LooksLikePlugin(body)) throw new Exception("response is not recognizable C# plugin source");
                    string pluginDirectory = Interface.Oxide.PluginDirectory;
                    if (string.IsNullOrWhiteSpace(pluginDirectory)) throw new Exception("Oxide plugin directory is unavailable");
                    Directory.CreateDirectory(pluginDirectory);
                    string safe = Path.GetFileNameWithoutExtension(rec.FileName);
                    string path = Path.Combine(pluginDirectory, safe + ".cs");
                    string temp = path + ".download";
                    File.WriteAllText(temp, body, new System.Text.UTF8Encoding(false));
                    FileInfo info = new FileInfo(temp);
                    if (info.Length == 0 || info.Length > config.MaximumDownloadBytes) { File.Delete(temp); throw new Exception("written file failed size validation"); }
                    if (File.Exists(path))
                    {
                        string backup = path + ".bak." + DateTime.UtcNow.ToString("yyyyMMddHHmmss");
                        File.Copy(path, backup, false);
                    }
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(temp, path);
                    Reply(player, "Downloaded " + rec.Name + " " + rec.LatestVersion + " to oxide/plugins/" + safe + ".cs. Oxide may load it automatically.");
                }
                catch (Exception e) { Reply(player, "Could not download " + rec.Name + ": " + e.Message); }
                ScheduleNextRequest(() => ProcessNextDownload(player));
            });
        }

        // Oxide's legacy WebRequests callback omits response headers. Use UnityWebRequest here
        // so Retry-After can be read and enforced for both metadata and source downloads.
        private void SendWithRetry(string url, Action<int, string, byte[]> completed, int attempt = 1)
        {
            if (unloading) return;
            double wait = Math.Max(0d, Math.Max(nextRequestAllowedAt, rateLimitUntil) - UnityEngine.Time.realtimeSinceStartup);
            if (wait > 0.01d)
            {
                requestTimer = timer.Once((float)wait, () => SendWithRetry(url, completed, attempt));
                return;
            }
            nextRequestAllowedAt = UnityEngine.Time.realtimeSinceStartup + config.RequestSpacingSeconds;
            activeRequest = ServerMgr.Instance.StartCoroutine(PerformRequest(url, completed, attempt));
        }

        private IEnumerator PerformRequest(string url, Action<int, string, byte[]> completed, int attempt)
        {
            using (UnityWebRequest request = UnityWebRequest.Get(url))
            {
                request.timeout = Math.Max(1, (int)Math.Ceiling(config.RequestTimeoutSeconds));
                yield return request.SendWebRequest();

                int code = (int)request.responseCode;
                string body = request.downloadHandler == null ? null : request.downloadHandler.text;
                byte[] responseBytes = request.downloadHandler == null ? null : request.downloadHandler.data;
                bool limited = code == 429;
                bool transient = code == 0 || limited || code == 408 || code >= 500;
                double retryAfter = limited ? ParseRetryAfter(request.GetResponseHeader("Retry-After")) : 0d;
                if (limited)
                {
                    double now = UnityEngine.Time.realtimeSinceStartup;
                    rateLimitUntil = Math.Max(rateLimitUntil, now + Math.Max(config.RateLimitCooldownSeconds, retryAfter));
                    PrintWarning("uMod rate limited a request. Pausing queued requests for " + Math.Ceiling(rateLimitUntil - now) + " second(s).");
                }

                if (transient && attempt < config.RetryAttempts)
                {
                    double now = UnityEngine.Time.realtimeSinceStartup;
                    double delay = Math.Max(config.RetryDelaySeconds, Math.Max(retryAfter, rateLimitUntil - now));
                    requestTimer = timer.Once((float)Math.Max(0.1d, delay), () => SendWithRetry(url, completed, attempt + 1));
                    yield break;
                }
                if (code == 0 && !string.IsNullOrEmpty(request.error))
                    PrintWarning("uMod request failed: " + request.error);
                completed(code, body, responseBytes);
            }
        }

        private double ParseRetryAfter(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return 0d;
            double seconds;
            if (double.TryParse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
                return Math.Max(0d, seconds);
            DateTime retryTime;
            if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out retryTime))
                return Math.Max(0d, (retryTime - DateTime.UtcNow).TotalSeconds);
            return 0d;
        }

        private void ScheduleNextRequest(Action next)
        {
            double wait = Math.Max(0d, Math.Max(nextRequestAllowedAt, rateLimitUntil) - UnityEngine.Time.realtimeSinceStartup);
            requestTimer = timer.Once((float)Math.Max(0.05d, wait), next);
        }

        private string TitleCaseName(string name)
        {
            // Plugin source filenames commonly use PascalCase; keep alphanumerics only for the fixed uMod host URL.
            return new string((name ?? "").Where(char.IsLetterOrDigit).ToArray());
        }
        private bool LooksLikePlugin(string body)
        {
            string s = body.TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
            if (s.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase) || s.StartsWith("<html", StringComparison.OrdinalIgnoreCase) || s.StartsWith("{\"error\"", StringComparison.OrdinalIgnoreCase)) return false;
            return s.IndexOf("[Info(", StringComparison.OrdinalIgnoreCase) >= 0 || s.IndexOf("class ", StringComparison.Ordinal) >= 0 && s.IndexOf("using ", StringComparison.Ordinal) >= 0;
        }
    }
}

