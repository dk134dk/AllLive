using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace AllLive.Core.Helper
{
    public enum DouyuQrStatus
    {
        Waiting,
        Scanned,
        Expired,
        Authorized
    }

    /// <summary>
    /// 斗鱼 Passport 协议工具：扫码登录与播放 Cookie 续期。
    ///
    /// 协议要点（与手机端 Simple Live 社区 fork 验证过的流程一致，按协议用 C# 重写）：
    /// - 扫码在 Passport 专用会话中完成，确认响应的 Set-Cookie 下发续期凭据 LTP0 / dy_did；
    /// - 播放 Cookie 含 acf_jwt_token，过期时间在 JWT payload 的 exp（约 7 天），
    ///   过期后用 LTP0 + dy_did 调 safeAuth 换取新 Cookie，无需重新扫码；
    /// - 所有请求手动跟随重定向并逐跳吸收 Set-Cookie，自动跳转会丢中间响应头；
    /// - 跳转地址只允许 https 的 *.douyu.com，防止被带偏到第三方站点。
    /// 本类不记录任何 Cookie 值到日志。
    /// </summary>
    public static class DouyuPassport
    {
        public const string PassportUserAgent =
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Safari/537.36";

        internal static HttpClient CreateClient()
        {
            var handler = new HttpClientHandler
            {
                AllowAutoRedirect = false,
                UseCookies = false,
                AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
            };
            return new HttpClient(handler)
            {
                Timeout = TimeSpan.FromSeconds(15)
            };
        }

        internal static bool IsDouyuHttpsUri(Uri uri)
        {
            return uri != null
                && string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase)
                && (string.Equals(uri.Host, "douyu.com", StringComparison.OrdinalIgnoreCase)
                    || uri.Host.EndsWith(".douyu.com", StringComparison.OrdinalIgnoreCase));
        }

        /// <summary>从 Cookie 串中解析指定键的值（缺失返回空串，键名大小写不敏感）。</summary>
        public static string CookieValue(string cookie, string name)
        {
            if (string.IsNullOrEmpty(cookie) || string.IsNullOrEmpty(name))
            {
                return string.Empty;
            }
            foreach (var part in cookie.Split(';'))
            {
                var pair = part.Trim();
                var idx = pair.IndexOf('=');
                if (idx <= 0) continue;
                if (string.Equals(pair.Substring(0, idx).Trim(), name, StringComparison.OrdinalIgnoreCase))
                {
                    return pair.Substring(idx + 1).Trim();
                }
            }
            return string.Empty;
        }

        /// <summary>解析播放 Cookie 中 acf_jwt_token 的过期时间（UTC），无法解析返回 null。</summary>
        public static DateTime? GetPlayCookieExpiryUtc(string cookie)
        {
            var jwt = CookieValue(cookie, "acf_jwt_token");
            if (string.IsNullOrEmpty(jwt)) return null;
            try
            {
                var parts = jwt.Split('.');
                if (parts.Length < 2) return null;
                var payload = parts[1].Replace('-', '+').Replace('_', '/');
                switch (payload.Length % 4)
                {
                    case 2: payload += "=="; break;
                    case 3: payload += "="; break;
                }
                var json = Encoding.UTF8.GetString(Convert.FromBase64String(payload));
                var exp = JObject.Parse(json)["exp"];
                if (exp == null) return null;
                var seconds = exp.ToObject<long>();
                return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(seconds);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>播放 Cookie 是否已过期：以 acf_jwt_token 的 JWT exp 为准，无 JWT 视为过期。</summary>
        public static bool IsPlayCookieExpired(string cookie)
        {
            var expiry = GetPlayCookieExpiryUtc(cookie);
            if (expiry == null) return true;
            return DateTime.UtcNow >= expiry.Value;
        }

        private const string SafeAuthUrl = "https://passport.douyu.com/lapi/passport/iframe/safeAuth";
        private const int RenewMaxHops = 6;

        /// <summary>
        /// 用续期凭据换取新的播放 Cookie。
        /// safeAuth 第一跳返回 302 到 www.douyu.com 的一次性登录地址，
        /// 真正的 acf_* 登录 Cookie 在第二跳下发，safeAuth 本身不重发 LTP0，
        /// 因此逐跳跟随 302 并累积每一跳的 Set-Cookie。
        /// </summary>
        public static async Task<string> RefreshPlayCookieAsync(string dyDid, string ltp0, CancellationToken cancellationToken = default(CancellationToken))
        {
            if (string.IsNullOrEmpty(dyDid) || string.IsNullOrEmpty(ltp0))
            {
                throw new InvalidOperationException("斗鱼续期凭据缺失，请重新扫码登录");
            }
            using (var client = CreateClient())
            {
                var now = Utils.GetTimestampMs().ToString();
                var uri = new Uri(SafeAuthUrl + "?client_id=1&t=" + now + "&_=" + now + "&callback=axiosJsonpCallback");
                var fields = new List<KeyValuePair<string, string>>();
                var hops = 0;
                var finalStatus = 0;
                while (hops < RenewMaxHops)
                {
                    hops++;
                    using (var request = new HttpRequestMessage(HttpMethod.Get, uri))
                    {
                        request.Headers.TryAddWithoutValidation("User-Agent", PassportUserAgent);
                        request.Headers.TryAddWithoutValidation("Referer", "https://www.douyu.com/");
                        request.Headers.TryAddWithoutValidation("Origin", "https://www.douyu.com");
                        request.Headers.TryAddWithoutValidation("Accept", "*/*");
                        request.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                        // 每一跳都带上原始凭据：换票链后段靠 LTP0 认人
                        request.Headers.TryAddWithoutValidation("Cookie", "dy_did=" + dyDid + "; LTP0=" + ltp0);
                        using (var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false))
                        {
                            CollectSetCookieFields(response, fields);
                            finalStatus = (int)response.StatusCode;
                            if (finalStatus >= 300 && finalStatus < 400)
                            {
                                var location = response.Headers.Location;
                                if (location == null) break;
                                uri = ResolveDouyuRedirect(uri, location.ToString());
                                continue;
                            }
                            break;
                        }
                    }
                }
                var cookie = JoinCookieFields(fields);
                if (!IsRenewedCookieUsable(cookie))
                {
                    // 只记录字段名，不记录值
                    var names = new List<string>();
                    foreach (var field in fields) names.Add(field.Key);
                    System.Diagnostics.Trace.WriteLine(
                        "[DouyuPassport] safeAuth 未换到可用 Cookie: hops=" + hops
                        + " status=" + finalStatus + " fields=" + string.Join(",", names));
                    throw new InvalidOperationException("斗鱼续期失败，请重新扫码登录");
                }
                return cookie;
            }
        }

        private static bool IsRenewedCookieUsable(string cookie)
        {
            if (string.IsNullOrEmpty(cookie)) return false;
            if (!string.IsNullOrEmpty(CookieValue(cookie, "acf_jwt_token")))
            {
                return !IsPlayCookieExpired(cookie);
            }
            return !string.IsNullOrEmpty(CookieValue(cookie, "acf_uid"))
                && !string.IsNullOrEmpty(CookieValue(cookie, "acf_auth"));
        }

        internal static Uri ResolveDouyuRedirect(Uri baseUri, string location)
        {
            var raw = (location ?? string.Empty).Trim();
            if (raw.StartsWith("//", StringComparison.Ordinal))
            {
                raw = baseUri.Scheme + ":" + raw;
            }
            var next = new Uri(baseUri, raw);
            if (!IsDouyuHttpsUri(next))
            {
                throw new InvalidOperationException("斗鱼登录地址无效");
            }
            return next;
        }

        internal static string JoinCookieFields(List<KeyValuePair<string, string>> fields)
        {
            var parts = new List<string>();
            foreach (var field in fields)
            {
                parts.Add(field.Key + "=" + field.Value);
            }
            return string.Join("; ", parts);
        }

        /// <summary>累积一跳响应的 Set-Cookie：空值 / Max-Age=0 / 已过期视为删除，其余按名覆盖。</summary>
        internal static void CollectSetCookieFields(HttpResponseMessage response, List<KeyValuePair<string, string>> fields)
        {
            foreach (var raw in GetSetCookieHeaders(response))
            {
                string name;
                string value;
                bool cleared;
                if (!TryParseSetCookie(raw, out name, out value, out cleared))
                {
                    continue;
                }
                fields.RemoveAll(f => string.Equals(f.Key, name, StringComparison.OrdinalIgnoreCase));
                if (cleared || string.IsNullOrEmpty(value))
                {
                    continue;
                }
                fields.Add(new KeyValuePair<string, string>(name, value));
            }
        }

        internal static IEnumerable<string> GetSetCookieHeaders(HttpResponseMessage response)
        {
            IEnumerable<string> values;
            if (response.Headers.TryGetValues("Set-Cookie", out values))
            {
                foreach (var value in values)
                {
                    foreach (var item in SplitCombinedSetCookie(value))
                    {
                        yield return item;
                    }
                }
            }
        }

        /// <summary>
        /// 部分 HTTP 栈会把多条 Set-Cookie 用逗号合并成一条，而 Expires 属性本身也含逗号。
        /// 启发式拆分：逗号后紧跟 "token=" 且逗号前已有 ';' 时，视为新一条 Cookie 的开始。
        /// </summary>
        internal static IEnumerable<string> SplitCombinedSetCookie(string combined)
        {
            if (string.IsNullOrEmpty(combined)) yield break;
            var start = 0;
            for (var i = 0; i < combined.Length; i++)
            {
                if (combined[i] != ',') continue;
                var rest = combined.Substring(i + 1).TrimStart();
                var eq = rest.IndexOf('=');
                var semi = rest.IndexOf(';');
                if (eq <= 0) continue;
                if (semi >= 0 && semi < eq) continue;
                var name = rest.Substring(0, eq).Trim();
                if (name.Length == 0 || name.IndexOf(' ') >= 0) continue;
                if (combined.Substring(start, i - start).IndexOf(';') < 0) continue;
                yield return combined.Substring(start, i - start).Trim();
                start = i + 1;
            }
            yield return combined.Substring(start).Trim();
        }

        internal static bool TryParseSetCookie(string raw, out string name, out string value, out bool cleared)
        {
            name = string.Empty;
            value = string.Empty;
            cleared = false;
            if (string.IsNullOrWhiteSpace(raw)) return false;
            var segments = raw.Split(';');
            var first = segments[0].Trim();
            var idx = first.IndexOf('=');
            if (idx <= 0) return false;
            name = first.Substring(0, idx).Trim();
            value = first.Substring(idx + 1).Trim();
            if (name.Length == 0) return false;
            for (var i = 1; i < segments.Length; i++)
            {
                var attr = segments[i].Trim();
                var eq = attr.IndexOf('=');
                var attrName = (eq >= 0 ? attr.Substring(0, eq) : attr).Trim();
                var attrValue = eq >= 0 ? attr.Substring(eq + 1).Trim() : string.Empty;
                if (string.Equals(attrName, "max-age", StringComparison.OrdinalIgnoreCase))
                {
                    long maxAge;
                    if (long.TryParse(attrValue, out maxAge) && maxAge <= 0)
                    {
                        cleared = true;
                    }
                }
                else if (string.Equals(attrName, "expires", StringComparison.OrdinalIgnoreCase))
                {
                    DateTime expires;
                    if (DateTime.TryParse(attrValue, System.Globalization.CultureInfo.InvariantCulture,
                            System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                            out expires)
                        && expires <= DateTime.UtcNow)
                    {
                        cleared = true;
                    }
                }
            }
            return true;
        }

        internal static JObject ParseJsonOrJsonp(string text)
        {
            text = (text ?? string.Empty).Trim();
            if (!text.StartsWith("{", StringComparison.Ordinal))
            {
                var match = Regex.Match(text, @"^[\w.$]+\s*\(([\s\S]*)\)\s*;?$");
                if (!match.Success)
                {
                    throw new InvalidOperationException("斗鱼登录响应无效");
                }
                text = match.Groups[1].Value;
            }
            return JObject.Parse(text);
        }
    }

    /// <summary>一次扫码登录会话：生成二维码 → 轮询 → 拿到续期凭据。用完 Dispose。</summary>
    public sealed class DouyuPassportSession : IDisposable
    {
        private static readonly Uri PassportBase = new Uri("https://passport.douyu.com/");
        private readonly HttpClient _client = DouyuPassport.CreateClient();
        private readonly List<KeyValuePair<string, string>> _sessionCookies = new List<KeyValuePair<string, string>>();
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private string _code = string.Empty;

        /// <summary>确认登录后拿到的续期设备号。</summary>
        public string Did
        {
            get { return GetSessionCookie("dy_did"); }
        }

        /// <summary>确认登录后拿到的续期凭据。</summary>
        public string Ltp0
        {
            get { return GetSessionCookie("LTP0"); }
        }

        private string GetSessionCookie(string name)
        {
            foreach (var field in _sessionCookies)
            {
                if (string.Equals(field.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    return field.Value;
                }
            }
            return string.Empty;
        }

        private void SetSessionCookie(string name, string value)
        {
            _sessionCookies.RemoveAll(f => string.Equals(f.Key, name, StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrEmpty(value))
            {
                _sessionCookies.Add(new KeyValuePair<string, string>(name, value));
            }
        }

        /// <summary>生成登录二维码，返回二维码内容（用斗鱼 App 扫码确认）。</summary>
        public async Task<string> GenerateQrCodeAsync()
        {
            _sessionCookies.Clear();
            _code = string.Empty;
            // 官方页面生成二维码前先取设备号
            var device = await PassportRequestAsync(
                new Uri(PassportBase, "/lapi/did/api/get?client_id=1&callback=slive_did"),
                null).ConfigureAwait(false);
            var deviceId = device["data"]?["did"]?.ToString() ?? string.Empty;
            SetSessionCookie("dy_did", deviceId);
            var result = await PassportRequestAsync(
                new Uri(PassportBase, "/scan/generateCode"),
                new List<KeyValuePair<string, string>>
                {
                    new KeyValuePair<string, string>("client_id", "1"),
                    new KeyValuePair<string, string>("isMultiAccount", "0")
                }).ConfigureAwait(false);
            var code = result["data"]?["code"]?.ToString();
            var url = result["data"]?["url"]?.ToString();
            if ((result["error"]?.ToObject<int>() ?? -1) != 0
                || string.IsNullOrEmpty(code) || string.IsNullOrEmpty(url))
            {
                throw new InvalidOperationException("斗鱼二维码生成失败，请刷新重试");
            }
            _code = code;
            return url;
        }

        /// <summary>轮询扫码状态。Authorized 时 Did/Ltp0 已就绪。</summary>
        public async Task<DouyuQrStatus> PollAsync()
        {
            if (string.IsNullOrEmpty(_code))
            {
                return DouyuQrStatus.Expired;
            }
            var result = await PassportRequestAsync(
                new Uri(PassportBase, "/japi/scan/auth?code=" + Uri.EscapeDataString(_code)
                    + "&time=" + Utils.GetTimestampMs()),
                null).ConfigureAwait(false);
            var error = result["error"]?.ToObject<int>() ?? int.MinValue;
            switch (error)
            {
                case -2:
                    return DouyuQrStatus.Waiting;
                case 1:
                    return DouyuQrStatus.Scanned;
                case -1:
                    return DouyuQrStatus.Expired;
                case 0:
                    var url = result["data"]?["url"]?.ToString() ?? string.Empty;
                    if (string.IsNullOrEmpty(url))
                    {
                        throw new InvalidOperationException("斗鱼未返回登录确认地址，请刷新二维码重试");
                    }
                    var confirmationUri = new Uri(PassportBase, url);
                    var separator = string.IsNullOrEmpty(confirmationUri.Query) ? "?" : "&";
                    confirmationUri = new Uri(confirmationUri + separator + "callback=appClient_json_callback");
                    var confirmation = await PassportRequestAsync(confirmationUri, null).ConfigureAwait(false);
                    if ((confirmation["error"]?.ToObject<int>() ?? -1) != 0
                        || string.IsNullOrEmpty(Did) || string.IsNullOrEmpty(Ltp0))
                    {
                        throw new InvalidOperationException("斗鱼未返回续期凭据，请刷新二维码重试");
                    }
                    _code = string.Empty;
                    return DouyuQrStatus.Authorized;
                default:
                    throw new InvalidOperationException("斗鱼暂时无法确认登录，请刷新重试");
            }
        }

        private async Task<JObject> PassportRequestAsync(Uri uri, List<KeyValuePair<string, string>> form)
        {
            for (var redirects = 0; redirects < 5; redirects++)
            {
                if (!DouyuPassport.IsDouyuHttpsUri(uri))
                {
                    throw new InvalidOperationException("斗鱼登录地址无效");
                }
                using (var request = new HttpRequestMessage(form == null ? HttpMethod.Get : HttpMethod.Post, uri))
                {
                    request.Headers.TryAddWithoutValidation("Referer", PassportBase.ToString());
                    request.Headers.TryAddWithoutValidation("Origin", "https://passport.douyu.com");
                    request.Headers.TryAddWithoutValidation("User-Agent", DouyuPassport.PassportUserAgent);
                    if (_sessionCookies.Count > 0)
                    {
                        request.Headers.TryAddWithoutValidation("Cookie", DouyuPassport.JoinCookieFields(_sessionCookies));
                    }
                    if (form != null)
                    {
                        request.Content = new FormUrlEncodedContent(form);
                    }
                    using (var response = await _client.SendAsync(request, _cts.Token).ConfigureAwait(false))
                    {
                        DouyuPassport.CollectSetCookieFields(response, _sessionCookies);
                        var status = (int)response.StatusCode;
                        if (status >= 300 && status < 400)
                        {
                            var location = response.Headers.Location;
                            if (location == null)
                            {
                                throw new InvalidOperationException("斗鱼登录跳转失败");
                            }
                            uri = DouyuPassport.ResolveDouyuRedirect(uri, location.ToString());
                            form = null;
                            continue;
                        }
                        if (status >= 400)
                        {
                            throw new InvalidOperationException("斗鱼登录请求失败（HTTP " + status + "）");
                        }
                        var text = await response.Content.ReadAsStringAsync().ConfigureAwait(false);
                        return DouyuPassport.ParseJsonOrJsonp(text);
                    }
                }
            }
            throw new InvalidOperationException("斗鱼登录跳转次数过多");
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            _sessionCookies.Clear();
            _code = string.Empty;
            _client.Dispose();
            _cts.Dispose();
        }
    }
}
