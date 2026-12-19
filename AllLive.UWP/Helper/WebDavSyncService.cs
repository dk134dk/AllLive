using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading.Tasks;

namespace AllLive.UWP.Helper
{
    public class WebDavSyncOptions
    {
        public bool Follows { get; set; } = true;
        public bool Histories { get; set; } = true;
        public bool ShieldWords { get; set; } = true;
        /// <summary>账号 Cookie 默认不带，显式勾选才包含。</summary>
        public bool IncludeAccounts { get; set; } = false;
        /// <summary>下载时是否覆盖本地同类数据（默认合并）。</summary>
        public bool OverwriteOnDownload { get; set; } = false;
    }

    /// <summary>
    /// WebDAV 同步：与手机端 Simple Live（June 版）共用
    /// {WebDAV根}/simple_live_app/backup.zip。
    /// 上传采用合并写回：下载现有备份，只替换 AllLive 能处理的部分
    /// （关注/历史/屏蔽词/账号），保留对方的设置、标签、自定义分区、
    /// IPTV、屏蔽预设等条目，避免覆盖丢失手机端数据；
    /// 覆盖前把旧备份另存为带时间戳的副本。
    /// 手写最小 WebDAV 客户端（PROPFIND/MKCOL/PUT/GET + Basic Auth），
    /// GET 不带 Content-Type，避开 Alist 等网关转签名直链时的 403 问题。
    /// </summary>
    public class WebDavSyncService
    {
        private const string RootFolder = "simple_live_app";
        private const string BackupFileName = "backup.zip";
        private const string ProfileFileName = "SimpleLive_Profile_v3.json";
        private const string LegacyProfileFileName = "SimpleLive_Profile_v2.json";
        private const string FollowsFileName = "SimpleLive_follows.json";
        private const string HistoriesFileName = "SimpleLive_histories.json";
        private const string BlockedWordFileName = "SimpleLive_blocked_word.json";
        private const string BilibiliAccountFileName = "SimpleLive_bilibili_account.json";
        private const string DouyinAccountFileName = "SimpleLive_douyin_account.json";
        private const string DouyuAccountFileName = "SimpleLive_douyu_account.json";
        private const string SecurePasswordKey = "WebDavPassword";

        public string Url { get; private set; } = string.Empty;
        public string User { get; private set; } = string.Empty;
        private string _password = string.Empty;

        public bool IsConfigured
        {
            get { return !string.IsNullOrEmpty(Url); }
        }

        /// <summary>是否已保存 WebDAV 密码（不向 UI 暴露密码本身）。</summary>
        public bool HasPassword
        {
            get { return !string.IsNullOrEmpty(_password); }
        }

        public async Task LoadConfigAsync()
        {
            Url = SettingHelper.GetValue<string>(SettingHelper.WEBDAV_URL, string.Empty);
            User = SettingHelper.GetValue<string>(SettingHelper.WEBDAV_USER, string.Empty);
            _password = await SecureCredentialStore.GetAsync(SecurePasswordKey);
        }

        /// <summary>
        /// 保存配置。密码框留空且已有保存密码时保留原密码，
        /// 避免每次打开同步页保存地址都把密码清空；清除请用 ClearConfigAsync。
        /// </summary>
        public async Task SaveConfigAsync(string url, string user, string password)
        {
            Url = (url ?? string.Empty).Trim();
            User = (user ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(password) || string.IsNullOrEmpty(_password))
            {
                _password = password ?? string.Empty;
            }
            SettingHelper.SetValue(SettingHelper.WEBDAV_URL, Url);
            SettingHelper.SetValue(SettingHelper.WEBDAV_USER, User);
            await SecureCredentialStore.SetAsync(SecurePasswordKey, _password);
        }

        public async Task ClearConfigAsync()
        {
            Url = string.Empty;
            User = string.Empty;
            _password = string.Empty;
            SettingHelper.SetValue(SettingHelper.WEBDAV_URL, string.Empty);
            SettingHelper.SetValue(SettingHelper.WEBDAV_USER, string.Empty);
            await SecureCredentialStore.SetAsync(SecurePasswordKey, string.Empty);
        }

        private string BaseUrl
        {
            get
            {
                var url = Url.TrimEnd('/');
                // 容忍用户把手机端备份目录或文件路径一并填进来，避免拼出重复目录
                if (url.EndsWith("/" + RootFolder + "/" + BackupFileName, StringComparison.OrdinalIgnoreCase))
                {
                    url = url.Substring(0, url.Length - RootFolder.Length - BackupFileName.Length - 2);
                }
                else if (url.EndsWith("/" + RootFolder, StringComparison.OrdinalIgnoreCase))
                {
                    url = url.Substring(0, url.Length - RootFolder.Length - 1);
                }
                return url.TrimEnd('/');
            }
        }

        private string RootUrl
        {
            get { return BaseUrl + "/" + RootFolder; }
        }

        private string BackupUrl
        {
            get { return RootUrl + "/" + BackupFileName; }
        }

        private HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(60) };
        }

        private HttpRequestMessage CreateRequest(HttpMethod method, string url)
        {
            var request = new HttpRequestMessage(method, url);
            if (!string.IsNullOrEmpty(User))
            {
                var auth = Convert.ToBase64String(Encoding.UTF8.GetBytes(User + ":" + _password));
                request.Headers.TryAddWithoutValidation("Authorization", "Basic " + auth);
            }
            request.Headers.TryAddWithoutValidation("Accept-Charset", "utf-8");
            return request;
        }

        /// <summary>测试连接：对 WebDAV 根做 PROPFIND。</summary>
        public async Task<bool> PingAsync()
        {
            if (!IsConfigured) return false;
            using (var client = CreateClient())
            using (var request = CreateRequest(new HttpMethod("PROPFIND"), BaseUrl + "/"))
            {
                request.Headers.TryAddWithoutValidation("Depth", "0");
                request.Content = new StringContent(
                    "<?xml version=\"1.0\" encoding=\"utf-8\"?><propfind xmlns=\"DAV:\"><prop><resourcetype/></prop></propfind>",
                    Encoding.UTF8, "application/xml");
                using (var response = await client.SendAsync(request))
                {
                    return (int)response.StatusCode < 400;
                }
            }
        }

        private async Task EnsureRootFolderAsync(HttpClient client)
        {
            using (var request = CreateRequest(new HttpMethod("MKCOL"), RootUrl))
            using (var response = await client.SendAsync(request))
            {
                var status = (int)response.StatusCode;
                // 201 创建成功；405 已存在；其余在后续 PUT 时再暴露
                if (status >= 400 && status != 405)
                {
                    LogHelper.Log("WebDAV 创建目录返回 HTTP " + status, LogType.INFO);
                }
            }
        }

        private async Task<byte[]> DownloadBytesAsync(HttpClient client, string url)
        {
            using (var request = CreateRequest(HttpMethod.Get, url))
            using (var response = await client.SendAsync(request))
            {
                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    return null;
                }
                if (!response.IsSuccessStatusCode)
                {
                    throw new InvalidOperationException("WebDAV 下载失败（HTTP " + (int)response.StatusCode + "）");
                }
                return await response.Content.ReadAsByteArrayAsync();
            }
        }

        private async Task UploadBytesAsync(HttpClient client, string url, byte[] data)
        {
            using (var request = CreateRequest(HttpMethod.Put, url))
            {
                request.Content = new ByteArrayContent(data);
                request.Content.Headers.TryAddWithoutValidation("Content-Type", "application/zip");
                using (var response = await client.SendAsync(request))
                {
                    if (!response.IsSuccessStatusCode)
                    {
                        throw new InvalidOperationException("WebDAV 上传失败（HTTP " + (int)response.StatusCode + "）");
                    }
                }
            }
        }

        /// <summary>上传（合并写回）。返回结果摘要文案。</summary>
        public async Task<string> UploadAsync(WebDavSyncOptions options)
        {
            if (!IsConfigured)
            {
                throw new InvalidOperationException("请先配置 WebDAV 地址");
            }
            using (var client = CreateClient())
            {
                await EnsureRootFolderAsync(client);
                var existingBytes = await DownloadBytesAsync(client, BackupUrl);
                var entries = existingBytes == null
                    ? new List<KeyValuePair<string, byte[]>>()
                    : ReadZipEntries(existingBytes);

                var merged = await BuildMergedEntriesAsync(entries, options);
                var zipBytes = WriteZipEntries(merged);

                if (existingBytes != null && existingBytes.Length > 0)
                {
                    // 覆盖前保留一份带时间戳的旧备份
                    var backupName = "backup_" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".zip";
                    try
                    {
                        await UploadBytesAsync(client, RootUrl + "/" + backupName, existingBytes);
                    }
                    catch (Exception ex)
                    {
                        LogHelper.Log("WebDAV 旧备份另存失败，继续上传", LogType.ERROR, ex);
                    }
                }
                await UploadBytesAsync(client, BackupUrl, zipBytes);
                SettingHelper.SetValue(SettingHelper.WEBDAV_LAST_UPLOAD,
                    (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
                return existingBytes == null
                    ? "上传成功（新建备份）"
                    : "上传成功（已合并写回，旧备份已另存）";
            }
        }

        /// <summary>下载并应用到本地。返回结果摘要文案。</summary>
        public async Task<string> DownloadAsync(WebDavSyncOptions options)
        {
            if (!IsConfigured)
            {
                throw new InvalidOperationException("请先配置 WebDAV 地址");
            }
            using (var client = CreateClient())
            {
                var bytes = await DownloadBytesAsync(client, BackupUrl);
                if (bytes == null || bytes.Length == 0)
                {
                    throw new InvalidOperationException("WebDAV 上没有备份文件（simple_live_app/backup.zip）");
                }
                var summary = await ApplyBackupBytesAsync(bytes, options);
                SettingHelper.SetValue(SettingHelper.WEBDAV_LAST_DOWNLOAD,
                    (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds);
                return summary;
            }
        }

        private async Task<List<KeyValuePair<string, byte[]>>> BuildMergedEntriesAsync(
            List<KeyValuePair<string, byte[]>> entries, WebDavSyncOptions options)
        {
            var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            var order = new List<string>();
            foreach (var entry in entries)
            {
                if (!map.ContainsKey(entry.Key))
                {
                    order.Add(entry.Key);
                }
                map[entry.Key] = entry.Value;
            }

            JObject profile = null;
            var profileName = ProfileFileName;
            byte[] profileBytes;
            if (map.TryGetValue(ProfileFileName, out profileBytes))
            {
                profile = TryParseJsonObject(profileBytes);
            }
            else if (map.TryGetValue(LegacyProfileFileName, out profileBytes))
            {
                profile = TryParseJsonObject(profileBytes);
                profileName = LegacyProfileFileName;
            }

            if (options.Follows)
            {
                var existingFollows = profile?["followUsers"] as JArray
                    ?? ReadLegacyDataArray(map, FollowsFileName);
                var follows = await SyncDataService.ExportFollowArrayAsync(existingFollows);
                SetEntry(map, order, FollowsFileName, JsonBytes(new JObject { ["data"] = follows }));
                if (profile != null)
                {
                    profile["followUsers"] = follows;
                }
            }
            if (options.Histories)
            {
                var existingHistories = profile?["histories"] as JArray
                    ?? ReadLegacyDataArray(map, HistoriesFileName);
                var histories = await SyncDataService.ExportHistoryArrayAsync(existingHistories);
                SetEntry(map, order, HistoriesFileName, JsonBytes(new JObject { ["data"] = histories }));
                if (profile != null)
                {
                    profile["histories"] = histories;
                }
            }
            if (options.ShieldWords)
            {
                var raw = MergeShieldRawValues(profile, map);
                SetEntry(map, order, BlockedWordFileName, JsonBytes(new JObject { ["data"] = raw }));
                if (profile != null)
                {
                    var shield = profile["danmuShield"] as JObject ?? new JObject();
                    shield["raw"] = raw;
                    var keywords = new JArray();
                    foreach (var word in SyncDataService.GetShieldWords())
                    {
                        var value = (word ?? string.Empty).Trim();
                        if (value.Length > 0) keywords.Add(value);
                    }
                    shield["keywords"] = keywords;
                    // users/userGroups 保留对方原值
                    profile["danmuShield"] = shield;
                }
            }
            if (options.IncludeAccounts)
            {
                SetEntry(map, order, BilibiliAccountFileName,
                    JsonBytes(new JObject { ["data"] = new JObject { ["cookie"] = BiliAccount.Instance.Cookie ?? string.Empty } }));
                SetEntry(map, order, DouyinAccountFileName,
                    JsonBytes(new JObject { ["data"] = new JObject { ["cookie"] = DouyinAccount.Instance.Cookie ?? string.Empty } }));
                // 斗鱼账号含续期凭据；手机 June 版当前 WebDAV 恢复不读此文件，
                // AllLive 之间及后续版本可直接恢复登录态
                SetEntry(map, order, DouyuAccountFileName,
                    JsonBytes(new JObject
                    {
                        ["data"] = new JObject
                        {
                            ["cookie"] = DouyuAccount.Instance.Cookie ?? string.Empty,
                            ["ltp0"] = DouyuAccount.Instance.Ltp0 ?? string.Empty,
                            ["dyDid"] = DouyuAccount.Instance.DyDid ?? string.Empty
                        }
                    }));
                if (profile != null)
                {
                    UpdateProfileAccounts(profile);
                }
            }
            // 未勾选账号时保留现有账号条目原样，不删除手机端备份里的账号

            if (profile != null)
            {
                profile["exportedAt"] = DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss");
                UpdateProfileSummary(profile);
                SetEntry(map, order, profileName,
                    Encoding.UTF8.GetBytes(profile.ToString(Formatting.Indented)));
            }
            // 无现有 profile 时不新建：对方恢复走旧版 JSON 路径，
            // 避免空 settings/IPTV 字段在对方恢复时清空其设置与 IPTV 数据

            var result = new List<KeyValuePair<string, byte[]>>();
            foreach (var name in order)
            {
                result.Add(new KeyValuePair<string, byte[]>(name, map[name]));
            }
            return result;
        }

        private JArray MergeShieldRawValues(JObject profile, Dictionary<string, byte[]> map)
        {
            var preservedUsers = new List<string>();
            var existingRaw = (profile?["danmuShield"] as JObject)?["raw"] as JArray
                ?? ReadLegacyDataArray(map, BlockedWordFileName);
            if (existingRaw != null)
            {
                foreach (var token in existingRaw)
                {
                    var value = token?.ToString() ?? string.Empty;
                    if (value.StartsWith("user:", StringComparison.Ordinal))
                    {
                        preservedUsers.Add(value);
                    }
                }
            }
            var raw = SyncDataService.ExportShieldRawArray();
            foreach (var value in preservedUsers)
            {
                raw.Add(value);
            }
            return raw;
        }

        private void UpdateProfileAccounts(JObject profile)
        {
            var accounts = profile["accounts"] as JObject ?? new JObject();
            var items = accounts["items"] as JArray ?? new JArray();
            UpsertAccountItem(items, "bilibili", new JObject
            {
                ["siteId"] = "bilibili",
                ["cookie"] = BiliAccount.Instance.Cookie ?? string.Empty
            });
            UpsertAccountItem(items, "douyin", new JObject
            {
                ["siteId"] = "douyin",
                ["cookie"] = DouyinAccount.Instance.Cookie ?? string.Empty
            });
            UpsertAccountItem(items, "douyu", new JObject
            {
                ["siteId"] = "douyu",
                ["cookie"] = DouyuAccount.Instance.Cookie ?? string.Empty,
                ["ltp0"] = DouyuAccount.Instance.Ltp0 ?? string.Empty,
                ["dyDid"] = DouyuAccount.Instance.DyDid ?? string.Empty
            });
            accounts["items"] = items;
            accounts.Remove("excluded");
            profile["accounts"] = accounts;
        }

        private static void UpsertAccountItem(JArray items, string siteId, JObject newItem)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var obj = items[i] as JObject;
                if (obj != null && string.Equals(obj["siteId"]?.ToString(), siteId, StringComparison.Ordinal))
                {
                    // 保留对方条目的其他字段（如 kww/过期时间），只更新 cookie 相关字段
                    foreach (var property in newItem.Properties())
                    {
                        obj[property.Name] = property.Value;
                    }
                    return;
                }
            }
            items.Add(newItem);
        }

        private static void UpdateProfileSummary(JObject profile)
        {
            var summary = profile["summary"] as JObject;
            if (summary == null) return;
            var follows = profile["followUsers"] as JArray;
            if (follows != null) summary["followUserCount"] = follows.Count;
            var histories = profile["histories"] as JArray;
            if (histories != null) summary["historyCount"] = histories.Count;
            var shield = profile["danmuShield"] as JObject;
            var keywords = shield?["keywords"] as JArray;
            if (keywords != null) summary["keywordShieldCount"] = keywords.Count;
        }

        private async Task<string> ApplyBackupBytesAsync(byte[] bytes, WebDavSyncOptions options)
        {
            var entries = ReadZipEntries(bytes);
            var map = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in entries)
            {
                map[entry.Key] = entry.Value;
            }

            JObject profile = null;
            byte[] profileBytes;
            if (map.TryGetValue(ProfileFileName, out profileBytes)
                || map.TryGetValue(LegacyProfileFileName, out profileBytes))
            {
                profile = TryParseJsonObject(profileBytes);
            }

            var parts = new List<string>();
            if (options.Follows)
            {
                var follows = profile?["followUsers"] as JArray
                    ?? ReadLegacyDataArray(map, FollowsFileName);
                if (follows != null)
                {
                    var count = SyncDataService.ImportFollowArray(follows, options.OverwriteOnDownload);
                    parts.Add("关注 " + count + " 条");
                }
            }
            if (options.Histories)
            {
                var histories = profile?["histories"] as JArray
                    ?? ReadLegacyDataArray(map, HistoriesFileName);
                if (histories != null)
                {
                    var count = SyncDataService.ImportHistoryArray(histories, options.OverwriteOnDownload);
                    parts.Add("历史 " + count + " 条");
                }
            }
            if (options.ShieldWords)
            {
                var raw = (profile?["danmuShield"] as JObject)?["raw"] as JArray
                    ?? ReadLegacyDataArray(map, BlockedWordFileName);
                if (raw == null)
                {
                    var keywords = (profile?["danmuShield"] as JObject)?["keywords"] as JArray;
                    if (keywords != null)
                    {
                        raw = new JArray();
                        foreach (var keyword in keywords)
                        {
                            raw.Add("keyword:" + keyword.ToString());
                        }
                    }
                }
                if (raw != null)
                {
                    var count = SyncDataService.ImportShieldRawArray(raw, options.OverwriteOnDownload);
                    parts.Add("屏蔽词 " + count + " 条");
                }
            }
            if (options.IncludeAccounts)
            {
                var applied = await ApplyAccountsAsync(profile, map);
                if (applied.Count > 0)
                {
                    parts.Add("账号：" + string.Join("、", applied));
                }
            }
            if (parts.Count == 0)
            {
                return "下载完成，但备份中没有可应用的数据";
            }
            return "下载完成：" + string.Join("，", parts);
        }

        private async Task<List<string>> ApplyAccountsAsync(JObject profile, Dictionary<string, byte[]> map)
        {
            var applied = new List<string>();
            var biliCookie = ReadLegacyAccountCookie(map, BilibiliAccountFileName);
            var douyinCookie = ReadLegacyAccountCookie(map, DouyinAccountFileName);
            string douyuCookie = null;
            string douyuLtp0 = null;
            string douyuDyDid = null;
            byte[] douyuBytes;
            if (map.TryGetValue(DouyuAccountFileName, out douyuBytes))
            {
                var data = TryParseJsonObject(douyuBytes)?["data"] as JObject;
                if (data != null)
                {
                    douyuCookie = data["cookie"]?.ToString();
                    douyuLtp0 = data["ltp0"]?.ToString();
                    douyuDyDid = data["dyDid"]?.ToString();
                }
            }
            // profile accounts 兜底（旧版 JSON 缺失时）
            var items = (profile?["accounts"] as JObject)?["items"] as JArray;
            if (items != null)
            {
                foreach (var token in items)
                {
                    var obj = token as JObject;
                    if (obj == null) continue;
                    var siteId = obj["siteId"]?.ToString() ?? string.Empty;
                    var cookie = obj["cookie"]?.ToString() ?? string.Empty;
                    if (siteId == "bilibili" && string.IsNullOrEmpty(biliCookie)) biliCookie = cookie;
                    if (siteId == "douyin" && string.IsNullOrEmpty(douyinCookie)) douyinCookie = cookie;
                    if (siteId == "douyu" && string.IsNullOrEmpty(douyuCookie))
                    {
                        douyuCookie = cookie;
                        douyuLtp0 = obj["ltp0"]?.ToString();
                        douyuDyDid = obj["dyDid"]?.ToString();
                    }
                }
            }
            if (!string.IsNullOrEmpty(biliCookie))
            {
                await BiliAccount.Instance.SetCookieAsync(biliCookie);
                applied.Add("哔哩哔哩");
            }
            if (!string.IsNullOrEmpty(douyinCookie))
            {
                DouyinAccount.Instance.SetCookie(douyinCookie);
                applied.Add("抖音");
            }
            if (!string.IsNullOrEmpty(douyuCookie) || !string.IsNullOrEmpty(douyuLtp0))
            {
                await DouyuAccount.Instance.SetCookieAsync(douyuCookie ?? string.Empty, douyuLtp0, douyuDyDid);
                applied.Add("斗鱼");
            }
            return applied;
        }

        private static string ReadLegacyAccountCookie(Dictionary<string, byte[]> map, string fileName)
        {
            byte[] bytes;
            if (!map.TryGetValue(fileName, out bytes)) return null;
            var data = TryParseJsonObject(bytes)?["data"] as JObject;
            return data?["cookie"]?.ToString();
        }

        private static JArray ReadLegacyDataArray(Dictionary<string, byte[]> map, string fileName)
        {
            byte[] bytes;
            if (!map.TryGetValue(fileName, out bytes)) return null;
            var obj = TryParseJsonObject(bytes);
            return obj?["data"] as JArray;
        }

        private static JObject TryParseJsonObject(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return null;
            try
            {
                return JObject.Parse(Encoding.UTF8.GetString(bytes));
            }
            catch
            {
                return null;
            }
        }

        private static byte[] JsonBytes(JObject obj)
        {
            return Encoding.UTF8.GetBytes(obj.ToString(Formatting.None));
        }

        private static void SetEntry(Dictionary<string, byte[]> map, List<string> order, string name, byte[] data)
        {
            if (!map.ContainsKey(name))
            {
                order.Add(name);
            }
            map[name] = data;
        }

        private static List<KeyValuePair<string, byte[]>> ReadZipEntries(byte[] zipBytes)
        {
            var result = new List<KeyValuePair<string, byte[]>>();
            using (var stream = new MemoryStream(zipBytes))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name)) continue;
                    using (var entryStream = entry.Open())
                    using (var memory = new MemoryStream())
                    {
                        entryStream.CopyTo(memory);
                        result.Add(new KeyValuePair<string, byte[]>(entry.FullName, memory.ToArray()));
                    }
                }
            }
            return result;
        }

        private static byte[] WriteZipEntries(List<KeyValuePair<string, byte[]>> entries)
        {
            using (var stream = new MemoryStream())
            {
                using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, true))
                {
                    foreach (var entry in entries)
                    {
                        var zipEntry = archive.CreateEntry(entry.Key, CompressionLevel.Optimal);
                        using (var entryStream = zipEntry.Open())
                        {
                            entryStream.Write(entry.Value, 0, entry.Value.Length);
                        }
                    }
                }
                return stream.ToArray();
            }
        }
    }
}
