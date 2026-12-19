using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Threading.Tasks;
using Windows.ApplicationModel;
using Windows.Networking;
using Windows.Networking.Connectivity;
using Windows.Networking.Sockets;
using Windows.Security.ExchangeActiveSyncProvisioning;
using Windows.Storage.Streams;

namespace AllLive.UWP.Helper
{
    public class LanSyncDevice
    {
        public string Id { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string Type { get; set; } = string.Empty;
        public string Version { get; set; } = string.Empty;
        public string Address { get; set; } = string.Empty;
        public int Port { get; set; } = LanSyncService.HttpPort;
        public DateTime LastSeen { get; set; } = DateTime.Now;

        public string DisplayName
        {
            get { return string.IsNullOrEmpty(Name) ? Address : Name; }
        }

        public string DisplayDetail
        {
            get
            {
                var typeText = Type == "alllive" ? "AllLive" : "Simple Live";
                return typeText + " · " + Address + (string.IsNullOrEmpty(Version) ? string.Empty : " · v" + Version);
            }
        }
    }

    /// <summary>
    /// 局域网同步：与手机端 Simple Live（June 版）互通。
    /// UDP 23235 广播发现，HTTP 23234 收发：
    /// GET /info，POST /sync/follow|history|blocked_word|tag|profile，
    /// POST /sync/account/{bilibili|douyin|douyu}（斗鱼体含 cookie/ltp0/dyDid）。
    /// 协议本身无鉴权、明文传输（为兼容手机端），因此只在同步页开启时监听，
    /// 接收账号必须经用户弹窗确认。
    /// </summary>
    public class LanSyncService
    {
        public const int HttpPort = 23234;
        public const int UdpPort = 23235;
        private const int ChunkSize = 200;
        private const int MaxBodyBytes = 32 * 1024 * 1024;

        private DatagramSocket _udpSocket;
        private StreamSocketListener _httpListener;
        private readonly Dictionary<string, LanSyncDevice> _devices =
            new Dictionary<string, LanSyncDevice>();

        public bool IsRunning { get; private set; }
        public string DeviceId { get; private set; } = string.Empty;
        public string DeviceName { get; private set; } = string.Empty;
        public string LocalAddress { get; private set; } = string.Empty;

        /// <summary>接收账号前的确认回调（参数为站点中文名），由 UI 层注入；为空则拒绝接收。</summary>
        public Func<string, Task<bool>> ConfirmAccountAsync { get; set; }

        public event EventHandler DevicesChanged;
        public event EventHandler<string> StatusChanged;

        public List<LanSyncDevice> Devices
        {
            get
            {
                lock (_devices)
                {
                    return new List<LanSyncDevice>(_devices.Values);
                }
            }
        }

        public async Task StartAsync()
        {
            if (IsRunning) return;
            DeviceId = SettingHelper.GetValue<string>("LanSyncDeviceId", string.Empty);
            if (string.IsNullOrEmpty(DeviceId))
            {
                DeviceId = Guid.NewGuid().ToString("N");
                SettingHelper.SetValue("LanSyncDeviceId", DeviceId);
            }
            try
            {
                DeviceName = new EasClientDeviceInformation().FriendlyName;
            }
            catch
            {
                DeviceName = "AllLive";
            }
            if (string.IsNullOrEmpty(DeviceName)) DeviceName = "AllLive";
            LocalAddress = GetLocalAddress();

            _httpListener = new StreamSocketListener();
            _httpListener.ConnectionReceived += OnConnectionReceived;
            await _httpListener.BindServiceNameAsync(HttpPort.ToString());

            try
            {
                _udpSocket = new DatagramSocket();
                _udpSocket.MessageReceived += OnUdpMessageReceived;
                await _udpSocket.BindServiceNameAsync(UdpPort.ToString());
            }
            catch (Exception ex)
            {
                // UDP 端口被占时 HTTP 服务仍可用（手动输入 IP 连接）
                LogHelper.Log("局域网同步 UDP 监听失败", LogType.ERROR, ex);
                _udpSocket?.Dispose();
                _udpSocket = null;
                RaiseStatus("UDP 发现端口 " + UdpPort + " 被占用，可手动输入 IP 连接");
            }

            IsRunning = true;
            RaiseStatus("局域网同步已开启（" + LocalAddress + ":" + HttpPort + "）");
            await DiscoverAsync();
        }

        public void Stop()
        {
            if (!IsRunning && _httpListener == null && _udpSocket == null) return;
            IsRunning = false;
            if (_httpListener != null)
            {
                _httpListener.ConnectionReceived -= OnConnectionReceived;
                _httpListener.Dispose();
                _httpListener = null;
            }
            if (_udpSocket != null)
            {
                _udpSocket.MessageReceived -= OnUdpMessageReceived;
                _udpSocket.Dispose();
                _udpSocket = null;
            }
            RaiseStatus("局域网同步已关闭");
        }

        /// <summary>广播 hello 发现局域网设备。</summary>
        public async Task DiscoverAsync()
        {
            if (_udpSocket == null) return;
            var hello = new JObject
            {
                ["id"] = DeviceId,
                ["type"] = "hello"
            }.ToString(Formatting.None);
            try
            {
                using (var stream = await _udpSocket.GetOutputStreamAsync(
                    new HostName("255.255.255.255"), UdpPort.ToString()))
                {
                    var bytes = Encoding.ASCII.GetBytes(EncodeUdpJson(hello));
                    await stream.WriteAsync(bytes.AsBuffer());
                    await stream.FlushAsync();
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log("局域网同步广播失败", LogType.ERROR, ex);
            }
        }

        private async void OnUdpMessageReceived(DatagramSocket sender, DatagramSocketMessageReceivedEventArgs args)
        {
            try
            {
                string text;
                using (var reader = args.GetDataReader())
                {
                    var length = reader.UnconsumedBufferLength;
                    var bytes = new byte[length];
                    reader.ReadBytes(bytes);
                    text = Encoding.UTF8.GetString(bytes);
                }
                var obj = JObject.Parse(text);
                var type = obj["type"]?.ToString() ?? string.Empty;
                var id = obj["id"]?.ToString() ?? string.Empty;
                if (string.IsNullOrEmpty(id) || id == DeviceId) return;
                var remoteAddress = args.RemoteAddress?.CanonicalName ?? string.Empty;
                if (type == "hello")
                {
                    // 回复本机信息给对方
                    await SendUdpInfoAsync(remoteAddress);
                }
                else
                {
                    var device = new LanSyncDevice
                    {
                        Id = id,
                        Name = obj["name"]?.ToString() ?? string.Empty,
                        Type = type,
                        Version = obj["version"]?.ToString() ?? string.Empty,
                        Address = obj["address"]?.ToString() ?? remoteAddress,
                        Port = obj["port"]?.Value<int>() ?? HttpPort,
                        LastSeen = DateTime.Now
                    };
                    if (string.IsNullOrEmpty(device.Address)) device.Address = remoteAddress;
                    lock (_devices)
                    {
                        _devices[device.Id] = device;
                    }
                    DevicesChanged?.Invoke(this, EventArgs.Empty);
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log("局域网同步 UDP 消息处理失败", LogType.ERROR, ex);
            }
        }

        private async Task SendUdpInfoAsync(string address)
        {
            if (_udpSocket == null || string.IsNullOrEmpty(address)) return;
            var info = BuildInfoJson(address);
            try
            {
                using (var stream = await _udpSocket.GetOutputStreamAsync(
                    new HostName(address), UdpPort.ToString()))
                {
                    var bytes = Encoding.ASCII.GetBytes(EncodeUdpJson(info.ToString(Formatting.None)));
                    await stream.WriteAsync(bytes.AsBuffer());
                    await stream.FlushAsync();
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log("局域网同步 UDP 回复失败", LogType.ERROR, ex);
            }
        }

        /// <summary>
        /// June 端 UDP 按 Dart codeUnits 收发，非 ASCII 直接发 UTF-8 会让设备名乱码。
        /// 把 JSON 中的非 ASCII 转成 \uXXXX，报文保持纯 ASCII 且对方可正常解析。
        /// </summary>
        private static string EncodeUdpJson(string json)
        {
            var builder = new StringBuilder(json.Length);
            foreach (var ch in json)
            {
                if (ch > 127)
                {
                    builder.Append("\\u");
                    builder.Append(((int)ch).ToString("x4"));
                }
                else
                {
                    builder.Append(ch);
                }
            }
            return builder.ToString();
        }

        private JObject BuildInfoJson(string forAddress)
        {
            var version = Package.Current.Id.Version;
            return new JObject
            {
                ["id"] = DeviceId,
                ["type"] = "alllive",
                ["name"] = DeviceName,
                ["version"] = version.Major + "." + version.Minor + "." + version.Build,
                ["address"] = LocalAddress,
                ["port"] = HttpPort
            };
        }

        private static string GetLocalAddress()
        {
            try
            {
                foreach (var host in NetworkInformation.GetHostNames())
                {
                    if (host.Type != HostNameType.Ipv4) continue;
                    var ip = host.CanonicalName;
                    if (ip.StartsWith("127.") || ip.StartsWith("169.254.")) continue;
                    return ip;
                }
            }
            catch
            {
            }
            return "127.0.0.1";
        }

        // ---------------- HTTP 服务端 ----------------

        private async void OnConnectionReceived(StreamSocketListener sender,
            StreamSocketListenerConnectionReceivedEventArgs args)
        {
            using (var socket = args.Socket)
            {
                try
                {
                    await HandleConnectionAsync(socket);
                }
                catch (Exception ex)
                {
                    LogHelper.Log("局域网同步 HTTP 处理失败", LogType.ERROR, ex);
                }
            }
        }

        private async Task HandleConnectionAsync(StreamSocket socket)
        {
            using (var input = socket.InputStream.AsStreamForRead())
            {
                var headerBytes = await ReadUntilHeaderEndAsync(input);
                if (headerBytes == null) return;
                var headerText = Encoding.UTF8.GetString(headerBytes);
                var lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
                if (lines.Length == 0) return;
                var requestLine = lines[0].Split(' ');
                if (requestLine.Length < 2) return;
                var method = requestLine[0].ToUpperInvariant();
                var rawPath = requestLine[1];
                var contentLength = 0;
                for (var i = 1; i < lines.Length; i++)
                {
                    var separator = lines[i].IndexOf(':');
                    if (separator <= 0) continue;
                    var name = lines[i].Substring(0, separator).Trim();
                    var value = lines[i].Substring(separator + 1).Trim();
                    if (string.Equals(name, "Content-Length", StringComparison.OrdinalIgnoreCase))
                    {
                        int.TryParse(value, out contentLength);
                    }
                }
                if (contentLength > MaxBodyBytes)
                {
                    await WriteJsonResponseAsync(socket, 200, false, "请求体过大");
                    return;
                }
                var body = string.Empty;
                if (contentLength > 0)
                {
                    var bodyBytes = new byte[contentLength];
                    var offset = 0;
                    while (offset < contentLength)
                    {
                        var read = await input.ReadAsync(bodyBytes, offset, contentLength - offset);
                        if (read <= 0) break;
                        offset += read;
                    }
                    body = Encoding.UTF8.GetString(bodyBytes, 0, offset);
                }

                var path = rawPath;
                var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                var queryIndex = rawPath.IndexOf('?');
                if (queryIndex >= 0)
                {
                    path = rawPath.Substring(0, queryIndex);
                    foreach (var pair in rawPath.Substring(queryIndex + 1).Split('&'))
                    {
                        var kv = pair.Split(new[] { '=' }, 2);
                        if (kv.Length == 2)
                        {
                            query[Uri.UnescapeDataString(kv[0])] = Uri.UnescapeDataString(kv[1]);
                        }
                    }
                }
                path = Uri.UnescapeDataString(path).TrimEnd('/');
                if (path.Length == 0) path = "/";

                await RouteRequestAsync(socket, method, path, query, body);
            }
        }

        private static async Task<byte[]> ReadUntilHeaderEndAsync(Stream input)
        {
            var buffer = new MemoryStream();
            var single = new byte[1];
            var matched = 0;
            var pattern = new byte[] { 13, 10, 13, 10 };
            while (buffer.Length < 64 * 1024)
            {
                var read = await input.ReadAsync(single, 0, 1);
                if (read <= 0) break;
                buffer.WriteByte(single[0]);
                if (single[0] == pattern[matched])
                {
                    matched++;
                    if (matched == pattern.Length)
                    {
                        return buffer.ToArray();
                    }
                }
                else
                {
                    matched = single[0] == 13 ? 1 : 0;
                }
            }
            return buffer.Length > 0 ? buffer.ToArray() : null;
        }

        private async Task RouteRequestAsync(StreamSocket socket, string method, string path,
            Dictionary<string, string> query, string body)
        {
            if (method == "GET" && path == "/")
            {
                var version = Package.Current.Id.Version;
                var root = new JObject
                {
                    ["status"] = true,
                    ["message"] = "http server is running...",
                    ["version"] = "AllLive windows v" + version.Major + "." + version.Minor + "." + version.Build,
                    ["app"] = "AllLive",
                    ["type"] = "windows",
                    ["platform"] = "windows"
                };
                await WriteRawJsonResponseAsync(socket, 200, root.ToString(Formatting.None));
                return;
            }
            if (method == "GET" && path == "/info")
            {
                var info = BuildInfoJson(LocalAddress);
                await WriteRawJsonResponseAsync(socket, 200, info.ToString(Formatting.None));
                return;
            }
            if (method != "POST")
            {
                await WriteJsonResponseAsync(socket, 200, false, "不支持的请求");
                return;
            }

            var overlay = GetQueryFlag(query, "overlay");
            // June 端 chunkIndex 从 1 开始；同时兼容 0，避免旧发送端覆盖语义失效
            var chunkIndex = GetQueryInt(query, "chunkIndex", 1);
            var firstChunk = chunkIndex <= 1;

            switch (path)
            {
                case "/sync/follow":
                {
                    var array = ParseBodyArray(body);
                    if (array == null) { await WriteJsonResponseAsync(socket, 200, false, "数据格式错误"); return; }
                    if (overlay && firstChunk)
                    {
                        DatabaseHelper.DeleteFavorite();
                    }
                    var count = SyncDataService.ImportFollowArray(array, false);
                    RaiseStatus("已接收关注 " + count + " 条");
                    await WriteJsonResponseAsync(socket, 200, true, "关注同步成功：" + count + " 条");
                    return;
                }
                case "/sync/history":
                {
                    var array = ParseBodyArray(body);
                    if (array == null) { await WriteJsonResponseAsync(socket, 200, false, "数据格式错误"); return; }
                    if (overlay && firstChunk)
                    {
                        DatabaseHelper.DeleteHistory();
                    }
                    var count = SyncDataService.ImportHistoryArray(array, false);
                    RaiseStatus("已接收历史 " + count + " 条");
                    await WriteJsonResponseAsync(socket, 200, true, "历史同步成功：" + count + " 条");
                    return;
                }
                case "/sync/blocked_word":
                {
                    var array = ParseBodyArray(body);
                    if (array == null) { await WriteJsonResponseAsync(socket, 200, false, "数据格式错误"); return; }
                    var count = SyncDataService.ImportShieldRawArray(array, overlay && firstChunk);
                    RaiseStatus("已接收屏蔽词 " + count + " 条");
                    await WriteJsonResponseAsync(socket, 200, true, "屏蔽词同步成功：" + count + " 条");
                    return;
                }
                case "/sync/tag":
                {
                    // AllLive 没有关注标签功能，接受但忽略，避免对方报错
                    await WriteJsonResponseAsync(socket, 200, true, "AllLive 不支持关注标签，已忽略");
                    return;
                }
                case "/sync/profile":
                {
                    var message = await ImportProfileBodyAsync(body, overlay);
                    await WriteJsonResponseAsync(socket, 200, true, message);
                    return;
                }
                default:
                {
                    if (path.StartsWith("/sync/account/", StringComparison.Ordinal))
                    {
                        var siteId = path.Substring("/sync/account/".Length);
                        var result = await ImportAccountBodyAsync(siteId, body);
                        await WriteJsonResponseAsync(socket, 200, result.Item1, result.Item2);
                        return;
                    }
                    await WriteJsonResponseAsync(socket, 200, false, "不支持的同步类型");
                    return;
                }
            }
        }

        private async Task<string> ImportProfileBodyAsync(string body, bool overlay)
        {
            JObject profile;
            try
            {
                profile = JObject.Parse(body);
            }
            catch
            {
                return "配置包格式错误";
            }
            var parts = new List<string>();
            var follows = profile["followUsers"] as JArray;
            if (follows != null)
            {
                if (overlay) DatabaseHelper.DeleteFavorite();
                parts.Add("关注 " + SyncDataService.ImportFollowArray(follows, false) + " 条");
            }
            var histories = profile["histories"] as JArray;
            if (histories != null)
            {
                if (overlay) DatabaseHelper.DeleteHistory();
                parts.Add("历史 " + SyncDataService.ImportHistoryArray(histories, false) + " 条");
            }
            var raw = (profile["danmuShield"] as JObject)?["raw"] as JArray;
            if (raw != null)
            {
                parts.Add("屏蔽词 " + SyncDataService.ImportShieldRawArray(raw, overlay) + " 条");
            }
            RaiseStatus("已接收配置包：" + string.Join("，", parts));
            return "配置包同步成功：" + string.Join("，", parts);
        }

        private async Task<Tuple<bool, string>> ImportAccountBodyAsync(string siteId, string body)
        {
            JObject obj;
            try
            {
                obj = JObject.Parse(body);
            }
            catch
            {
                return Tuple.Create(false, "账号数据格式错误");
            }
            var cookie = obj["cookie"]?.ToString() ?? string.Empty;
            var siteName = SyncDataService.GetSiteName(siteId);
            if (siteName == null)
            {
                return Tuple.Create(false, "AllLive 不支持该平台账号同步");
            }
            if (ConfirmAccountAsync == null)
            {
                return Tuple.Create(false, "对方未开启账号接收确认");
            }
            var confirmed = await ConfirmAccountAsync(siteName);
            if (!confirmed)
            {
                RaiseStatus("已拒绝接收" + siteName + "账号");
                return Tuple.Create(false, "用户拒绝接收账号");
            }
            switch (siteId)
            {
                case "bilibili":
                    await BiliAccount.Instance.SetCookieAsync(cookie);
                    break;
                case "douyin":
                    DouyinAccount.Instance.SetCookie(cookie);
                    break;
                case "douyu":
                    await DouyuAccount.Instance.SetCookieAsync(cookie,
                        obj["ltp0"]?.ToString(), obj["dyDid"]?.ToString());
                    break;
            }
            RaiseStatus("已接收" + siteName + "账号");
            return Tuple.Create(true, siteName + "账号同步成功");
        }

        private static JArray ParseBodyArray(string body)
        {
            if (string.IsNullOrWhiteSpace(body)) return null;
            try
            {
                var token = JToken.Parse(body);
                if (token is JArray array) return array;
                var obj = token as JObject;
                return obj?["data"] as JArray;
            }
            catch
            {
                return null;
            }
        }

        private static bool GetQueryFlag(Dictionary<string, string> query, string key)
        {
            string value;
            return query.TryGetValue(key, out value) && (value == "1" || value == "true");
        }

        private static int GetQueryInt(Dictionary<string, string> query, string key, int fallback)
        {
            string value;
            int parsed;
            return query.TryGetValue(key, out value) && int.TryParse(value, out parsed) ? parsed : fallback;
        }

        private static async Task WriteJsonResponseAsync(StreamSocket socket, int status, bool success, string message)
        {
            var obj = new JObject
            {
                ["status"] = success,
                ["message"] = message
            };
            await WriteRawJsonResponseAsync(socket, status, obj.ToString(Formatting.None));
        }

        private static async Task WriteRawJsonResponseAsync(StreamSocket socket, int status, string json)
        {
            await WriteResponseAsync(socket, status, "application/json; charset=utf-8", json);
        }

        private static async Task WriteTextResponseAsync(StreamSocket socket, int status, string text)
        {
            await WriteResponseAsync(socket, status, "text/plain; charset=utf-8", text);
        }

        private static async Task WriteResponseAsync(StreamSocket socket, int status, string contentType, string body)
        {
            var bodyBytes = Encoding.UTF8.GetBytes(body);
            var reason = status == 200 ? "OK" : status == 400 ? "Bad Request" : status == 404 ? "Not Found" : "Error";
            var header = "HTTP/1.1 " + status + " " + reason + "\r\n"
                + "Content-Type: " + contentType + "\r\n"
                + "Content-Length: " + bodyBytes.Length + "\r\n"
                + "Connection: close\r\n\r\n";
            using (var output = socket.OutputStream.AsStreamForWrite())
            {
                var headerBytes = Encoding.UTF8.GetBytes(header);
                await output.WriteAsync(headerBytes, 0, headerBytes.Length);
                await output.WriteAsync(bodyBytes, 0, bodyBytes.Length);
                await output.FlushAsync();
            }
        }

        // ---------------- HTTP 客户端（发送到对方） ----------------

        public async Task<LanSyncDevice> GetDeviceInfoAsync(string address)
        {
            using (var client = CreateHttpClient())
            {
                var json = await client.GetStringAsync("http://" + address + ":" + HttpPort + "/info");
                var obj = JObject.Parse(json);
                var device = new LanSyncDevice
                {
                    Id = obj["id"]?.ToString() ?? address,
                    Name = obj["name"]?.ToString() ?? string.Empty,
                    Type = obj["type"]?.ToString() ?? string.Empty,
                    Version = obj["version"]?.ToString() ?? string.Empty,
                    Address = obj["address"]?.ToString() ?? address,
                    Port = obj["port"]?.Value<int>() ?? HttpPort,
                    LastSeen = DateTime.Now
                };
                if (string.IsNullOrEmpty(device.Address)) device.Address = address;
                lock (_devices)
                {
                    _devices[device.Id] = device;
                }
                DevicesChanged?.Invoke(this, EventArgs.Empty);
                return device;
            }
        }

        public async Task<string> SendFollowsAsync(LanSyncDevice device, bool overlay)
        {
            var array = await SyncDataService.ExportFollowArrayAsync(null);
            await SendArrayChunkedAsync(device, "/sync/follow", array, overlay);
            return "已发送关注 " + array.Count + " 条到 " + device.DisplayName;
        }

        public async Task<string> SendHistoriesAsync(LanSyncDevice device, bool overlay)
        {
            var array = await SyncDataService.ExportHistoryArrayAsync(null);
            await SendArrayChunkedAsync(device, "/sync/history", array, overlay);
            return "已发送历史 " + array.Count + " 条到 " + device.DisplayName;
        }

        public async Task<string> SendShieldWordsAsync(LanSyncDevice device, bool overlay)
        {
            var array = SyncDataService.ExportShieldRawArray();
            await SendArrayChunkedAsync(device, "/sync/blocked_word", array, overlay);
            return "已发送屏蔽词 " + array.Count + " 条到 " + device.DisplayName;
        }

        public async Task<string> SendAccountAsync(LanSyncDevice device, string siteId)
        {
            JObject body;
            switch (siteId)
            {
                case "bilibili":
                    body = new JObject { ["cookie"] = BiliAccount.Instance.Cookie ?? string.Empty };
                    break;
                case "douyin":
                    body = new JObject { ["cookie"] = DouyinAccount.Instance.Cookie ?? string.Empty };
                    break;
                case "douyu":
                    body = new JObject
                    {
                        ["cookie"] = DouyuAccount.Instance.Cookie ?? string.Empty,
                        ["ltp0"] = DouyuAccount.Instance.Ltp0 ?? string.Empty,
                        ["dyDid"] = DouyuAccount.Instance.DyDid ?? string.Empty
                    };
                    break;
                default:
                    throw new InvalidOperationException("不支持的平台");
            }
            var siteName = SyncDataService.GetSiteName(siteId) ?? siteId;
            await PostJsonAsync(device, "/sync/account/" + siteId, body.ToString(Formatting.None));
            return "已发送" + siteName + "账号到 " + device.DisplayName;
        }

        private async Task SendArrayChunkedAsync(LanSyncDevice device, string path, JArray array, bool overlay)
        {
            var total = array.Count;
            var chunkTotal = Math.Max(1, (total + ChunkSize - 1) / ChunkSize);
            for (var chunkIndex = 0; chunkIndex < chunkTotal; chunkIndex++)
            {
                var start = chunkIndex * ChunkSize;
                var end = Math.Min(total, start + ChunkSize);
                var chunk = new JArray();
                for (var i = start; i < end; i++)
                {
                    chunk.Add(array[i].DeepClone());
                }
                // June 端 chunkIndex 从 1 开始，并以 chunkIndex >= chunkTotal 判断最后一片；
                // overlay 只在第一片为 1，后续片明确发 0，避免逐片清空
                var query = "?overlay=" + (overlay && chunkIndex == 0 ? "1" : "0")
                    + "&chunkIndex=" + (chunkIndex + 1)
                    + "&chunkTotal=" + chunkTotal
                    + "&itemStart=" + start
                    + "&itemEnd=" + end
                    + "&itemTotal=" + total;
                await PostJsonAsync(device, path + query, chunk.ToString(Formatting.None));
            }
        }

        private async Task PostJsonAsync(LanSyncDevice device, string pathAndQuery, string json)
        {
            using (var client = CreateHttpClient())
            using (var content = new StringContent(json, Encoding.UTF8, "application/json"))
            using (var response = await client.PostAsync(
                "http://" + device.Address + ":" + device.Port + pathAndQuery, content))
            {
                var text = await response.Content.ReadAsStringAsync();
                string message = null;
                var success = response.IsSuccessStatusCode;
                try
                {
                    var obj = JObject.Parse(text);
                    if (obj["status"] != null)
                    {
                        success = obj["status"].Value<bool>();
                    }
                    message = obj["message"]?.ToString();
                }
                catch
                {
                }
                if (!success)
                {
                    throw new InvalidOperationException(
                        string.IsNullOrEmpty(message) ? "对方返回 HTTP " + (int)response.StatusCode : message);
                }
            }
        }

        private static HttpClient CreateHttpClient()
        {
            return new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        }

        private void RaiseStatus(string message)
        {
            StatusChanged?.Invoke(this, message);
        }
    }
}
