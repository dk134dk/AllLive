using AllLive.Core.Helper;
using AllLive.Core.Interface;
using AllLive.Core.Models;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Timers;
using WebSocketSharp;
/*
* 斗鱼弹幕实现
* 参考项目：
* https://github.com/IsoaSFlus/danmaku
* https://www.cnblogs.com/sdflysha/p/20210117-douyu-barrage-with-dotnet.html
* 
* 斗鱼如果使用System.Net.WebSockets.ClientWebSocket,30秒后会被关闭连接...
*/

namespace AllLive.Core.Danmaku
{
    public class DouyuDanmaku : ILiveDanmaku
    {
        public int HeartbeatTime => 45 * 1000;

        public event EventHandler<LiveMessage> NewMessage;
        public event EventHandler<string> OnClose;

        /// <summary>
        /// 诊断日志回调（App 层注入到 LogHelper）。高能弹幕协议字段未完全公开，
        /// 用限流日志记录未知消息类型与疑似高能标记的字段名/标记值（不记内容），
        /// 便于实机确认。每个未知 type 每会话只报一次。
        /// </summary>
        public static Action<string> OnDiagnostic { get; set; }

        // 跨房间/跨实例共享，避免每次切房重连都重复记录同一批未知 type
        private static readonly HashSet<string> _diagnosedTypes = new HashSet<string>();
        private int _diagnosedSuperChatCount = 0;
        private int _diagnosedChatFieldCount = 0;
        private readonly string ServerUrl = "wss://danmuproxy.douyu.com:8506";
        Timer timer;
        WebSocket ws;
        string roomId;
        public DouyuDanmaku()
        {
            ws = new WebSocket(ServerUrl);
            ws.OnOpen += Ws_OnOpen;
            ws.OnError += Ws_OnError;
            ws.OnMessage += Ws_OnMessage;
            ws.OnClose += Ws_OnClose;
            timer = new Timer(HeartbeatTime);
            timer.Elapsed += Timer_Elapsed;

        }
        private async void Ws_OnOpen(object sender, EventArgs e)
        {
            try
            {
                await Task.Run(() =>
                {
                    //发送进房信息
                    ws.Send(SerializeDouyu($"type@=loginreq/roomid@={roomId}/"));
                    ws.Send(SerializeDouyu($"type@=joingroup/rid@={roomId}/gid@=-9999/"));
                });
                timer.Start();
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DouyuDanmaku.Ws_OnOpen] error: {ex.Message}");
            }
        }
        private void Ws_OnMessage(object sender, MessageEventArgs e)
        {
            try
            {
                string result = DeserializeDouyu(e.RawData);
                if (result.Length != 0)
                {
                    var json = SttToJObject(result) as JObject;
                    if (json == null)
                    {
                        return;
                    }
                    var type = json["type"]?.ToString();
                    //斗鱼好像不会返回人气值
                    //有些直播间存在阴间弹幕，不知道什么情况
                    if (type == "chatmsg")
                    {
                        var userName = GetString(json, "nn");
                        var text = GetString(json, "txt");
                        // 普通弹幕不再猜测高能判据：协议文档中 cmt 仅为弹幕具体类型
                        // （0=普通）、hl 仅为高亮标记，均不能证明是高能弹幕；
                        // 此前 cmt!=0 && exp>0 的启发式会把普通弹幕误报进醒目留言区。
                        // 仅保留诊断日志，便于日后用实机字段确认真实标记。
                        DiagnoseChatFields(json);

                        // 屏蔽机器人弹幕
                        if (json["dms"] == null)
                        {
                            return;
                        }

                        NewMessage?.Invoke(this, new LiveMessage()
                        {
                            UserName = userName,
                            Message = text,
                            Color = GetColor(GetInt(json, "col"))
                        });
                    }
                    else if (type == "ssd")
                    {
                        // ssd 是官方第三方协议的“超级弹幕”全站广播（火箭弹幕类），
                        // 不是本房间的付费高能弹幕。按需求只显示当前直播间的高能弹幕，
                        // 全站广播一律不进醒目留言区，仅留诊断日志。
                        DiagnoseSuperChat("ssd_ignored", json);
                        return;
                    }
                    else if (type == "comm_chatmsg")
                    {
                        // 带 cprice/crealPrice/csuperScreen 的付费弹幕类型，
                        // chatmsg 为嵌套的普通弹幕对象。此前无条件显示会误报，
                        // 现要求强证据才进醒目留言区（宁缺毋滥）：
                        // 1) 实付价格 crealPrice/cprice 必须大于 0；
                        // 2) csuperScreen 若明确为 0/false 则不是上屏高能弹幕；
                        // 3) 房间号若存在（外层或嵌套 chatmsg 的 rid）必须等于当前房间。
                        var nested = json["chatmsg"] as JObject;
                        var price = GetInt(json, "crealPrice", "cprice");
                        var superScreen = GetString(json, "csuperScreen");
                        var msgRoomId = FirstNonEmpty(
                            GetString(json, "rid"),
                            nested != null ? GetString(nested, "rid") : string.Empty);
                        if (price <= 0
                            || superScreen == "0"
                            || string.Equals(superScreen, "false", StringComparison.OrdinalIgnoreCase)
                            || (!string.IsNullOrEmpty(msgRoomId) && msgRoomId != roomId))
                        {
                            DiagnoseSuperChat("comm_chatmsg_rejected", json);
                            return;
                        }
                        DiagnoseSuperChat("comm_chatmsg", json);
                        EmitSuperChat(
                            nested != null ? GetString(nested, "nn") : GetString(json, "nn", "sn"),
                            nested != null ? GetString(nested, "ic") : GetString(json, "ic"),
                            nested != null ? GetString(nested, "txt") : GetString(json, "txt", "txt1", "content"),
                            price);
                    }
                    else if (!string.IsNullOrEmpty(type))
                    {
                        DiagnoseUnknownType(type, json);
                    }

                }

            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DouyuDanmaku] Ws_OnMessage error: {ex.Message}");
            }
        }

        /// <summary>
        /// 高能弹幕识别说明：斗鱼第三方协议文档只定义了 chatmsg 的
        /// cmt（弹幕具体类型，0=普通）与 hl（高亮标记），没有公开高能弹幕标记；
        /// Simple Live 系与 pure_live 系客户端也都没有实现斗鱼高能/醒目留言
        /// （醒目留言只做 B站/虎牙）。因此不再用 cmt/exp/hl 等字段猜测，
        /// 醒目留言区只收当前直播间的付费高能弹幕：带实付价格且属于
        /// 本房间的 comm_chatmsg；ssd 全站超级弹幕广播一律不显示。
        /// </summary>

        // 同一条付费弹幕可能重复到达，
        // 30 秒内同用户同内容只显示一次。
        private readonly System.Collections.Generic.Dictionary<string, DateTime> _recentSuperChats
            = new System.Collections.Generic.Dictionary<string, DateTime>();

        private void EmitSuperChat(string userName, string face, string message, int price)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }
            var dedupeKey = (userName ?? string.Empty) + "\n" + message;
            DateTime lastEmit;
            if (_recentSuperChats.TryGetValue(dedupeKey, out lastEmit)
                && (DateTime.Now - lastEmit).TotalSeconds < 30)
            {
                return;
            }
            _recentSuperChats[dedupeKey] = DateTime.Now;
            if (_recentSuperChats.Count > 200)
            {
                _recentSuperChats.Clear();
                _recentSuperChats[dedupeKey] = DateTime.Now;
            }
            var now = DateTime.Now;
            var sc = new LiveSuperChatMessage()
            {
                UserName = FirstNonEmpty(userName, "斗鱼用户"),
                Face = NormalizeFace(face),
                Message = message,
                // 斗鱼高能弹幕按条付费（通常 10 鱼翅起），价格单位为鱼翅
                Price = Math.Max(0, price),
                PriceUnit = " 鱼翅",
                StartTime = now,
                // 与 B 站醒目留言一致的保留时长量级；KeepSC 开启时不清理
                EndTime = now.AddMinutes(5),
                BackgroundColor = "#FFF3E0",
                BackgroundBottomColor = "#FF7F00",
            };
            NewMessage?.Invoke(this, new LiveMessage()
            {
                Type = LiveMessageType.SuperChat,
                UserName = sc.UserName,
                Message = sc.Message,
                Color = DanmakuColor.FromRgb(255, 127, 0),
                Data = sc,
            });
        }

        private static string NormalizeFace(string face)
        {
            if (string.IsNullOrEmpty(face))
            {
                return string.Empty;
            }
            face = face.Trim();
            if (face.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                || face.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return face;
            }
            // ic 为头像路径片段（如 avatar/000/01/61/45），拼斗鱼头像 CDN
            if (face.Contains("/"))
            {
                return "https://apic.douyucdn.cn/upload/" + face.Trim('/') + "_middle.jpg";
            }
            return string.Empty;
        }

        private void DiagnoseSuperChat(string source, JObject json)
        {
            if (_diagnosedSuperChatCount >= 5)
            {
                return;
            }
            _diagnosedSuperChatCount++;
            Diagnostic(
                $"[DouyuDanmaku] 高能/超级弹幕命中 source={source} hl={GetString(json, "hl")} " +
                $"cmt={GetString(json, "cmt")} exp={GetString(json, "exp")} " +
                $"cprice={GetString(json, "cprice")} crealPrice={GetString(json, "crealPrice")} " +
                $"csuperScreen={GetString(json, "csuperScreen")} rid={GetString(json, "rid")} roomId={roomId} " +
                $"fields={string.Join(",", json.Properties().Select(p => p.Name))}");
        }

        // 记录带经验值/特殊类型但未命中判据的 chatmsg 字段名（限流、不记内容），
        // 用于定位真实高能弹幕标记；普通彩色弹幕（仅 hl/col）不记录，避免刷屏。
        private void DiagnoseChatFields(JObject json)
        {
            if (_diagnosedChatFieldCount >= 5)
            {
                return;
            }
            if (GetInt(json, "exp") <= 0 && GetInt(json, "cmt") == 0)
            {
                return;
            }
            _diagnosedChatFieldCount++;
            Diagnostic(
                $"[DouyuDanmaku] chatmsg 未命中高能判据 hl={GetString(json, "hl")} " +
                $"cmt={GetString(json, "cmt")} exp={GetString(json, "exp")} col={GetString(json, "col")} " +
                $"fields={string.Join(",", json.Properties().Select(p => p.Name))}");
        }

        // 已知无需处理的消息类型（登录/进房/礼物/活动/心跳等），不记诊断日志
        private static readonly HashSet<string> _ignoredTypes = new HashSet<string>
        {
            "loginres", "uenter", "dgb", "spbc", "mrkl", "oni", "oun", "dfnum",
            "pingreq", "keeplive", "joingroup", "rss", "bc_buy_deserve",
            "onlinegift", "ggbb", "ranklist", "rankup", "noble_num_info",
        };

        private void DiagnoseUnknownType(string type, JObject json)
        {
            if (_ignoredTypes.Contains(type)
                || type.StartsWith("act", StringComparison.Ordinal)
                || type.EndsWith("_session", StringComparison.Ordinal)
                || type.EndsWith("_hint", StringComparison.Ordinal)
                || type.EndsWith("_update", StringComparison.Ordinal)
                || type.EndsWith("_info", StringComparison.Ordinal))
            {
                return;
            }
            lock (_diagnosedTypes)
            {
                if (_diagnosedTypes.Contains(type) || _diagnosedTypes.Count >= 15)
                {
                    return;
                }
                _diagnosedTypes.Add(type);
            }
            // 只记 type 与字段名，不记内容，避免日志膨胀与隐私问题
            Diagnostic(
                $"[DouyuDanmaku] 未处理消息 type={type} " +
                $"fields={string.Join(",", json.Properties().Select(p => p.Name))}");
        }

        private static void Diagnostic(string message)
        {
            try
            {
                OnDiagnostic?.Invoke(message);
            }
            catch
            {
                // 诊断日志失败不影响弹幕
            }
            Trace.WriteLine(message);
        }

        private static string GetString(JObject json, params string[] keys)
        {
            foreach (var key in keys)
            {
                var value = json[key];
                if (value != null && value.Type == JTokenType.String)
                {
                    var text = value.ToString().Trim();
                    if (!string.IsNullOrEmpty(text))
                    {
                        return text;
                    }
                }
            }
            return string.Empty;
        }

        private static int GetInt(JObject json, params string[] keys)
        {
            foreach (var key in keys)
            {
                var value = json[key];
                if (value == null)
                {
                    continue;
                }
                int parsed;
                if (int.TryParse(value.ToString().Trim(), out parsed))
                {
                    return parsed;
                }
            }
            return 0;
        }

        private static string FirstNonEmpty(string value, string fallback)
        {
            return string.IsNullOrEmpty(value) ? fallback : value;
        }

        private DanmakuColor GetColor(int type)
        {
            switch (type)
            {
                case 1:
                    return DanmakuColor.Red;
                case 2:
                    return DanmakuColor.FromRgb(30, 135, 240);
                case 3:
                    return DanmakuColor.FromRgb(122, 200, 75);
                case 4:
                    return DanmakuColor.FromRgb(255, 127, 0);
                case 5:
                    return DanmakuColor.FromRgb(155, 57, 244);
                case 6:
                    return DanmakuColor.FromRgb(255, 105, 180);
                default:
                    return DanmakuColor.White;
            }
        }

        private void Ws_OnClose(object sender, CloseEventArgs e)
        {
            try
            {
                OnClose?.Invoke(this, e.Reason);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DouyuDanmaku.Ws_OnClose] error invoking OnClose: {ex.Message}");
            }
        }

        private void Ws_OnError(object sender, WebSocketSharp.ErrorEventArgs e)
        {
            try
            {
                OnClose?.Invoke(this, e.Message);
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DouyuDanmaku.Ws_OnError] error invoking OnClose: {ex.Message}");
            }
        }



        private void Timer_Elapsed(object sender, ElapsedEventArgs e)
        {
            _ = HeartbeatAsync();
        }

        public void Heartbeat()
        {
            _ = HeartbeatAsync();
        }

        public async Task HeartbeatAsync()
        {
            try
            {
                await Task.Run(() =>
                {
                    ws.Send(SerializeDouyu($"type@=mrkl/"));
                });
            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DouyuDanmaku.HeartbeatAsync] error: {ex.Message}");
            }
        }

        public async Task Start(object args)
        {
            this.roomId = args.ToString();
            await Task.Run(() =>
            {
                ws.Connect();
            });
        }

        public async Task Stop()
        {
            timer?.Stop();
            timer?.Dispose();
            timer = null;
            if (ws != null)
            {
                ws.OnOpen -= Ws_OnOpen;
                ws.OnError -= Ws_OnError;
                ws.OnMessage -= Ws_OnMessage;
                ws.OnClose -= Ws_OnClose;
            }
            await Task.Run(() =>
            {
                ws?.Close();
            });
        }

        private byte[] SerializeDouyu(string body)
        {
            const short ClientSendToServer = 689;
            const byte Encrypted = 0;
            const byte Reserved = 0;

            byte[] bodyBuffer = Encoding.UTF8.GetBytes(body);
            using (var ms = new MemoryStream(bodyBuffer.Length + 13))
            {
                using (var writer = new BinaryWriter(ms))
                {
                    writer.Write(4 + 4 + body.Length + 1);
                    writer.Write(4 + 4 + body.Length + 1);
                    writer.Write(ClientSendToServer);
                    writer.Write(Encrypted);
                    writer.Write(Reserved);
                    writer.Write(bodyBuffer);
                    writer.Write((byte)0);
                    writer.Flush();

                    return ms.ToArray();
                }
            }



        }

        private string DeserializeDouyu(byte[] bytes)
        {

            try
            {
                using (var ms = new MemoryStream(bytes, 0, bytes.Length, writable: false))

                using (var reader = new BinaryReader(ms))
                {
                    int fullMsgLength = reader.ReadInt32();
                    int fullMsgLength2 = reader.ReadInt32();

                    int bodyLength = fullMsgLength - 1 - 4 - 4;
                    short packType = reader.ReadInt16();
                    short encrypted = reader.ReadByte();
                    short reserved = reader.ReadByte();
                    var _bytes = reader.ReadBytes(bodyLength);
                    byte zero = reader.ReadByte();
                    return Encoding.UTF8.GetString(_bytes);
                }

            }
            catch (Exception ex)
            {
                Trace.WriteLine($"[DouyuDanmaku] DeserializeDouyu error: {ex.Message}");
                return "";
            }

        }
        //辣鸡STT
        private JToken SttToJObject(string str)
        {
            if (str.Contains("//"))
            {
                var result = new JArray();
                foreach (var field in str.Split(new[] { "//" }, StringSplitOptions.RemoveEmptyEntries))
                {
                    result.Add(SttToJObject(field));
                }
                return result;
            }
            if (str.Contains("@="))
            {
                var result = new JObject();
                foreach (var field in str.Split(new[] { '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    var tokens = field.Split(new[] { "@=" }, StringSplitOptions.None);
                    if (tokens.Length < 2)
                    {
                        Trace.WriteLine($"[DouyuDanmaku] malformed STT field (missing @=): {field}");
                        continue;
                    }
                    var k = tokens[0];
                    var v = UnscapeSlashAt(tokens[1]);
                    result[k] = SttToJObject(v);
                }
                return result;
            }
            else if (str.Contains("@A="))
            {
                return SttToJObject(UnscapeSlashAt(str));
            }
            else
            {
                return UnscapeSlashAt(str);
            }


        }
        private string UnscapeSlashAt(string str)
        {
            return str
                .Replace("@S", "/")
                .Replace("@A", "@");
        }

    }
}
