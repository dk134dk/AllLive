using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace AllLive.Core.Helper
{
    /// <summary>
    /// 斗鱼 H5 取流签名：getEncryption 服务端描述符 + 纯托管 MD5，无 JS 依赖。
    /// 斗鱼 H5 流地址为 wsAuth 短签名(5 分钟) URL，断流重连需重新走签名取流。
    /// </summary>
    public static class DouyuSignHelper
    {
        private const string ApiGetEncryption = "https://www.douyu.com/wgapi/livenc/liveweb/websec/getEncryption";
        private const int ExpirySafetySeconds = 30;
        private const int MaximumCacheAgeSeconds = 5 * 60;

        public const string UserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/128.0.0.0 Safari/537.36";

        private static readonly SemaphoreSlim Sync = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim RenewSync = new SemaphoreSlim(1, 1);
        private static JObject _encKey;
        private static long _encKeyFetchedAtSeconds;
        private static string _encKeyDeviceId = string.Empty;
        private static string _processFallbackDeviceId = GenerateDeviceId();
        private static string _accountCookie = string.Empty;
        private static string _anonymousDeviceId = string.Empty;
        private static DateTime _lastRenewFailureUtc = DateTime.MinValue;

        /// <summary>
        /// 可选的斗鱼账号播放 Cookie（扫码登录后由 safeAuth 换取，或手动粘贴），
        /// 为空时保持匿名取流。Cookie 原样保留，签名 did 取其中的 acf_did，
        /// 保证签名身份与账号会话身份一致。
        /// </summary>
        public static string AccountCookie
        {
            get { return _accountCookie; }
            set { _accountCookie = (value ?? string.Empty).Trim(); }
        }

        /// <summary>
        /// 本设备持久化的匿名设备号（32 位 hex），由 App 层首次生成并落盘后注入。
        /// 匿名请求不再共用写死的共享 did，避免被风控当作同一“设备”掐流。
        /// </summary>
        public static string AnonymousDeviceId
        {
            get { return _anonymousDeviceId; }
            set { _anonymousDeviceId = (value ?? string.Empty).Trim(); }
        }

        /// <summary>
        /// 播放 Cookie 过期时的续期回调，由 App 层注入（用 LTP0/dy_did 经 safeAuth 换新）。
        /// 返回新 Cookie 并负责落盘；返回 null/空或抛错时沿用现有 Cookie。
        /// </summary>
        public static Func<Task<string>> OnCookieExpired { get; set; }

        /// <summary>
        /// 参与签名的设备号：优先登录 Cookie 的 acf_did（与请求 Cookie 身份一致），
        /// 其次 App 注入的持久化匿名 did，最后进程内随机值。
        /// </summary>
        public static string DeviceId
        {
            get
            {
                var fromCookie = DouyuPassport.CookieValue(_accountCookie, "acf_did");
                if (!string.IsNullOrEmpty(fromCookie)) return fromCookie;
                if (!string.IsNullOrEmpty(_anonymousDeviceId)) return _anonymousDeviceId;
                return _processFallbackDeviceId;
            }
        }

        /// <summary>
        /// 取流前检查播放 Cookie 有效期（acf_jwt_token 的 JWT exp，约 7 天），
        /// 过期且有续期回调时触发一次续期；并发取流共享同一次续期（单飞），
        /// 续期失败后 5 分钟内不重复请求 Passport，避免触发风控。
        /// </summary>
        public static async Task EnsureFreshCookieAsync()
        {
            // Cookie 为空但持有续期凭据时同样尝试换票（扫码换票失败/同步只带凭据的场景）；
            // 无凭据时回调返回 null 并进入退避，不会频繁请求
            if (!DouyuPassport.IsPlayCookieExpired(_accountCookie))
            {
                return;
            }
            var renew = OnCookieExpired;
            if (renew == null) return;
            if (DateTime.UtcNow - _lastRenewFailureUtc < TimeSpan.FromMinutes(5))
            {
                return;
            }
            await RenewSync.WaitAsync().ConfigureAwait(false);
            try
            {
                // 等待期间可能已被其他取流续期
                if (!DouyuPassport.IsPlayCookieExpired(_accountCookie))
                {
                    return;
                }
                if (DateTime.UtcNow - _lastRenewFailureUtc < TimeSpan.FromMinutes(5))
                {
                    return;
                }
                var renewed = await renew().ConfigureAwait(false);
                if (!string.IsNullOrEmpty(renewed))
                {
                    AccountCookie = renewed;
                }
                else
                {
                    _lastRenewFailureUtc = DateTime.UtcNow;
                }
            }
            catch
            {
                // 续期失败沿用现有 Cookie，由播放器重连/换线路兜底；不记录凭据
                _lastRenewFailureUtc = DateTime.UtcNow;
            }
            finally
            {
                RenewSync.Release();
            }
        }

        private static long NowSeconds() => Utils.GetTimestamp();

        public static string GenerateDeviceId()
        {
            var bytes = new byte[16];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }
            var sb = new StringBuilder(32);
            foreach (var b in bytes)
            {
                sb.Append(b.ToString("x2"));
            }
            return sb.ToString();
        }

        /// <summary>组装请求头，Cookie 中的 dy_did/acf_did 始终与签名 did 一致。</summary>
        public static Dictionary<string, string> RequestHeaders(string roomId = "")
        {
            var referer = string.IsNullOrEmpty(roomId) ? "https://www.douyu.com/" : $"https://www.douyu.com/{roomId}";
            return new Dictionary<string, string>
            {
                { "accept", "application/json, text/plain, */*" },
                { "origin", "https://www.douyu.com" },
                { "referer", referer },
                { "user-agent", UserAgent },
                { "cookie", CookieHeader() },
            };
        }

        /// <summary>
        /// 组装请求 Cookie：登录 Cookie 原样保留（同名键只保留第一个），
        /// 缺失 dy_did/acf_did 时才补上与签名一致的设备号，
        /// 保证匿名请求也带稳定设备身份、登录请求身份不被改写。
        /// </summary>
        public static string CookieHeader()
        {
            var fields = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var normalized = (AccountCookie ?? string.Empty).Trim();
            if (normalized.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            {
                normalized = normalized.Substring("Cookie:".Length).TrimStart();
            }
            foreach (var piece in normalized.Split(';'))
            {
                var sep = piece.IndexOf('=');
                if (sep <= 0) continue;
                var name = piece.Substring(0, sep).Trim();
                if (name.Length == 0 || seen.Contains(name)) continue;
                seen.Add(name);
                fields.Add(name + "=" + piece.Substring(sep + 1).Trim());
            }
            var did = DeviceId;
            if (!seen.Contains("dy_did"))
            {
                fields.Add("dy_did=" + did);
            }
            if (!seen.Contains("acf_did"))
            {
                fields.Add("acf_did=" + did);
            }
            return string.Join("; ", fields);
        }

        private static long ParseLongToken(JToken token)
        {
            if (token == null) return 0;
            long value;
            if (long.TryParse(token.ToString().Trim(), out value)) return value;
            double d;
            if (double.TryParse(token.ToString().Trim(), out d)) return (long)d;
            return 0;
        }

        /// <summary>expire_at 可能是秒、毫秒或字符串数字，统一归一化为秒。</summary>
        private static long NormalizeExpireAtSeconds(JObject key)
        {
            var raw = ParseLongToken(key?["expire_at"]);
            if (raw > 100000000000L) return raw / 1000; // 毫秒
            return raw;
        }

        private static bool IsEncryptionKeyUsable(JObject key, long nowSeconds, int safetySeconds = ExpirySafetySeconds)
        {
            if (key == null) return false;
            var expiresAt = NormalizeExpireAtSeconds(key);
            var encTime = ParseLongToken(key["enc_time"]);
            // expire_at 缺失/为 0 时不直接判死：描述符本身可能仍可用，
            // 交给 getH5PlayV1 返回结果判断；明确已过期才拒绝。
            var notExpired = expiresAt == 0 || expiresAt > nowSeconds + safetySeconds;
            return notExpired
                && encTime > 0
                && encTime <= 100
                && !string.IsNullOrEmpty(key["key"]?.ToString())
                && !string.IsNullOrEmpty(key["rand_str"]?.ToString())
                && !string.IsNullOrEmpty(key["enc_data"]?.ToString());
        }

        /// <summary>描述符校验失败时的安全摘要：不含 key/rand_str/enc_data 的值。</summary>
        private static string DescribeEncryptionResponse(JObject root, JObject data, string did)
        {
            var keys = data == null ? "(no data)" : string.Join(",", data.Properties().Select(p => p.Name));
            var didKind = string.IsNullOrEmpty(did) ? "empty"
                : (did.Length == 32 && did.All(Uri.IsHexDigit) ? "32hex" : "len" + did.Length);
            return "error=" + (root?["error"]?.ToString() ?? "?")
                + " code=" + (root?["code"]?.ToString() ?? "?")
                + " msg=" + (root?["msg"]?.ToString() ?? root?["message"]?.ToString() ?? "?")
                + " dataKeys=[" + keys + "]"
                + " expire_at=" + (data?["expire_at"]?.ToString() ?? "?")
                + " enc_time=" + (data?["enc_time"]?.ToString() ?? "?")
                + " is_special=" + (data?["is_special"]?.ToString() ?? "?")
                + " hasKey=" + (!string.IsNullOrEmpty(data?["key"]?.ToString()))
                + " hasRand=" + (!string.IsNullOrEmpty(data?["rand_str"]?.ToString()))
                + " hasEncData=" + (!string.IsNullOrEmpty(data?["enc_data"]?.ToString()))
                + " did=" + didKind;
        }

        private static async Task EnsureEncryptionKeyAsync(bool forceRefresh = false)
        {
            // 描述符与 did 绑定：登录/登出导致 did 变化时缓存必须失效
            var did = DeviceId;
            var now = NowSeconds();
            if (!forceRefresh &&
                string.Equals(_encKeyDeviceId, did, StringComparison.Ordinal) &&
                now - _encKeyFetchedAtSeconds < MaximumCacheAgeSeconds &&
                IsEncryptionKeyUsable(_encKey, now))
            {
                return;
            }

            await Sync.WaitAsync().ConfigureAwait(false);
            try
            {
                did = DeviceId;
                now = NowSeconds();
                if (!forceRefresh &&
                    string.Equals(_encKeyDeviceId, did, StringComparison.Ordinal) &&
                    now - _encKeyFetchedAtSeconds < MaximumCacheAgeSeconds &&
                    IsEncryptionKeyUsable(_encKey, now))
                {
                    return;
                }

                var json = await HttpUtil.GetString(
                    ApiGetEncryption,
                    RequestHeaders(),
                    new Dictionary<string, string> { { "did", did } }).ConfigureAwait(false);
                var root = JObject.Parse(json);
                var data = root?["data"] as JObject;
                if (data == null || !IsEncryptionKeyUsable(data, NowSeconds()))
                {
                    throw new Exception("斗鱼加密描述符无效或已过期: " + DescribeEncryptionResponse(root, data, did));
                }
                _encKey = data;
                _encKeyDeviceId = did;
                _encKeyFetchedAtSeconds = NowSeconds();
            }
            finally
            {
                Sync.Release();
            }
        }

        /// <summary>
        /// 构建 getH5PlayV1 的表单字符串。值不做预编码，由 PostFormAsync 统一编码一次。
        /// </summary>
        public static async Task<string> BuildFormAsync(string roomId, int rate = -1, string cdn = "", bool forceRefresh = false)
        {
            await EnsureEncryptionKeyAsync(forceRefresh).ConfigureAwait(false);
            var key = _encKey;
            var randStr = key["rand_str"].ToString();
            var encTime = key["enc_time"].ToObject<int>();
            var isSpecial = key["is_special"]?.ToObject<int>() ?? 0;
            var tt = NowSeconds();
            var salt = isSpecial == 1 ? string.Empty : roomId + tt.ToString();

            var secret = randStr;
            for (var i = 0; i < encTime; i++)
            {
                secret = Utils.ToMD5(secret + key["key"]);
            }
            var auth = Utils.ToMD5(secret + key["key"] + salt);

            var fields = new Dictionary<string, string>
            {
                { "enc_data", key["enc_data"].ToString() },
                { "tt", tt.ToString() },
                { "did", DeviceId },
                { "auth", auth },
                { "cdn", cdn ?? string.Empty },
                { "rate", rate.ToString() },
                { "hevc", "0" },
                { "fa", "0" },
                { "ive", "0" },
                { "ver", "Douyu_new" },
                { "iar", "0" },
            };
            return Utils.BuildQueryString(fields);
        }
    }
}
