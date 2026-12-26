using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using WebSocketSharp;

namespace AllLive.Core.Danmaku
{
    /// <summary>
    /// 斗鱼发弹幕客户端：走网页版 misc/proxy WebSocket + STT 协议，
    /// 与收弹幕的 danmuproxy 是两条连接。登录包用 acf_* Cookie 字段认证。
    /// 仅在用户主动发送时连接，失败不影响播放与收弹幕。
    /// </summary>
    public class DouyuSendClient : IDisposable
    {
        public static Action<string> OnDiagnostic { get; set; }

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private WebSocket _ws;
        private string _roomId;
        private string _cookie;
        private TaskCompletionSource<string> _loginTcs;
        private TaskCompletionSource<string> _chatTcs;
        private Timer _keepalive;

        private static string GetCookieValue(string cookie, string name)
        {
            if (string.IsNullOrEmpty(cookie)) return "";
            foreach (var part in cookie.Split(';'))
            {
                var kv = part.Trim();
                var idx = kv.IndexOf('=');
                if (idx > 0 && kv.Substring(0, idx).Trim() == name)
                {
                    return Uri.UnescapeDataString(kv.Substring(idx + 1).Trim());
                }
            }
            return "";
        }

        private static string Md5(string input)
        {
            using (var md5 = MD5.Create())
            {
                var bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder();
                foreach (var b in bytes) sb.Append(b.ToString("x2"));
                return sb.ToString();
            }
        }

        private static string Escape(string s)
        {
            return (s ?? "").Replace("@", "@A").Replace("/", "@S");
        }

        private static byte[] Serialize(string body)
        {
            var bodyBuffer = Encoding.UTF8.GetBytes(body);
            using (var ms = new MemoryStream(bodyBuffer.Length + 13))
            using (var writer = new BinaryWriter(ms))
            {
                writer.Write(4 + 4 + bodyBuffer.Length + 1);
                writer.Write(4 + 4 + bodyBuffer.Length + 1);
                writer.Write((short)689);
                writer.Write((byte)0);
                writer.Write((byte)0);
                writer.Write(bodyBuffer);
                writer.Write((byte)0);
                return ms.ToArray();
            }
        }

        private static Dictionary<string, string> ParseStt(byte[] raw)
        {
            var result = new Dictionary<string, string>();
            if (raw == null || raw.Length <= 12) return result;
            var text = Encoding.UTF8.GetString(raw, 12, raw.Length - 13);
            foreach (var part in text.Split('/'))
            {
                var idx = part.IndexOf("@=", StringComparison.Ordinal);
                if (idx > 0)
                {
                    result[part.Substring(0, idx)] = part.Substring(idx + 2).Replace("@S", "/").Replace("@A", "@");
                }
            }
            return result;
        }

        private async Task EnsureConnectedAsync(string roomId, string cookie)
        {
            if (_ws != null && _ws.IsAlive && _roomId == roomId && _cookie == cookie)
            {
                return;
            }
            DisposeSocket();
            _roomId = roomId;
            _cookie = cookie;

            var serverUrls = new List<string>();
            using (var http = new HttpClient())
            {
                var json = await http.GetStringAsync("https://www.douyu.com/swf_api/getProxyServer").ConfigureAwait(false);
                var servers = JObject.Parse(json)["servers"] as JArray;
                if (servers == null || servers.Count == 0)
                {
                    throw new Exception("获取斗鱼发送服务器失败");
                }
                foreach (var s in servers)
                {
                    serverUrls.Add($"ws://{s["ip"]}:{s["port"]}/");
                    serverUrls.Add($"wss://{s["ip"]}:{s["port"]}/");
                }
            }

            Exception lastError = null;
            foreach (var serverUrl in serverUrls)
            {
                try
                {
                    await ConnectAndLoginAsync(serverUrl, roomId, cookie).ConfigureAwait(false);
                    return;
                }
                catch (Exception ex)
                {
                    lastError = ex;
                    OnDiagnostic?.Invoke($"[DouyuSend] {serverUrl} 失败: {ex.Message}");
                    DisposeSocket();
                }
            }
            throw new Exception("连接斗鱼发送服务器失败：" + (lastError?.Message ?? ""));
        }

        private async Task ConnectAndLoginAsync(string serverUrl, string roomId, string cookie)
        {
            OnDiagnostic?.Invoke($"[DouyuSend] connect {serverUrl} room={roomId}");
            _loginTcs = new TaskCompletionSource<string>();
            _ws = new WebSocket(serverUrl);
            _ws.Origin = "https://www.douyu.com";
            _ws.OnMessage += (sender, e) =>
            {
                var pkg = ParseStt(e.RawData);
                string type;
                if (!pkg.TryGetValue("type", out type)) return;
                if (type == "loginres")
                {
                    _loginTcs?.TrySetResult(pkg.ContainsKey("userid") ? pkg["userid"] : "");
                }
                else if (type == "chatres")
                {
                    var code = pkg.ContainsKey("code") ? pkg["code"] : "?";
                    OnDiagnostic?.Invoke($"[DouyuSend] chatres code={code}");
                    _chatTcs?.TrySetResult(code);
                }
                else if (type == "error" || type == "loginresp")
                {
                    OnDiagnostic?.Invoke($"[DouyuSend] {type} {string.Join(",", pkg.Keys)}");
                }
            };
            _ws.OnError += (sender, e) =>
            {
                OnDiagnostic?.Invoke($"[DouyuSend] ws error {e.Message}");
                if (_loginTcs != null && _loginTcs.TrySetException(new Exception(e.Message))) { _loginTcs.Task.ContinueWith(x => { var _ = x.Exception; }); }
                _chatTcs?.TrySetException(new Exception(e.Message));
            };
            _ws.OnClose += (sender, e) =>
            {
                _loginTcs?.TrySetException(new Exception("连接已关闭"));
                _chatTcs?.TrySetException(new Exception("连接已关闭"));
            };
            await Task.Run(() => _ws.Connect()).ConfigureAwait(false);
            if (!_ws.IsAlive)
            {
                throw new Exception("连接斗鱼发送服务器失败");
            }

            var rt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var devid = GetCookieValue(cookie, "acf_did");
            if (string.IsNullOrEmpty(devid)) devid = GetCookieValue(cookie, "dy_did");
            var vk = Md5(rt + "r5*^5;}2#\\${XF[h+;'./.Q'1;,-]f'p[" + devid);
            var login = "type@=loginreq"
                + "/username@=" + Escape(GetCookieValue(cookie, "acf_username"))
                + "/ct@=0/password@=/roomid@=" + roomId
                + "/devid@=" + Escape(devid)
                + "/rt@=" + rt
                + "/pt@=2/vk@=" + vk
                + "/ver@=20150929/aver@=H5_2018021001beta"
                + "/biz@=" + Escape(GetCookieValue(cookie, "acf_biz"))
                + "/stk@=" + Escape(GetCookieValue(cookie, "acf_stk"))
                + "/ltkid@=" + Escape(GetCookieValue(cookie, "acf_ltkid")) + "/";
            _ws.Send(Serialize(login));

            var done = await Task.WhenAny(_loginTcs.Task, Task.Delay(8000)).ConfigureAwait(false);
            if (done != _loginTcs.Task)
            {
                throw new Exception("斗鱼发送登录超时");
            }
            await _loginTcs.Task.ConfigureAwait(false);
            OnDiagnostic?.Invoke("[DouyuSend] loginres ok");

            _keepalive = new Timer(_ =>
            {
                try
                {
                    if (_ws != null && _ws.IsAlive)
                    {
                        _ws.Send(Serialize($"type@=keeplive/tick@={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}/"));
                    }
                }
                catch { }
            }, null, 30000, 30000);
        }

        /// <summary>发送一条弹幕。成功返回 true；失败抛异常，消息可直接提示用户。</summary>
        public async Task SendAsync(string roomId, string cookie, string content)
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                await EnsureConnectedAsync(roomId, cookie).ConfigureAwait(false);
                _chatTcs = new TaskCompletionSource<string>();
                var msg = "type@=chatmessage/receiver@=0/content@=" + Escape(content)
                    + "/scope@=/col@=0/pid@=/p2p@=0/nc@=0/rev@=0/hg@=0/ifs@=0/sid@=/lid@=0/";
                _ws.Send(Serialize(msg));
                var done = await Task.WhenAny(_chatTcs.Task, Task.Delay(5000)).ConfigureAwait(false);
                if (done != _chatTcs.Task)
                {
                    // 无回包不一定失败（可能已发出），不当作错误，只记日志
                    OnDiagnostic?.Invoke("[DouyuSend] chatres timeout");
                    return;
                }
                var code = await _chatTcs.Task.ConfigureAwait(false);
                if (code != "0")
                {
                    throw new Exception($"斗鱼拒绝发送（code={code}），可能被禁言/等级限制/风控");
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private void DisposeSocket()
        {
            _keepalive?.Dispose();
            _keepalive = null;
            try { _ws?.Close(); } catch { }
            _ws = null;
        }

        public void Dispose()
        {
            DisposeSocket();
            _gate.Dispose();
        }
    }
}
