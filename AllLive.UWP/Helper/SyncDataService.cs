using AllLive.UWP.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AllLive.UWP.Helper
{
    /// <summary>
    /// 与手机端 Simple Live（June 版）互通的数据映射层：
    /// 关注/历史 JSON 字段与对方模型一致（id=siteId_roomId），
    /// 屏蔽词使用对方的 keyword: 前缀存储格式，导入时剥离、跳过 user: 用户屏蔽。
    /// AllLive 不支持的平台（快手等）导入时跳过，合并写回时保留对方原条目。
    /// </summary>
    public static class SyncDataService
    {
        public static readonly Dictionary<string, string> SiteIdToName = new Dictionary<string, string>
        {
            { "bilibili", "哔哩哔哩直播" },
            { "douyu", "斗鱼直播" },
            { "huya", "虎牙直播" },
            { "douyin", "抖音直播" },
        };

        public static string SiteNameToId(string siteName)
        {
            foreach (var pair in SiteIdToName)
            {
                if (pair.Value == siteName) return pair.Key;
            }
            return string.Empty;
        }

        /// <summary>站点 ID 转中文名；AllLive 不支持的平台返回 null。</summary>
        public static string GetSiteName(string siteId)
        {
            string siteName;
            return siteId != null && SiteIdToName.TryGetValue(siteId, out siteName)
                ? siteName
                : null;
        }

        private static string FormatTime(DateTime time)
        {
            // 与对方 DateTime.toString() 可解析的格式一致
            return time.ToString("yyyy-MM-dd HH:mm:ss.fff");
        }

        private static DateTime ParseTime(string text)
        {
            DateTime result;
            if (!string.IsNullOrEmpty(text)
                && DateTime.TryParse(text, System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out result))
            {
                return result;
            }
            if (!string.IsNullOrEmpty(text) && DateTime.TryParse(text, out result))
            {
                return result;
            }
            return DateTime.Now;
        }

        /// <summary>
        /// 导出关注数组。传入 existing（对方备份中的原数组）时按 id 合并：
        /// 保留 tag/isSpecialFollow/roomTitle 等 AllLive 没有的字段，
        /// 保留未知平台条目，删除已不在 AllLive 中的已知平台条目。
        /// </summary>
        public static async Task<JArray> ExportFollowArrayAsync(JArray existing = null)
        {
            var favorites = await DatabaseHelper.GetFavorites();
            var existingById = new Dictionary<string, JObject>();
            var preserved = new List<JObject>();
            if (existing != null)
            {
                foreach (var token in existing)
                {
                    var obj = token as JObject;
                    if (obj == null) continue;
                    var id = obj["id"]?.ToString() ?? string.Empty;
                    var siteId = obj["siteId"]?.ToString() ?? string.Empty;
                    if (!string.IsNullOrEmpty(id) && SiteIdToName.ContainsKey(siteId))
                    {
                        existingById[id] = obj;
                    }
                    else
                    {
                        preserved.Add((JObject)obj.DeepClone());
                    }
                }
            }
            var result = new JArray();
            foreach (var item in favorites)
            {
                var siteId = SiteNameToId(item.SiteName);
                if (string.IsNullOrEmpty(siteId) || string.IsNullOrEmpty(item.RoomID)) continue;
                var id = siteId + "_" + item.RoomID;
                JObject obj;
                if (existingById.TryGetValue(id, out obj))
                {
                    obj = (JObject)obj.DeepClone();
                }
                else
                {
                    obj = new JObject
                    {
                        ["addTime"] = FormatTime(DateTime.Now),
                        ["tag"] = "全部",
                        ["isSpecialFollow"] = false,
                        ["roomTitle"] = string.Empty,
                        ["roomCover"] = string.Empty,
                        ["previewUpdatedAt"] = string.Empty
                    };
                }
                obj["id"] = id;
                obj["roomId"] = item.RoomID;
                obj["siteId"] = siteId;
                obj["userName"] = item.UserName ?? string.Empty;
                obj["face"] = item.Photo ?? string.Empty;
                if (obj["addTime"] == null)
                {
                    obj["addTime"] = FormatTime(DateTime.Now);
                }
                result.Add(obj);
            }
            foreach (var obj in preserved)
            {
                result.Add(obj);
            }
            return result;
        }

        /// <summary>导入关注数组，返回实际处理条数。overwrite 时先清空本地关注。</summary>
        public static int ImportFollowArray(JArray array, bool overwrite)
        {
            if (array == null) return 0;
            if (overwrite)
            {
                DatabaseHelper.DeleteFavorite();
            }
            var count = 0;
            foreach (var token in array)
            {
                var obj = token as JObject;
                if (obj == null) continue;
                var siteId = obj["siteId"]?.ToString() ?? string.Empty;
                var roomId = obj["roomId"]?.ToString() ?? string.Empty;
                string siteName;
                if (string.IsNullOrEmpty(roomId) || !SiteIdToName.TryGetValue(siteId, out siteName))
                {
                    continue;
                }
                DatabaseHelper.AddFavorite(new FavoriteItem
                {
                    RoomID = roomId,
                    SiteName = siteName,
                    UserName = obj["userName"]?.ToString() ?? string.Empty,
                    Photo = obj["face"]?.ToString() ?? string.Empty
                });
                count++;
            }
            MessageCenter.UpdateFavorite();
            return count;
        }

        public static async Task<JArray> ExportHistoryArrayAsync(JArray existing = null)
        {
            var histories = await DatabaseHelper.GetHistory();
            var preserved = new List<JObject>();
            if (existing != null)
            {
                foreach (var token in existing)
                {
                    var obj = token as JObject;
                    if (obj == null) continue;
                    var siteId = obj["siteId"]?.ToString() ?? string.Empty;
                    if (!SiteIdToName.ContainsKey(siteId))
                    {
                        preserved.Add((JObject)obj.DeepClone());
                    }
                }
            }
            var result = new JArray();
            foreach (var item in histories)
            {
                var siteId = SiteNameToId(item.SiteName);
                if (string.IsNullOrEmpty(siteId) || string.IsNullOrEmpty(item.RoomID)) continue;
                result.Add(new JObject
                {
                    ["id"] = siteId + "_" + item.RoomID,
                    ["roomId"] = item.RoomID,
                    ["siteId"] = siteId,
                    ["userName"] = item.UserName ?? string.Empty,
                    ["face"] = item.Photo ?? string.Empty,
                    ["updateTime"] = FormatTime(item.WatchTime)
                });
            }
            foreach (var obj in preserved)
            {
                result.Add(obj);
            }
            return result;
        }

        /// <summary>导入历史数组（保留观看时间，较旧条目不覆盖较新），返回处理条数。</summary>
        public static int ImportHistoryArray(JArray array, bool overwrite)
        {
            if (array == null) return 0;
            if (overwrite)
            {
                DatabaseHelper.DeleteHistory();
            }
            var count = 0;
            foreach (var token in array)
            {
                var obj = token as JObject;
                if (obj == null) continue;
                var siteId = obj["siteId"]?.ToString() ?? string.Empty;
                var roomId = obj["roomId"]?.ToString() ?? string.Empty;
                string siteName;
                if (string.IsNullOrEmpty(roomId) || !SiteIdToName.TryGetValue(siteId, out siteName))
                {
                    continue;
                }
                DatabaseHelper.ImportHistory(new HistoryItem
                {
                    RoomID = roomId,
                    SiteName = siteName,
                    UserName = obj["userName"]?.ToString() ?? string.Empty,
                    Photo = obj["face"]?.ToString() ?? string.Empty,
                    WatchTime = ParseTime(obj["updateTime"]?.ToString())
                });
                count++;
            }
            return count;
        }

        public static List<string> GetShieldWords()
        {
            try
            {
                var json = SettingHelper.GetValue<string>(SettingHelper.LiveDanmaku.SHIELD_WORD, "[]");
                return JsonConvert.DeserializeObject<List<string>>(json) ?? new List<string>();
            }
            catch
            {
                return new List<string>();
            }
        }

        public static void SetShieldWords(List<string> words)
        {
            SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHIELD_WORD,
                JsonConvert.SerializeObject(words ?? new List<string>()));
        }

        /// <summary>导出为对方存储格式（keyword: 前缀），可直接被对方导入。</summary>
        public static JArray ExportShieldRawArray()
        {
            var result = new JArray();
            foreach (var word in GetShieldWords())
            {
                var value = (word ?? string.Empty).Trim();
                if (value.Length == 0) continue;
                result.Add(value.StartsWith("keyword:", StringComparison.Ordinal) ? value : "keyword:" + value);
            }
            return result;
        }

        /// <summary>
        /// 导入屏蔽词原始值数组：keyword: 前缀剥离，user: 用户屏蔽 AllLive 不支持则跳过，
        /// 无前缀按关键词处理。返回导入条数。
        /// </summary>
        public static int ImportShieldRawArray(JArray array, bool overwrite)
        {
            if (array == null) return 0;
            var words = overwrite ? new List<string>() : GetShieldWords();
            var count = 0;
            foreach (var token in array)
            {
                var value = token?.ToString()?.Trim() ?? string.Empty;
                if (value.Length == 0) continue;
                if (value.StartsWith("user:", StringComparison.Ordinal))
                {
                    continue;
                }
                if (value.StartsWith("keyword:", StringComparison.Ordinal))
                {
                    value = value.Substring("keyword:".Length).Trim();
                }
                if (value.Length == 0 || words.Contains(value)) continue;
                words.Add(value);
                count++;
            }
            SetShieldWords(words);
            return count;
        }
    }
}
