using AllLive.Core.Interface;
using AllLive.Core.Models;
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using AllLive.Core.Danmaku;
using AllLive.Core.Helper;
using Newtonsoft.Json.Linq;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using System.Linq;

/*
 * 斗鱼取流签名参考 pure_live 纯 Dart 实现(getEncryption 描述符 + MD5):
 * https://github.com/liuchuancong/pure_live/blob/master/lib/core/site/douyu/douyu_utils.dart
 */
namespace AllLive.Core
{
    public class Douyu : ILiveSite
    {
        // GetPlayQuality 已请求过一次取流接口，其响应里就带一条可播地址；
        // 缓存下来供紧接着的 GetPlayUrls 复用，避免切房时重复请求。
        private JObject _cachedPlayData;
        private string _cachedPlayRid;
        private int _cachedPlayRate;
        private DateTime _cachedPlayAt;

        public string Name => "斗鱼直播";
        public ILiveDanmaku GetDanmaku() => new DouyuDanmaku();
        public async Task<List<LiveCategory>> GetCategores()
        {
            List<LiveCategory> categories = new List<LiveCategory>();
            var result = await HttpUtil.GetString("https://m.douyu.com/api/cate/list");
            var obj = JObject.Parse(result);
            var cate1 = obj["data"]?["cate1Info"] as JArray;
            var cate2 = obj["data"]?["cate2Info"] as JArray;
            if (cate1 == null) return new List<LiveCategory>();
            foreach (var item in cate1)
            {
                var cate1Id = item["cate1Id"]?.ToString() ?? "";
                var cate1Name = item["cate1Name"]?.ToString() ?? "";
                List<LiveSubCategory> subCategories = new List<LiveSubCategory>();
                if (cate2 != null)
                {
                    cate2.Where(x => x["cate1Id"]?.ToString() == cate1Id).ToList().ForEach(element =>
                    {
                        subCategories.Add(new LiveSubCategory()
                        {
                            Pic = element["icon"]?.ToString() ?? "",
                            ID = element["cate2Id"]?.ToString() ?? "",
                            ParentID = cate1Id,
                            Name = element["cate2Name"]?.ToString() ?? "",
                        });
                    });
                }
               
                categories.Add(
                  new LiveCategory()
                  {
                      ID = cate1Id,
                      Name = cate1Name,
                      // 只取前30个子分类
                      Children = subCategories.Take(30).ToList()
                  }
                );
            }
            categories.Sort((x, y) => x.ID.CompareTo(y.ID));
            return categories;
        }

      
        public async Task<LiveCategoryResult> GetCategoryRooms(LiveSubCategory category, int page = 1)
        {
            LiveCategoryResult categoryResult = new LiveCategoryResult()
            {
                Rooms = new List<LiveRoomItem>(),

            };
            var result = await HttpUtil.GetString($"https://www.douyu.com/gapi/rkc/directory/mixList/2_{ category.ID}/{page}");
            var obj = JObject.Parse(result);

            var rl = obj["data"]?["rl"] as JArray;
            if (rl != null)
            {
                foreach (var item in rl)
                {
                    if ((item["type"]?.ToObject<int>() ?? 0) == 1)
                        categoryResult.Rooms.Add(new LiveRoomItem()
                        {
                            Cover = item["rs16"]?.ToString() ?? "",
                            Online = item["ol"]?.ToObject<int>() ?? 0,
                            RoomID = item["rid"]?.ToString() ?? "",
                            Title = item["rn"]?.ToString() ?? "",
                            UserName = item["nn"]?.ToString() ?? "",
                        });
                }
            }
            categoryResult.HasMore = page < (obj["data"]?["pgcnt"]?.ToObject<int>() ?? 0);
            return categoryResult;
        }
        public async Task<LiveCategoryResult> GetRecommendRooms(int page = 1)
        {
            LiveCategoryResult categoryResult = new LiveCategoryResult()
            {
                Rooms = new List<LiveRoomItem>(),

            };
            var result = await HttpUtil.GetString($"https://www.douyu.com/japi/weblist/apinc/allpage/6/{page}");
            var obj = JObject.Parse(result);
            var recRl = obj["data"]?["rl"] as JArray;
            if (recRl != null)
            {
                foreach (var item in recRl)
                {
                    categoryResult.Rooms.Add(new LiveRoomItem()
                    {
                        Cover = item["rs16"]?.ToString() ?? "",
                        Online = item["ol"]?.ToObject<int>() ?? 0,
                        RoomID = item["rid"]?.ToString() ?? "",
                        Title = item["rn"]?.ToString() ?? "",
                        UserName = item["nn"]?.ToString() ?? "",
                    });
                }
            }
            categoryResult.HasMore = page < (obj["data"]?["pgcnt"]?.ToObject<int>() ?? 0);
            return categoryResult;
        }
        public async Task<LiveRoomDetail> GetRoomDetail(object roomId)
        {
            var roomInfo = await GetRoomInfo(roomId.ToString());

            return new LiveRoomDetail()
            {
                Cover = roomInfo["room_pic"].ToString(),
                Online = ParseHotNum(roomInfo["room_biz_all"]["hot"].ToString()),
                RoomID = roomInfo["room_id"].ToString(),
                Title = roomInfo["room_name"].ToString(),
                UserName = roomInfo["owner_name"].ToString(),
                UserAvatar = roomInfo["owner_avatar"].ToString(),
                Introduction =roomInfo["show_details"].ToString(),
                Notice = "",
                Status = roomInfo["show_status"].ToInt32() == 1 && roomInfo["videoLoop"].ToInt32() != 1,
                DanmakuData = roomInfo["room_id"].ToString(),
                Data = roomInfo["room_id"].ToString(),
                Url = "https://www.douyu.com/" + roomId,
                IsRecord= roomInfo["videoLoop"].ToInt32() == 1,
            };
        }


        private async Task<JToken> GetRoomInfo(string roomId)
        {
            var result = await HttpUtil.GetString($"https://www.douyu.com/betard/{roomId}", new Dictionary<string, string>()
            {
                { "referer", $"https://www.douyu.com/{roomId}"},
                { "user-agent","Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/114.0.0.0 Safari/537.36 Edg/114.0.1823.43" },
            });
            var obj = JObject.Parse(result);
            return obj["room"];
        }

        public async Task<LiveSearchResult> Search(string keyword, int page = 1)
        {
            LiveSearchResult searchResult = new LiveSearchResult()
            {
                Rooms = new List<LiveRoomItem>(),

            };
            var result = await HttpUtil.GetString($"https://www.douyu.com/japi/search/api/searchShow?kw={ Uri.EscapeDataString(keyword)}&page={ page}&pageSize=20");
            var obj = JObject.Parse(result);

            var relateShow = obj["data"]?["relateShow"] as JArray;
            if (relateShow != null)
            {
                foreach (var item in relateShow)
                {
                    searchResult.Rooms.Add(new LiveRoomItem()
                    {
                        Cover = item["roomSrc"]?.ToString() ?? "",
                        Online = ParseHotNum(item["hot"]?.ToString() ?? "0"),
                        RoomID = item["rid"]?.ToString() ?? "",
                        Title = item["roomName"]?.ToString() ?? "",
                        UserName = item["nickName"]?.ToString() ?? "",
                    });
                }
                searchResult.HasMore = relateShow.Count > 0;
            }
            return searchResult;
        }
        public async Task<List<LivePlayQuality>> GetPlayQuality(LiveRoomDetail roomDetail)
        {
            // 取流前检查播放 Cookie 是否过期，过期自动续期（单飞+失败退避）
            await DouyuSignHelper.EnsureFreshCookieAsync();
            List<LivePlayQuality> qualities = new List<LivePlayQuality>();
            var playData = await RequestPlayData(roomDetail.RoomID, rate: -1);
            _cachedPlayData = playData;
            _cachedPlayRid = roomDetail.RoomID;
            _cachedPlayAt = DateTime.Now;
            var cdns = ParseCdnCodes(playData);
            // scdn 线路稳定性较差，移到列表末尾
            var normalCdns = cdns.Where(c => !c.StartsWith("scdn")).ToList();
            normalCdns.AddRange(cdns.Where(c => c.StartsWith("scdn")));
            cdns = normalCdns;

            var multirates = playData["multirates"] as JArray;
            _cachedPlayRate = multirates != null && multirates.Count > 0
                ? multirates[0]["rate"]?.ToObject<int>() ?? -1
                : -1;
            if (multirates != null)
            {
                foreach (var item in multirates)
                {
                    qualities.Add(new LivePlayQuality()
                    {
                        Quality = item["name"]?.ToString() ?? "",
                        Data = new KeyValuePair<int, List<string>>(item["rate"]?.ToObject<int>() ?? 0, cdns),
                    });
                }
            }
            return qualities;
        }
        public async Task<List<string>> GetPlayUrls(LiveRoomDetail roomDetail, LivePlayQuality qn)
        {
            var data = (KeyValuePair<int, List<string>>)qn.Data;
            List<string> urls = new List<string>();

            // 复用 GetPlayQuality 刚拿到的取流响应中的首线路（60 秒内、同房间、同画质），
            // 切房默认画质可直接开播，不必等所有 CDN 线路逐个请求完。
            string cachedUrl = "";
            if (_cachedPlayData != null
                && _cachedPlayRid == roomDetail.RoomID
                && (DateTime.Now - _cachedPlayAt).TotalSeconds < 60
                && (data.Key == _cachedPlayRate || data.Key == -1))
            {
                cachedUrl = ParsePlayUrl(_cachedPlayData);
            }
            if (!string.IsNullOrEmpty(cachedUrl))
            {
                urls.Add(cachedUrl);
                // 其余线路后台补齐有竞态风险（Lines 已绑定），这里限时等待 1.2 秒：
                // 拿到多少算多少，慢 CDN 不再拖住开播；断流重试时会重新全量取流。
                var otherCdns = data.Value.Skip(1).ToList();
                if (otherCdns.Count > 0)
                {
                    var tasks = otherCdns.Select(item => GetUrl(roomDetail.RoomID, data.Key, item)).ToArray();
                    var all = Task.WhenAll(tasks);
                    var completed = await Task.WhenAny(all, Task.Delay(1200));
                    if (completed == all)
                    {
                        urls.AddRange(all.Result.Where(u => !string.IsNullOrEmpty(u) && !urls.Contains(u)));
                    }
                    else
                    {
                        // 已完成的先收下，未完成的放弃（后台任务自行结束）
                        foreach (var t in tasks)
                        {
                            if (t.IsCompleted && !t.IsFaulted && !string.IsNullOrEmpty(t.Result) && !urls.Contains(t.Result))
                            {
                                urls.Add(t.Result);
                            }
                        }
                    }
                }
                return urls;
            }

            await DouyuSignHelper.EnsureFreshCookieAsync();
            var allTasks = data.Value.Select(item => GetUrl(roomDetail.RoomID, data.Key, item)).ToArray();
            var results = await Task.WhenAll(allTasks);
            urls.AddRange(results.Where(u => !string.IsNullOrEmpty(u)));
            System.Diagnostics.Trace.WriteLine($"[Douyu.GetPlayUrls] fetched {urls.Count} URLs in parallel from {data.Value.Count} CDNs");
            return urls;
        }

        private async Task<string> GetUrl(string rid, int rate, string cdn = "")
        {
            try
            {
                var playData = await RequestPlayData(rid, rate, cdn);
                return ParsePlayUrl(playData);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine($"[Douyu] GetUrl failed for rid={rid}: {ex.Message}");
                return "";
            }
        }

        /// <summary>
        /// 取流：先走 getH5PlayV1（getEncryption 描述符 + MD5 签名），
        /// 失败时回退到手机端 Simple Live 同款的旧接口 getH5Play
        /// （homeH5Enc 脚本 + ub98484234 签名，经 App 层 WebView 执行）。
        /// 两条链路都失败时把各自的错误码/信息拼进异常，方便日志定位，
        /// 不再只抛一句无细节的“取流请求失败”。
        /// </summary>
        private async Task<JObject> RequestPlayData(string rid, int rate = -1, string cdn = "", bool forceRefresh = false)
        {
            Exception v1Error = null;
            for (var attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    var form = await DouyuSignHelper.BuildFormAsync(rid, rate, cdn, forceRefresh: attempt > 0 || forceRefresh);
                    var result = await HttpUtil.PostFormUrlEncodedString(
                        $"https://www.douyu.com/lapi/live/getH5PlayV1/{rid}",
                        form,
                        DouyuSignHelper.RequestHeaders(rid));
                    return ParsePlayResponse(result, "getH5PlayV1");
                }
                catch (Exception ex)
                {
                    v1Error = ex;
                }
            }

            try
            {
                return await RequestPlayDataH5(rid, rate, cdn);
            }
            catch (Exception h5Error)
            {
                throw new Exception(
                    $"斗鱼取流请求失败: getH5PlayV1[{v1Error?.Message}] getH5Play[{h5Error.Message}]",
                    h5Error);
            }
        }

        /// <summary>
        /// 手机端同款取流：拉 homeH5Enc 签名脚本，用 ub98484234(rid, did, tt)
        /// 生成签名参数后 POST getH5Play。did 与请求 Cookie 身份一致
        /// （登录态为 acf_did，见 DouyuSignHelper.DeviceId）。
        /// </summary>
        private async Task<JObject> RequestPlayDataH5(string rid, int rate, string cdn)
        {
            var scriptJson = await HttpUtil.GetString(
                $"https://www.douyu.com/swf_api/homeH5Enc?rids={rid}",
                DouyuSignHelper.RequestHeaders(rid));
            var scriptObj = JObject.Parse(scriptJson);
            var script = (scriptObj["data"] as JObject)?["room" + rid]?.ToString();
            if (string.IsNullOrEmpty(script))
            {
                throw new Exception("homeH5Enc 未返回签名脚本");
            }
            var signed = await DouyuSignRuntime.Current.GenerateSignAsync(script, rid);
            if (string.IsNullOrEmpty(signed) || signed.StartsWith("ERROR:", StringComparison.Ordinal))
            {
                throw new Exception("ub98484234 签名执行失败: " + (signed ?? "空结果"));
            }
            var form = signed
                + "&cdn=" + Uri.EscapeDataString(cdn ?? string.Empty)
                + "&rate=" + rate
                + "&ver=Douyu_223061205&iar=1&ive=1&hevc=0&fa=0";
            var result = await HttpUtil.PostFormUrlEncodedString(
                $"https://www.douyu.com/lapi/live/getH5Play/{rid}",
                form,
                DouyuSignHelper.RequestHeaders(rid));
            return ParsePlayResponse(result, "getH5Play");
        }

        private static JObject ParsePlayResponse(string result, string apiName)
        {
            var obj = JObject.Parse(result);
            var errorCode = obj["error"]?.ToObject<int>() ?? obj["code"]?.ToObject<int>() ?? -1;
            if (errorCode != 0)
            {
                throw new Exception($"{apiName} 返回错误 {errorCode}: {obj["msg"]}");
            }
            var data = obj["data"] as JObject;
            if (data == null)
            {
                throw new Exception(apiName + " 响应缺少 data");
            }
            return data;
        }

        private static List<string> ParseCdnCodes(JObject data)
        {
            var result = new List<string>();
            var cdnsWithName = data["cdnsWithName"] as JArray;
            if (cdnsWithName != null)
            {
                foreach (var item in cdnsWithName)
                {
                    var code = item["cdn"]?.ToString()?.Trim() ?? "";
                    if (!string.IsNullOrEmpty(code) && !result.Contains(code))
                    {
                        result.Add(code);
                    }
                }
            }
            var current = data["rtmp_cdn"]?.ToString()?.Trim() ?? "";
            if (!string.IsNullOrEmpty(current) && !result.Contains(current))
            {
                result.Insert(0, current);
            }
            if (result.Count == 0)
            {
                result.Add("");
            }
            return result;
        }

        /// <summary>
        /// 解析播放地址。rtmp_live 可能是完整签名地址或相对路径(需与 rtmp_url/flv_url 拼接)，
        /// 裸 CDN 目录不是合法播放输入，必须拦截。
        /// </summary>
        private static string ParsePlayUrl(JObject data)
        {
            var live = System.Net.WebUtility.HtmlDecode(data["rtmp_live"]?.ToString()?.Trim() ?? "");
            if (IsPlayableUrl(live)) return ExtendWsExpiry(live);

            foreach (var baseKey in new[] { "rtmp_url", "flv_url" })
            {
                var baseUrl = System.Net.WebUtility.HtmlDecode(data[baseKey]?.ToString()?.Trim() ?? "");
                if (string.IsNullOrEmpty(baseUrl) || string.IsNullOrEmpty(live)) continue;
                var combined = baseUrl.TrimEnd('/') + "/" + live.TrimStart('/');
                if (IsPlayableUrl(combined)) return ExtendWsExpiry(combined);
            }

            foreach (var key in new[] { "player_1", "stream_url", "url" })
            {
                var value = System.Net.WebUtility.HtmlDecode(data[key]?.ToString()?.Trim() ?? "");
                if (IsPlayableUrl(value)) return ExtendWsExpiry(value);
            }

            var flvUrl = System.Net.WebUtility.HtmlDecode(data["flv_url"]?.ToString()?.Trim() ?? "");
            if (IsDirectMediaUrl(flvUrl)) return ExtendWsExpiry(flvUrl);
            return "";
        }

        /// <summary>
        /// ws 线路地址默认 expire=300（5 分钟），是“几分钟就断”的常见诱因之一；
        /// 追加 expire=0 延长（与手机端 Simple Live 社区方案一致）。
        /// </summary>
        private static string ExtendWsExpiry(string url)
        {
            if (!string.IsNullOrEmpty(url)
                && url.Contains("expire=300")
                && url.Contains("fcdn=ws")
                && !url.Contains("expire=0"))
            {
                return url + "&expire=0";
            }
            return url;
        }

        private static bool IsPlayableUrl(string value)
        {
            if (string.IsNullOrEmpty(value)) return false;
            Uri uri;
            if (!Uri.TryCreate(value, UriKind.Absolute, out uri)) return false;
            return !string.IsNullOrEmpty(uri.Host) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps || uri.Scheme == "rtmp");
        }

        private static bool IsDirectMediaUrl(string value)
        {
            if (!IsPlayableUrl(value)) return false;
            var path = new Uri(value).AbsolutePath.ToLowerInvariant();
            return path.EndsWith(".flv") || path.EndsWith(".m3u8") || path.EndsWith(".mp4");
        }
        public async Task<LiveStatusType> GetLiveStatus(object roomId)
        {
            var roomInfo = await GetRoomInfo(roomId.ToString());
            var showStatus = roomInfo["show_status"].ToInt32();
            var videoLoop = roomInfo["videoLoop"].ToInt32();
            
            if (showStatus == 1 && videoLoop != 1)
                return LiveStatusType.Live;
            if (videoLoop == 1)
                return LiveStatusType.Replay;
            return LiveStatusType.Offline;
        }
        public Task<List<LiveSuperChatMessage>> GetSuperChatMessages(object roomId)
        {
            return Task.FromResult(new List<LiveSuperChatMessage>());
        }

        private int ParseHotNum(string hn)
        {
            try
            {
                var num = double.Parse(hn.Replace("万", ""));
                if (hn.Contains("万"))
                {
                    num = num * 10000;
                }
                return int.Parse(num.ToString());
            }
            catch (Exception)
            {
                return -999;
            }

        }
    }


}

