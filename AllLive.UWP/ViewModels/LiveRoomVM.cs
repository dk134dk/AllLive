using AllLive.Core.Interface;
using AllLive.Core.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using Windows.UI.Core;
using AllLive.UWP.Helper;
using System.Windows.Input;
using Windows.UI.ViewManagement;
using Windows.UI.Xaml;
using Windows.ApplicationModel.Core;
using System.ComponentModel;
using System.Timers;
using System.Collections.Concurrent;

namespace AllLive.UWP.ViewModels
{
    public class LiveRoomVM : BaseViewModel
    {
        SettingVM settingVM;
        public event EventHandler<string> ChangedPlayUrl;
        public event EventHandler<LiveMessage> AddDanmaku;
        /// <summary>加载/取流失败通知，页面据此隐藏转圈并提示，避免永久转圈。</summary>
        public event EventHandler<string> LoadFailed;

        // 房间加载代次：每次 LoadData/Stop 递增，过期流程的结果一律丢弃，
        // 防止切房时旧房间的详情/画质/播放地址覆盖新房间。
        private int _loadSeq = 0;

        // 弹幕消息队列和批量处理
        private readonly ConcurrentQueue<LiveMessage> _messageQueue = new ConcurrentQueue<LiveMessage>();
        // 弹幕入队上限与 UI 投递合并：热门房间弹幕速率远超 100 条/秒处理上限时，
        // 无界队列 + 每 100ms 一次 Dispatcher 投递会在长时间观看后积压海量待处理
        // UI 工作，切房点击与加载续体被堵在后面，表现为一直转圈没反应。
        private const int MESSAGE_QUEUE_MAX = 500;
        private int _messageDispatchPending = 0;
        private long _pendingOnline = -1;
        private Timer _messageProcessTimer;
        private const int MESSAGE_BATCH_INTERVAL = 100; // 100ms 处理一批
        private const int MESSAGE_BATCH_SIZE = 10; // 每批最多处理10条

        public LiveRoomVM(SettingVM settingVM)
        {
            this.settingVM = settingVM;
            Messages = new ObservableCollection<LiveMessage>();
            SuperChatMessages = new ObservableCollection<SuperChatItem>();
            MessageCleanCount = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.DANMU_CLEAN_COUNT, 200);
            KeepSC = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.KEEP_SUPER_CHAT, true);
            AddFavoriteCommand = new RelayCommand(AddFavorite);
            RemoveFavoriteCommand = new RelayCommand(RemoveFavorite);

            // 初始化消息批量处理定时器
            EnsureMessageProcessTimer();
        }

        private void EnsureMessageProcessTimer()
        {
            if (_messageProcessTimer != null)
            {
                return;
            }
            _messageProcessTimer = new Timer(MESSAGE_BATCH_INTERVAL);
            _messageProcessTimer.Elapsed += ProcessMessageQueue;
            _messageProcessTimer.AutoReset = true;
        }
        public ICommand AddFavoriteCommand { get; set; }
        public ICommand RemoveFavoriteCommand { get; set; }
        public int MessageCleanCount { get; set; } = 200;

        /// <summary>
        /// 保留SC
        /// </summary>
        private bool _keepSC;

        public bool KeepSC
        {
            get { return _keepSC; }
            set { _keepSC = value; DoPropertyChanged("KeepSC"); }
        }



        ILiveSite Site;
        ILiveDanmaku LiveDanmaku;

        private string _siteLogo = "ms-appx:///Assets/Placeholder/Placeholder1x1.png";

        public string SiteLogo
        {
            get { return _siteLogo; }
            set { _siteLogo = value; DoPropertyChanged("SiteLogo"); }
        }

        private string _siteName;
        public string SiteName
        {
            get { return _siteName; }
            set { _siteName = value; DoPropertyChanged("SiteName"); }
        }

        private bool _isFavorite = false;
        public bool IsFavorite
        {
            get { return _isFavorite; }
            set { _isFavorite = value; DoPropertyChanged("IsFavorite"); }
        }

        private long? FavoriteID { get; set; }

        object RoomId;
        public LiveRoomDetail detail { get; set; }

        private long _Online = 0;
        public long Online
        {
            get { return _Online; }
            set { _Online = value; DoPropertyChanged("Online"); }
        }
        private string _RoomID;

        public string RoomID
        {
            get { return _RoomID; }
            set { _RoomID = value; DoPropertyChanged("RoomID"); }
        }


        private string _photo = "ms-appx:///Assets/Placeholder/Placeholder1x1.png";
        public string Photo
        {
            get { return _photo; }
            set { _photo = value; DoPropertyChanged("Photo"); }
        }

        private string _name;
        public string Name
        {
            get { return _name; }
            set { _name = value; DoPropertyChanged("Name"); }
        }
        private string _title;
        public string Title
        {
            get { return _title; }
            set { _title = value; DoPropertyChanged("Title"); }
        }
        private bool _living = true;

        public bool Living
        {
            get { return _living; }
            set { _living = value; DoPropertyChanged("Living"); }
        }


        private List<LivePlayQuality> qualities;
        public List<LivePlayQuality> Qualities
        {
            get { return qualities; }
            set { qualities = value; DoPropertyChanged("Qualities"); }
        }

        private LivePlayQuality currentQuality;
        public LivePlayQuality CurrentQuality
        {
            get { return currentQuality; }
            set
            {
                if (value == null || value == currentQuality)
                {
                    return;
                }
                currentQuality = value;
                DoPropertyChanged("CurrentQuality");
                LoadPlayUrl();
            }

        }

        private List<PlayurlLine> lines;
        public List<PlayurlLine> Lines
        {
            get { return lines; }
            set { lines = value; DoPropertyChanged("Lines"); }
        }


        private PlayurlLine currentLine;
        public PlayurlLine CurrentLine
        {
            get { return currentLine; }
            set
            {
                if (value == null || value == currentLine)
                {
                    return;
                }
                currentLine = value;
                DoPropertyChanged("CurrentLine");
                ChangedPlayUrl?.Invoke(this, value.Url);
            }

        }

        public ObservableCollection<LiveMessage> Messages { get; set; }
        public ObservableCollection<SuperChatItem> SuperChatMessages { get; set; }

        public List<SettingsItem<double>> DanmakuOpacityItems { get; } = new List<SettingsItem<double>>()
        {
            new SettingsItem<double>(){ Name="100%",Value=1},
            new SettingsItem<double>(){ Name="95%",Value=0.95},
            new SettingsItem<double>(){ Name="90%",Value=0.9},
            new SettingsItem<double>(){ Name="85%",Value=0.85},
            new SettingsItem<double>(){ Name="80%",Value=0.8},
            new SettingsItem<double>(){ Name="75%",Value=0.75},
            new SettingsItem<double>(){ Name="70%",Value=0.7},
            new SettingsItem<double>(){ Name="65%",Value=0.65},
            new SettingsItem<double>(){ Name="60%",Value=0.6},
            new SettingsItem<double>(){ Name="55%",Value=0.55},
            new SettingsItem<double>(){ Name="50%",Value=0.5},
            new SettingsItem<double>(){ Name="45%",Value=0.45},
            new SettingsItem<double>(){ Name="40%",Value=0.4},
            new SettingsItem<double>(){ Name="35%",Value=0.35},
            new SettingsItem<double>(){ Name="30%",Value=0.3},
            new SettingsItem<double>(){ Name="25%",Value=0.25},
            new SettingsItem<double>(){ Name="20%",Value=0.2},
            new SettingsItem<double>(){ Name="15%",Value=0.15},
            new SettingsItem<double>(){ Name="10%",Value=0.1},
        };
        public List<SettingsItem<double>> DanmakuDiaplayAreaItems { get; } = new List<SettingsItem<double>>()
        {
            new SettingsItem<double>(){ Name="100%",Value=1},
            new SettingsItem<double>(){ Name="90%",Value=0.9},
            new SettingsItem<double>(){ Name="80%",Value=0.8},
            new SettingsItem<double>(){ Name="70%",Value=0.7},
            new SettingsItem<double>(){ Name="60%",Value=0.6},
            new SettingsItem<double>(){ Name="50%",Value=0.5},
            new SettingsItem<double>(){ Name="40%",Value=0.4},
            new SettingsItem<double>(){ Name="30%",Value=0.3},
            new SettingsItem<double>(){ Name="20%",Value=0.2},
            new SettingsItem<double>(){ Name="10%",Value=0.1},
        };
        public List<SettingsItem<int>> DanmakuSpeedItems { get; } = new List<SettingsItem<int>>()
        {
            new SettingsItem<int>(){ Name="极快",Value=2},
            new SettingsItem<int>(){ Name="很快",Value=4},
            new SettingsItem<int>(){ Name="较快",Value=6},
            new SettingsItem<int>(){ Name="快",Value=8},
            new SettingsItem<int>(){ Name="正常",Value=10},
            new SettingsItem<int>(){ Name="慢",Value=12},
            new SettingsItem<int>(){ Name="较慢",Value=14},
            new SettingsItem<int>(){ Name="很慢",Value=16},
            new SettingsItem<int>(){ Name="极慢",Value=18},
        };
        public List<SettingsItem<double>> DnamakuFontZoomItems { get; } = new List<SettingsItem<double>>()
        {
            new SettingsItem<double>(){ Name="极小",Value=0.2},
            new SettingsItem<double>(){ Name="很小",Value=0.6},
            new SettingsItem<double>(){ Name="较小",Value=0.8},
            new SettingsItem<double>(){ Name="小",Value=0.9},
            new SettingsItem<double>(){ Name="正常",Value=1.0},
            new SettingsItem<double>(){ Name="大",Value=1.1},
            new SettingsItem<double>(){ Name="较大",Value=1.2},
            new SettingsItem<double>(){ Name="很大",Value=1.4},
            new SettingsItem<double>(){ Name="极大",Value=1.8},
            new SettingsItem<double>(){ Name="特大",Value=2.0},
        };


        public async void LoadData(ILiveSite site, object roomId)
        {
            int seq = ++_loadSeq;
            try
            {
                LogHelper.Log("[LiveRoomVM.LoadData] 开始加载房间数据", LogType.DEBUG);
                Loading = true;
                Site = site;
                RoomId = roomId;
                // 切房先清旧状态，避免旧画质/线路/在播标记串到新房间，
                // 也避免旧房间的播放失败恢复逻辑误判为新房间在播。
                detail = null;
                Living = false;
                qualities = null;
                DoPropertyChanged("Qualities");
                currentQuality = null;
                DoPropertyChanged("CurrentQuality");
                lines = null;
                DoPropertyChanged("Lines");
                currentLine = null;
                DoPropertyChanged("CurrentLine");

                var loadWatch = System.Diagnostics.Stopwatch.StartNew();
                // 斗鱼取画质只需要房间号，与房间详情并行请求，省一轮串行往返；
                // 其它平台取画质依赖详情数据，保持串行。
                Task<List<LivePlayQuality>> qualityTask = null;
                if (Site.Name == "斗鱼直播")
                {
                    qualityTask = Site.GetPlayQuality(new LiveRoomDetail() { RoomID = roomId.ToString() });
                }
                var detailTask = Site.GetRoomDetail(roomId);
                var detailCompleted = await Task.WhenAny(detailTask, Task.Delay(15000));
                if (detailCompleted != detailTask)
                {
                    ObserveAbandoned(qualityTask);
                    throw new TimeoutException("房间详情加载超时（15s）");
                }
                var result = await detailTask;
                LogHelper.Log($"[切房耗时] 房间详情 {loadWatch.ElapsedMilliseconds}ms", LogType.INFO);
                if (seq != _loadSeq) return;
                detail = result;
                RoomID = result.RoomID;

                Online = result.Online;
                Title = result.Title;
                SetWindowTitle();

                Name = result.UserName;
                MessageCenter.ChangeTitle(Title + " - " + Name, Site);
                if (!string.IsNullOrEmpty(result.UserAvatar))
                {
                    Photo = result.UserAvatar;
                }
                Living = result.Status;
                //加载SC
                LoadSuperChat(seq);
                //检查收藏情况
                FavoriteID = DatabaseHelper.CheckFavorite(RoomID, Site.Name);
                IsFavorite = FavoriteID != null;

                // 斗鱼高能弹幕诊断日志（限流，只记 type/字段名/标记值）进应用日志，
                // Release 不写 DEBUG，故用 INFO；每种未知 type 每会话至多一行。
                AllLive.Core.Danmaku.DouyuDanmaku.OnDiagnostic =
                    message => LogHelper.Log(message, LogType.INFO);
                var danmaku = Site.GetDanmaku();
                LiveDanmaku = danmaku;
                Messages.Add(new LiveMessage()
                {
                    Type = LiveMessageType.Chat,
                    UserName = "系统",
                    Message = "开始接收弹幕"
                });

                danmaku.NewMessage += LiveDanmaku_NewMessage;
                danmaku.OnClose += LiveDanmaku_OnClose;
                // StopAsync() 会 Dispose 定时器，同一 VM 再次 LoadData（刷新/切房）前必须重建，
                // 否则访问已释放 Timer 的 Enabled 会抛 ObjectDisposedException 并中断加载。
                EnsureMessageProcessTimer();
                if (!_messageProcessTimer.Enabled)
                {
                    _messageProcessTimer.Start();
                }
                // 弹幕连接不阻塞取流：此前 await Start 在取画质之前，
                // 弹幕 ws.Connect 无超时一旦挂住，播放地址永远不会去取、一直转圈。
                _ = StartDanmakuAsync(danmaku, result.DanmakuData, seq);

                if (detail.Status)
                {
                    var qualityAwait = qualityTask ?? Site.GetPlayQuality(result);
                    var qualityCompleted = await Task.WhenAny(qualityAwait, Task.Delay(20000));
                    if (qualityCompleted != qualityAwait)
                    {
                        throw new TimeoutException("取画质超时（20s）");
                    }
                    var playQualities = await qualityAwait;
                    LogHelper.Log($"[切房耗时] 详情+画质 {loadWatch.ElapsedMilliseconds}ms", LogType.INFO);
                    if (seq != _loadSeq) return;
                    if (Site.Name == "虎牙直播")
                    {
                        //HDR无法播放
                        playQualities = playQualities.Where(x => !x.Quality.Contains("HDR")).ToList();
                    }
                    Qualities = playQualities;
                    if (Qualities != null && Qualities.Count > 0)
                    {
                        CurrentQuality = Qualities[0];
                    }
                    else
                    {
                        LoadFailed?.Invoke(this, "未获取到播放画质，请稍后刷新重试");
                    }
                }
                else
                {
                    ObserveAbandoned(qualityTask);
                    LoadFailed?.Invoke(this, result.IsRecord ? "该房间正在轮播/回放，暂无法播放" : "该房间未开播");
                }
                DatabaseHelper.AddHistory(new Models.HistoryItem()
                {
                    Photo = Photo,
                    RoomID = RoomID,
                    SiteName = Site.Name,
                    UserName = Name
                });

            }
            catch (Exception ex)
            {
                if (seq == _loadSeq)
                {
                    HandleError(ex);
                    LoadFailed?.Invoke(this, "直播间加载失败，请刷新重试");
                }
            }
            finally
            {
                if (seq == _loadSeq)
                {
                    Loading = false;
                }
            }
        }

        // 超时/未开播时被放弃的并行任务：观察其异常，避免未观察异常干扰，
        // 任务本身在后台自行结束（签名等待已有 15 秒上限，不会无限堵队列）。
        private static void ObserveAbandoned(Task task)
        {
            if (task == null) return;
            _ = task.ContinueWith(t => { var ignored = t.Exception; },
                System.Threading.Tasks.TaskContinuationOptions.OnlyOnFaulted);
        }

        private async Task StartDanmakuAsync(ILiveDanmaku danmaku, object danmakuData, int seq)
        {
            try
            {
                var startTask = danmaku.Start(danmakuData);
                var completed = await Task.WhenAny(startTask, Task.Delay(8000));
                if (completed != startTask)
                {
                    LogHelper.Log("[LiveRoomVM] 弹幕连接超时（8s），不阻塞播放", LogType.INFO);
                }
                else
                {
                    await startTask;
                }
                // 连接完成时若已切房，立即停掉这个过期连接，避免多房间弹幕叠加
                if (seq != _loadSeq)
                {
                    danmaku.NewMessage -= LiveDanmaku_NewMessage;
                    danmaku.OnClose -= LiveDanmaku_OnClose;
                    await danmaku.Stop();
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log("[LiveRoomVM] 弹幕连接失败", LogType.ERROR, ex);
            }
        }

        Timer scTimer;
        public void SetSCTimer()
        {
            KeepSC = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.KEEP_SUPER_CHAT, true);
            if (KeepSC)
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                 {
                     foreach (var item in SuperChatMessages)
                     {
                         item.ShowCountdown = false;
                     }
                 });
                scTimer?.Stop();
                scTimer?.Dispose();
                scTimer = null;
            }
            else
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    foreach (var item in SuperChatMessages)
                    {
                        item.ShowCountdown = true;
                        item.CountdownTime = Convert.ToInt32(item.EndTime.Subtract(DateTime.Now).TotalSeconds);
                    }
                });
                scTimer?.Stop();
                scTimer?.Dispose();
                scTimer = new Timer(1000);
                scTimer.Elapsed += (s, e) =>
                {
                    _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        for (var i = SuperChatMessages.Count - 1; i >= 0; i--)
                        {
                            var item = SuperChatMessages[i];
                            item.CountdownTime--;
                            if (item.CountdownTime <= 0)
                            {
                                SuperChatMessages.RemoveAt(i);
                            }
                        }
                    });

                };
                scTimer.Start();
            }
        }

        private void SetWindowTitle()
        {
            if (SettingHelper.GetValue(SettingHelper.NEW_WINDOW_LIVEROOM, false))
            {
                Windows.UI.ViewManagement.ApplicationView.GetForCurrentView().Title = $"{Title} - {SiteName}";
            }
        }

        private void AddFavorite()
        {
            if (Site == null || RoomID == null || RoomID == "0" || RoomID == "") return;
            try
            {
                DatabaseHelper.AddFavorite(new Models.FavoriteItem()
                {
                    Photo = Photo,
                    RoomID = RoomID,
                    SiteName = Site.Name,
                    UserName = Name
                });
                FavoriteID = DatabaseHelper.CheckFavorite(RoomID, Site.Name);
                IsFavorite = true;
                MessageCenter.UpdateFavorite();
            }
            catch (Exception ex)
            {
                HandleError(ex, "关注失败");
            }
        }
        private void RemoveFavorite()
        {
            if (FavoriteID == null)
            {
                return;
            }
            try
            {
                DatabaseHelper.DeleteFavorite(FavoriteID.Value);
                FavoriteID = null;
                IsFavorite = false;
                MessageCenter.UpdateFavorite();
            }
            catch (Exception ex)
            {
                HandleError(ex, "取消关注失败");
            }
        }

        public async void LoadPlayUrl()
        {
            int seq = _loadSeq;
            var site = Site;
            var roomDetail = detail;
            var quality = CurrentQuality;
            if (site == null || roomDetail == null || quality == null)
            {
                return;
            }
            try
            {
                // 断流重连时尽量保持原线路索引（对齐 pure_live changeLine / refresh）
                int preferIndex = 0;
                if (Lines != null && CurrentLine != null)
                {
                    var idx = Lines.IndexOf(CurrentLine);
                    if (idx >= 0) preferIndex = idx;
                }

                var urlWatch = System.Diagnostics.Stopwatch.StartNew();
                var urlTask = site.GetPlayUrls(roomDetail, quality);
                var urlCompleted = await Task.WhenAny(urlTask, Task.Delay(20000));
                if (urlCompleted != urlTask)
                {
                    throw new TimeoutException("取播放地址超时（20s）");
                }
                var data = await urlTask;
                LogHelper.Log($"[切房耗时] 播放地址 {urlWatch.ElapsedMilliseconds}ms 线路数={(data == null ? 0 : data.Count)}", LogType.INFO);
                // 切房后旧房间的播放地址直接丢弃，不覆盖新房间
                if (seq != _loadSeq || detail != roomDetail)
                {
                    return;
                }
                if (data == null || data.Count == 0)
                {
                    Utils.ShowMessageToast("加载播放地址失败");
                    LoadFailed?.Invoke(this, "加载播放地址失败，请刷新重试");
                    return;
                }
                List<PlayurlLine> ls = new List<PlayurlLine>();
                for (int i = 0; i < data.Count; i++)
                {
                    ls.Add(new PlayurlLine()
                    {
                        Name = $"线路{i + 1}",
                        Url = data[i]
                    });
                }

                Lines = ls;
                if (preferIndex >= ls.Count) preferIndex = 0;
                // 强制触发播放：先清空再赋值，避免引用相等导致不刷新
                currentLine = null;
                CurrentLine = Lines[preferIndex];
            }
            catch (Exception ex)
            {
                LogHelper.Log("[LiveRoomVM.LoadPlayUrl] 加载播放地址失败", LogType.ERROR, ex);
                if (seq == _loadSeq)
                {
                    Utils.ShowMessageToast("加载播放地址失败");
                    LoadFailed?.Invoke(this, "加载播放地址失败，请刷新重试");
                }
            }




        }

        public async void LoadSuperChat(int seq)
        {
            try
            {
                var data = await Site.GetSuperChatMessages(RoomID);
                if (seq != _loadSeq)
                {
                    return;
                }
                if (data != null && data.Count > 0)
                {
                    foreach (var item in data)
                    {
                        SuperChatMessages.Insert(0, new SuperChatItem(item, KeepSC ? false : true));
                    }
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log("加载SC失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("加载SC失败");
            }

        }
        private async void LiveDanmaku_OnClose(object sender, string e)
        {
            if (sender != LiveDanmaku)
            {
                return;
            }

            await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                Messages.Add(new LiveMessage()
                {
                    Type = LiveMessageType.Chat,
                    UserName = "系统",
                    Message = "连接已经关闭"
                });
            });
        }
        public CoreDispatcher Dispatcher { get; set; }

        private void ProcessMessageQueue(object sender, ElapsedEventArgs e)
        {
            if (_messageQueue.IsEmpty) return;
            // UI 还没处理完上一批时不再投递，避免 Dispatcher 队列无限积压；
            // 积压弹幕直接丢弃旧的，只保留最近 MESSAGE_QUEUE_MAX 条。
            if (System.Threading.Interlocked.CompareExchange(ref _messageDispatchPending, 1, 0) != 0)
            {
                LiveMessage dropped;
                while (_messageQueue.Count > MESSAGE_QUEUE_MAX && _messageQueue.TryDequeue(out dropped)) { }
                return;
            }

            var messagesToProcess = new List<LiveMessage>();
            LiveMessage msg;
            while (_messageQueue.Count > MESSAGE_QUEUE_MAX && _messageQueue.TryDequeue(out msg)) { }
            for (int i = 0; i < MESSAGE_BATCH_SIZE && _messageQueue.TryDequeue(out msg); i++)
            {
                messagesToProcess.Add(msg);
            }

            if (messagesToProcess.Count == 0)
            {
                System.Threading.Interlocked.Exchange(ref _messageDispatchPending, 0);
                return;
            }

            try
            {
                var dispatch = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                try
                {
                    foreach (var m in messagesToProcess)
                    {
                        while (Messages.Count >= MessageCleanCount)
                        {
                            Messages.RemoveAt(0);
                        }
                        if (!Utils.IsXbox)
                        {
                            Messages.Add(m);
                        }
                        AddDanmaku?.Invoke(this, m);
                    }
                }
                finally
                {
                    System.Threading.Interlocked.Exchange(ref _messageDispatchPending, 0);
                }
                });
                // 投递本身失败时也要复位标记，否则弹幕处理会永久停摆
                _ = dispatch.AsTask().ContinueWith(t =>
                {
                    if (t.IsFaulted || t.IsCanceled)
                    {
                        System.Threading.Interlocked.Exchange(ref _messageDispatchPending, 0);
                    }
                });
            }
            catch
            {
                System.Threading.Interlocked.Exchange(ref _messageDispatchPending, 0);
            }
        }

        private void LiveDanmaku_NewMessage(object sender, LiveMessage e)
        {
            // 已切房的旧弹幕连接消息一律丢弃，避免串房
            if (sender != LiveDanmaku)
            {
                return;
            }
            // Online 和 SuperChat 立即处理
            if (e.Type == LiveMessageType.Online)
            {
                // 人气值只保留最新一次投递，避免长时间观看后 Dispatcher 积压
                var online = Convert.ToInt64(e.Data);
                if (System.Threading.Interlocked.Exchange(ref _pendingOnline, online) == -1)
                {
                    var onlineDispatch = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        var latest = System.Threading.Interlocked.Exchange(ref _pendingOnline, -1);
                        if (latest >= 0)
                        {
                            Online = latest;
                        }
                    });
                    _ = onlineDispatch.AsTask().ContinueWith(t =>
                    {
                        if (t.IsFaulted || t.IsCanceled)
                        {
                            System.Threading.Interlocked.Exchange(ref _pendingOnline, -1);
                        }
                    });
                }
                return;
            }

            if (e.Type == LiveMessageType.SuperChat)
            {
                _ = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    SuperChatMessages.Insert(0, new SuperChatItem(e.Data as LiveSuperChatMessage, KeepSC ? false : true));
                });
                return;
            }

            if (e.Type == LiveMessageType.Chat)
            {
                // 屏蔽词过滤在入队前处理
                if (settingVM.ShieldWords != null && settingVM.ShieldWords.Count > 0)
                {
                    if (settingVM.ShieldWords.FirstOrDefault(x => e.Message.Contains(x)) != null) return;
                }

                // 普通弹幕加入队列批量处理；队列满时丢弃新弹幕，保 UI 不被堵死
                if (_messageQueue.Count < MESSAGE_QUEUE_MAX)
                {
                    _messageQueue.Enqueue(e);
                }
                return;
            }
        }

        public async void Stop()
        {
            await StopAsync();
        }

        /// <summary>
        /// 可等待的停止：切房/刷新时必须 await 完成后再 LoadData。
        /// 先递增代次并摘掉 LiveDanmaku 引用再等待，避免旧停止流程
        /// 在后台完成后把新房间的弹幕对象置空（此前切房转圈/串房的主因之一）。
        /// 弹幕 Stop 最多等 3 秒，超时放弃等待、不阻塞切房。
        /// </summary>
        private async Task StopDanmakuInBackground(ILiveDanmaku danmaku)
        {
            try
            {
                await Task.WhenAny(danmaku.Stop(), Task.Delay(5000));
            }
            catch (Exception ex)
            {
                LogHelper.Log("[LiveRoomVM.StopAsync] 停止弹幕失败", LogType.ERROR, ex);
            }
        }

        public async Task StopAsync()
        {
            _loadSeq++;
            _messageProcessTimer?.Stop();
            _messageProcessTimer?.Dispose();
            _messageProcessTimer = null;
            scTimer?.Stop();
            scTimer?.Dispose();
            scTimer = null;
            // 清空消息队列
            while (_messageQueue.TryDequeue(out _)) { }
            Messages.Clear();
            var danmaku = LiveDanmaku;
            LiveDanmaku = null;
            if (danmaku != null)
            {
                danmaku.NewMessage -= LiveDanmaku_NewMessage;
                danmaku.OnClose -= LiveDanmaku_OnClose;
                // 引用已摘掉、旧弹幕消息会被 sender 校验丢弃，停止动作放后台即可，
                // 不再让切房等待 ws.Close（此前最多等 3 秒，是切房慢的来源之一）。
                _ = StopDanmakuInBackground(danmaku);
            }
        }
    }

    public class PlayurlLine
    {
        public string Name { get; set; }
        public string Url { get; set; }
    }
    public class SettingsItem<T>
    {

        public string Name { get; set; }
        public T Value { get; set; }
    }

    public class SuperChatItem : LiveSuperChatMessage, INotifyPropertyChanged
    {
        public SuperChatItem(LiveSuperChatMessage message, bool showCountdown)
        {
            UserName = message.UserName;
            Face = message.Face;
            Message = message.Message;
            Price = message.Price;
            PriceUnit = message.PriceUnit;
            StartTime = message.StartTime;
            EndTime = message.EndTime;
            BackgroundColor = message.BackgroundColor;
            BackgroundBottomColor = message.BackgroundBottomColor;
            CountdownTime = Convert.ToInt32(EndTime.Subtract(DateTime.Now).TotalSeconds);
            ShowCountdown = showCountdown;
        }
        public event PropertyChangedEventHandler PropertyChanged;
        private void DoPropertyChanged(string name)
        {
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        }
        private int _countdownTime = 0;
        public int CountdownTime
        {
            get { return _countdownTime; }
            set { _countdownTime = value; DoPropertyChanged("CountdownTime"); }
        }

        public string StartTimeStr
        {
            get
            {
                return StartTime.ToString("HH:mm:ss");
            }
        }

        private bool showCountdown = false;

        public bool ShowCountdown
        {
            get { return showCountdown; }
            set { showCountdown = value; DoPropertyChanged("ShowCountdown"); }
        }


    }
}
