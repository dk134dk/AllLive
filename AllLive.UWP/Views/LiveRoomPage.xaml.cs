using AllLive.UWP.Models;
using AllLive.UWP.ViewModels;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;
using AllLive.Core.Models;
using AllLive.UWP.Helper;
using Microsoft.UI.Xaml.Controls;
using NSDanmaku.Model;
using Windows.UI.ViewManagement;
using Windows.UI.Popups;
using Windows.System.Display;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Graphics.Imaging;
using Windows.UI.Xaml.Media.Imaging;
using Windows.Graphics.Display;
using Windows.UI;
using Windows.ApplicationModel.Core;
using System.Diagnostics;
using Newtonsoft.Json;
using Windows.UI.Core;
using FFmpegInteropX;
using Windows.Media.Playback;
using System.Text;
using System.Runtime;
using System.Collections.ObjectModel;
using System.Threading;
// https://go.microsoft.com/fwlink/?LinkId=234238 上介绍了“空白页”项模板

namespace AllLive.UWP.Views
{
    /// <summary>
    /// 可用于自身或导航至 Frame 内部的空白页。
    /// </summary>
    public sealed partial class LiveRoomPage : Page
    {
        readonly LiveRoomVM liveRoomVM;
        readonly SettingVM settingVM;

        FFmpegInteropX.FFmpegMediaSource interopMSS;
        readonly MediaPlayer mediaPlayer;

        DisplayRequest dispRequest;
        PageArgs pageArgs;
        private string _currentRoomId;
        private readonly AllLive.Core.Danmaku.DouyuSendClient _douyuSend = new AllLive.Core.Danmaku.DouyuSendClient();
        //当前处于小窗
        private bool isMini = false;
        // 用户手动隐藏右侧互动栏（与全屏/全窗口的自动隐藏区分，退出全屏后保持隐藏）
        private bool _rightPanelHidden = false;
        // 播放页关注列表：刷新防重入 + 序号丢弃过期结果
        private bool _followLoading = false;
        private int _followRefreshSeq = 0;
        // 切房/播放器代次：过期 SetPlayer 与旧播放器事件一律丢弃
        private bool _switchingRoom = false;
        private int _playerSeq = 0;
        private const int FOLLOW_TAB_INDEX = 3;
        DispatcherTimer timer_focus;
        DispatcherTimer controlTimer;
        
        // 标志位：是否已经清理过资源
        private bool isCleanedUp = false;

        // 播放失败重试计数器
        private int _playRetryCount = 0;
        private const int MAX_PLAY_RETRY = 3;

        // 缓冲卡顿检测（对齐 pure_live 线路失败后自动恢复）
        private DateTime? _bufferingStartedAt;
        private bool _isRecoveringFromStall;
        private const int BUFFERING_STALL_SECONDS = 15;
        // pure_live HYSDK UA，与 AllLive.Core.Huya.HYSDK_UA 一致
        private const string HUYA_PLAY_UA = "HYSDK(Windows,30000002)_APP(pc_exe&7090000&official)_SDK(trans&2.35.0.5996)";

        public LiveRoomPage()
        {
            this.InitializeComponent();

            settingVM = new SettingVM();
            liveRoomVM = new LiveRoomVM(settingVM);
            liveRoomVM.Dispatcher = this.Dispatcher;
            dispRequest = new DisplayRequest();

            Window.Current.CoreWindow.KeyDown += CoreWindow_KeyDown;
          
            liveRoomVM.ChangedPlayUrl += LiveRoomVM_ChangedPlayUrl;
            liveRoomVM.AddDanmaku += LiveRoomVM_AddDanmaku;
            liveRoomVM.LoadFailed += LiveRoomVM_LoadFailed;
            //每过2秒就设置焦点
            timer_focus = new DispatcherTimer() { Interval = TimeSpan.FromSeconds(2) };
            timer_focus.Tick += Timer_focus_Tick;
            controlTimer = new DispatcherTimer() { Interval = TimeSpan.FromSeconds(1) };
            controlTimer.Tick += ControlTimer_Tick;
            mediaPlayer = new MediaPlayer();
            mediaPlayer.PlaybackSession.PlaybackStateChanged += PlaybackSession_PlaybackStateChanged;
            mediaPlayer.PlaybackSession.BufferingStarted += PlaybackSession_BufferingStarted;
            mediaPlayer.PlaybackSession.BufferingProgressChanged += PlaybackSession_BufferingProgressChanged;
            mediaPlayer.PlaybackSession.BufferingEnded += PlaybackSession_BufferingEnded;
            mediaPlayer.MediaOpened += MediaPlayer_MediaOpened;
            mediaPlayer.MediaEnded += MediaPlayer_MediaEnded;
            mediaPlayer.MediaFailed += MediaPlayer_MediaFailed;

            timer_focus.Start();
            controlTimer.Start();
            if (Utils.IsXbox && SettingHelper.GetValue<int>(SettingHelper.XBOX_MODE, 0) == 0)
            {
                XBoxControl.Visibility = Visibility.Visible;
                StandardControl.Visibility = Visibility.Collapsed;
            }
            else
            {
                XBoxControl.Visibility = Visibility.Collapsed;
                ClearXboxSettingBind();
                StandardControl.Visibility = Visibility.Visible;
            }

            // 新窗口打开，调整UI
            if (SettingHelper.GetValue(SettingHelper.NEW_WINDOW_LIVEROOM, false))
            {
                ApplicationView.GetForCurrentView().Consolidated += LiveRoomPage_Consolidated;
                TitleBar.Visibility = Visibility.Visible;
                // 自定义标题栏
                CoreApplication.GetCurrentView().TitleBar.ExtendViewIntoTitleBar = true;
                Window.Current.SetTitleBar(TitleBar);
                SetTitleBarColor();
            }

        }

        private void LiveRoomPage_Consolidated(ApplicationView sender, ApplicationViewConsolidatedEventArgs args)
        {
            // 取消所有事件订阅
            CleanupEventSubscriptions();
            
            StopPlay();
            // 关闭窗口
            CoreWindow.GetForCurrentThread().Close();
        }

        private void CleanupEventSubscriptions()
        {
            // 防止重复清理
            if (isCleanedUp)
            {
                return;
            }
            isCleanedUp = true;
            
            // 取消 ViewModel 事件订阅
            if (liveRoomVM != null)
            {
                liveRoomVM.ChangedPlayUrl -= LiveRoomVM_ChangedPlayUrl;
                liveRoomVM.AddDanmaku -= LiveRoomVM_AddDanmaku;
                liveRoomVM.LoadFailed -= LiveRoomVM_LoadFailed;
            }
            
            // 取消 MediaPlayer 事件订阅
            if (mediaPlayer != null)
            {
                mediaPlayer.PlaybackSession.PlaybackStateChanged -= PlaybackSession_PlaybackStateChanged;
                mediaPlayer.PlaybackSession.BufferingStarted -= PlaybackSession_BufferingStarted;
                mediaPlayer.PlaybackSession.BufferingProgressChanged -= PlaybackSession_BufferingProgressChanged;
                mediaPlayer.PlaybackSession.BufferingEnded -= PlaybackSession_BufferingEnded;
                mediaPlayer.MediaOpened -= MediaPlayer_MediaOpened;
                mediaPlayer.MediaEnded -= MediaPlayer_MediaEnded;
                mediaPlayer.MediaFailed -= MediaPlayer_MediaFailed;
            }
            
            // 取消 Timer 事件订阅
            if (timer_focus != null)
            {
                timer_focus.Tick -= Timer_focus_Tick;
            }
            if (controlTimer != null)
            {
                controlTimer.Tick -= ControlTimer_Tick;
            }
            
            // 取消窗口事件订阅
            try
            {
                Window.Current.CoreWindow.KeyDown -= CoreWindow_KeyDown;
            }
            catch { }
            
            // 如果是新窗口模式，取消 Consolidated 事件
            if (SettingHelper.GetValue(SettingHelper.NEW_WINDOW_LIVEROOM, false))
            {
                try
                {
                    ApplicationView.GetForCurrentView().Consolidated -= LiveRoomPage_Consolidated;
                }
                catch { }
            }
        }

     
        private void SetTitleBarColor()
        {
            var settingTheme = SettingHelper.GetValue<int>(SettingHelper.THEME, 0);
            UISettings uiSettings = new UISettings();
            var color = uiSettings.GetColorValue(UIColorType.Foreground);
            if (settingTheme != 0)
            {
                color = settingTheme == 1 ? Colors.Black : Colors.White;

            }
            ApplicationViewTitleBar titleBar = ApplicationView.GetForCurrentView().TitleBar;

            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
            titleBar.ButtonForegroundColor = color;
            titleBar.ButtonBackgroundColor = Colors.Transparent;
            titleBar.BackgroundColor = Colors.Transparent;
        }
        private void HideTitleBar(bool hide)
        {
            if (SettingHelper.GetValue(SettingHelper.NEW_WINDOW_LIVEROOM, false))
            {
                if (hide)
                {
                    Grid.SetRow(GridContent, 0);
                    Grid.SetRowSpan(GridContent, 2);
                    TitleBarGrid.Visibility = Visibility.Collapsed;
                    Window.Current.SetTitleBar(null);
                }
                else
                {
                    Grid.SetRow(GridContent, 1);
                    Grid.SetRowSpan(GridContent, 1);
                    TitleBarGrid.Visibility = Visibility.Visible;
                    Window.Current.SetTitleBar(TitleBar);
                }
            }
            else
            {
                MessageCenter.HideTitlebar(hide);
            }
        }
        private void ClearXboxSettingBind()
        {
            XboxSuperChat.ClearValue(ListView.ItemsSourceProperty);
            xboxSettingsDMSize.ClearValue(ComboBox.SelectedValueProperty);
            xboxSettingsDecoder.ClearValue(ToggleSwitch.IsOnProperty);
            xboxSettingsDMArea.ClearValue(ComboBox.SelectedIndexProperty);
            xboxSettingsDMOpacity.ClearValue(ComboBox.SelectedValueProperty);
            xboxSettingsDMSpeed.ClearValue(ComboBox.SelectedValueProperty);
            xboxSettingsDMStyle.ClearValue(ComboBox.SelectedValueProperty);
            xboxSettingsDMColorful.ClearValue(ToggleSwitch.IsOnProperty);
            xboxSettingsDMFontWeight.ClearValue(ComboBox.SelectedIndexProperty);
        }

        #region 播放器事件
        private async void MediaPlayer_MediaEnded(MediaPlayer sender, object args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, async () =>
            {
                // 切房拆旧播放器触发的 Ended 不是新房间断流，忽略
                if (_switchingRoom || liveRoomVM.Loading)
                {
                    return;
                }
                if (liveRoomVM.Living)
                {
                    // 直播流 URL 过期 / CDN 主动断开：重新拉流（限制次数避免死循环）
                    if (_playRetryCount < MAX_PLAY_RETRY)
                    {
                        _playRetryCount++;
                        PlayerLoading.Visibility = Visibility.Visible;
                        PlayerLoadText.Text = $"流结束，重连中({_playRetryCount}/{MAX_PLAY_RETRY})";
                        await Task.Delay(800);
                        liveRoomVM.LoadPlayUrl();
                    }
                    else
                    {
                        // 连续结束多次：走线路切换 / 完整刷新逻辑
                        PlayError();
                    }
                }
                else
                {
                    liveRoomVM.Living = false;
                }
            });
        }

        private async void PlaybackSession_BufferingEnded(MediaPlaybackSession sender, object args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                _bufferingStartedAt = null;
                PlayerLoading.Visibility = Visibility.Collapsed;
            });

        }

        private async void PlaybackSession_BufferingProgressChanged(MediaPlaybackSession sender, object args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                PlayerLoadText.Text = sender.BufferingProgress.ToString("p");
            });
        }

        private async void PlaybackSession_BufferingStarted(MediaPlaybackSession sender, object args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                _bufferingStartedAt = DateTime.UtcNow;
                PlayerLoading.Visibility = Visibility.Visible;
                PlayerLoadText.Text = "缓冲中";
            });
        }

        private async void MediaPlayer_MediaFailed(MediaPlayer sender, MediaPlayerFailedEventArgs args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                // 切房拆旧播放器触发的 Failed 不是新房间失败，忽略，
                // 否则会拿旧线路重拉流并与新房间加载互相覆盖、卡在转圈。
                if (_switchingRoom || liveRoomVM.Loading)
                {
                    return;
                }
                PlayError();
            });

        }

        private async void MediaPlayer_MediaOpened(MediaPlayer sender, object args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                //保持屏幕常亮
                dispRequest.RequestActive();
                PlayerLoading.Visibility = Visibility.Collapsed;
                _playRetryCount = 0;
                SetMediaInfo();
            });
        }

        private async void PlaybackSession_PlaybackStateChanged(MediaPlaybackSession sender, object args)
        {
            await this.Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, () =>
            {
                switch (sender.PlaybackState)
                {
                    case MediaPlaybackState.None:
                        break;
                    case MediaPlaybackState.Opening:
                        PlayerLoading.Visibility = Visibility.Visible;
                        PlayerLoadText.Text = "加载中";
                        break;
                    case MediaPlaybackState.Buffering:
                        PlayerLoading.Visibility = Visibility.Visible;
                        PlayerLoadText.Text = "缓冲中";
                        break;
                    case MediaPlaybackState.Playing:
                        _bufferingStartedAt = null;
                        PlayerLoading.Visibility = Visibility.Collapsed;
                        PlayBtnPlay.Visibility = Visibility.Collapsed;
                        PlayBtnPause.Visibility = Visibility.Visible;
                        dispRequest.RequestActive();
                        liveRoomVM.Living = true;
                        SetMediaInfo();
                        break;
                    case MediaPlaybackState.Paused:
                        PlayerLoading.Visibility = Visibility.Collapsed;
                        PlayBtnPlay.Visibility = Visibility.Visible;
                        PlayBtnPause.Visibility = Visibility.Collapsed;
                        break;
                    default:
                        break;
                }
            });
        }

        private void SetMediaInfo()
        {
            try
            {

                var str = $"Url: {liveRoomVM.CurrentLine?.Url ?? ""}\r\n";
                str += $"Quality: {liveRoomVM.CurrentQuality?.Quality ?? ""}\r\n";
                str += $"Video Codec: {interopMSS.CurrentVideoStream.CodecName}\r\nAudio Codec:{interopMSS.AudioStreams[0].CodecName}\r\n";
                str += $"Resolution: {interopMSS.CurrentVideoStream.PixelWidth} x {interopMSS.CurrentVideoStream.PixelHeight}\r\n";
                str += $"Video Bitrate: {interopMSS.CurrentVideoStream.Bitrate / 1024} Kbps\r\n";
                str += $"Audio Bitrate: {interopMSS.AudioStreams[0].Bitrate / 1024} Kbps\r\n";
                str += $"Decoder Engine: {interopMSS.CurrentVideoStream.DecoderEngine.ToString()}";
                txtInfo.Text = str;
            }
            catch (Exception ex)
            {
                txtInfo.Text = $"读取信息失败\r\n{ex.Message}";
            }



        }

        #endregion



        private void LiveRoomVM_AddDanmaku(object sender, LiveMessage e)
        {

            if (DanmuControl.Visibility == Visibility.Visible)
            {
                var color = DanmuSettingColourful.IsOn ?
                    Color.FromArgb(e.Color.A, e.Color.R, e.Color.G, e.Color.B) :
                    Colors.White;
                DanmuControl.AddLiveDanmu(e.Message, false, color);
            }

        }

        private async void CoreWindow_KeyDown(Windows.UI.Core.CoreWindow sender, Windows.UI.Core.KeyEventArgs args)
        {
            var elent = FocusManager.GetFocusedElement();
            if (elent is TextBox || elent is AutoSuggestBox)
            {
                args.Handled = false;
                return;
            }
            if (XBoxSplitView.IsPaneOpen)
            {
                if (args.VirtualKey == Windows.System.VirtualKey.GamepadMenu)
                {
                    XBoxSplitView.IsPaneOpen = false;
                    args.Handled = true;
                    return;
                }
                if (args.VirtualKey == Windows.System.VirtualKey.GamepadB)
                {
                    if (XboxSuperChat.Visibility == Visibility.Visible)
                    {
                        XBoxSplitView.IsPaneOpen = false;
                    }
                    args.Handled = true;
                    return;
                }
                args.Handled = false;
                return;
            }
            args.Handled = true;
            switch (args.VirtualKey)
            {
                //case Windows.System.VirtualKey.Space:
                //    if (mediaPlayer.PlaybackSession.CanPause)
                //    {
                //        mediaPlayer.Pause();
                //    }
                //    else
                //    {
                //        mediaPlayer.Play();
                //    }
                //    break;

                case Windows.System.VirtualKey.Up:
                    if (mediaPlayer.Volume + 0.1 > 1)
                    {
                        mediaPlayer.Volume = 1;
                    }
                    else
                    {
                        mediaPlayer.Volume += 0.1;
                    }


                    TxtToolTip.Text = "音量:" + mediaPlayer.Volume.ToString("P");
                    ToolTip.Visibility = Visibility.Visible;
                    await Task.Delay(2000);
                    ToolTip.Visibility = Visibility.Collapsed;
                    break;

                case Windows.System.VirtualKey.Down:
                    if (mediaPlayer.Volume - 0.1 < 0)
                    {
                        mediaPlayer.Volume = 0;
                    }
                    else
                    {
                        mediaPlayer.Volume -= 0.1;
                    }


                    if (mediaPlayer.Volume == 0)
                    {
                        TxtToolTip.Text = "静音";
                    }
                    else
                    {
                        TxtToolTip.Text = "音量:" + mediaPlayer.Volume.ToString("P");
                    }
                    ToolTip.Visibility = Visibility.Visible;
                    await Task.Delay(2000);
                    ToolTip.Visibility = Visibility.Collapsed;
                    break;
                case Windows.System.VirtualKey.Escape:
                    SetFullScreen(false);

                    break;
                case Windows.System.VirtualKey.F8:
                case Windows.System.VirtualKey.T:
                    //小窗播放
                    MiniWidnows(BottomBtnExitMiniWindows.Visibility == Visibility.Visible);

                    break;
                case Windows.System.VirtualKey.F12:
                case Windows.System.VirtualKey.W:
                    SetFullWindow(PlayBtnFullWindow.Visibility == Visibility.Visible);
                    break;
                case Windows.System.VirtualKey.F11:
                case Windows.System.VirtualKey.F:
                case Windows.System.VirtualKey.Enter:
                    SetFullScreen(PlayBtnFullScreen.Visibility == Visibility.Visible);
                    break;
                case Windows.System.VirtualKey.F10:
                    await CaptureVideo();
                    break;
                case Windows.System.VirtualKey.F9:
                case Windows.System.VirtualKey.D:
                case Windows.System.VirtualKey.GamepadX:
                    //if (DanmuControl.Visibility == Visibility.Visible)
                    //{
                    //    DanmuControl.Visibility = Visibility.Collapsed;

                    //}
                    //else
                    //{
                    //    DanmuControl.Visibility = Visibility.Visible;
                    //}
                    PlaySWDanmu.IsOn = DanmuControl.Visibility != Visibility.Visible;
                    break;
                case Windows.System.VirtualKey.GamepadA:
                    ShowControl(control.Visibility == Visibility.Collapsed);
                    break;
                case Windows.System.VirtualKey.GamepadMenu:
                    //打开设置
                    XBoxSettings.Visibility = Visibility.Visible;
                    XboxSuperChat.Visibility = Visibility.Collapsed;
                    XBoxSplitView.IsPaneOpen = true;
                    break;
                case Windows.System.VirtualKey.GamepadLeftTrigger:
                    //刷新直播间
                    BottomBtnRefresh_Click(this, null);
                    break;
                case Windows.System.VirtualKey.GamepadB:
                    //退出直播间
                    this.Frame.GoBack();
                    break;
                case Windows.System.VirtualKey.GamepadY:
                    //查看SC
                    XBoxSettings.Visibility = Visibility.Collapsed;
                    XboxSuperChat.Visibility = Visibility.Visible;
                    XBoxSplitView.IsPaneOpen = true;
                    break;
                case Windows.System.VirtualKey.GamepadRightTrigger:
                    //关注/取消关注
                    if (liveRoomVM.IsFavorite)
                    {
                        liveRoomVM.RemoveFavoriteCommand.Execute(null);
                        Utils.ShowMessageToast("已取消关注");
                    }
                    else
                    {
                        liveRoomVM.AddFavoriteCommand.Execute(null);
                        Utils.ShowMessageToast("已添加关注");
                    }

                    break;
                default:
                    break;
            }
        }


        private void LiveRoomVM_ChangedPlayUrl(object sender, string e)
        {
            _ = SetPlayer(e);
        }

        private void LiveRoomVM_LoadFailed(object sender, string message)
        {
            // 加载/取流失败必须收尾转圈并提示，不再永久转圈无反应
            _bufferingStartedAt = null;
            PlayerLoading.Visibility = Visibility.Collapsed;
            if (!string.IsNullOrEmpty(message))
            {
                Utils.ShowMessageToast(message);
            }
        }

        private async Task SetPlayer(string url)
        {
            int seq = ++_playerSeq;
            try
            {
                _bufferingStartedAt = null;
                PlayerLoading.Visibility = Visibility.Visible;
                PlayerLoadText.Text = "加载中";
                if (mediaPlayer != null)
                {
                    mediaPlayer.Pause();
                    mediaPlayer.Source = null;
                }
                if (interopMSS != null)
                {
                    // FFmpeg 源释放可能阻塞，长时间播放后尤其明显；放后台释放，
                    // 不堵 UI 线程（此前切房点击后转圈没反应的可能来源）。
                    var oldSource = interopMSS;
                    interopMSS = null;
                    _ = Task.Run(() => { try { oldSource.Dispose(); } catch { } });
                }

                var config = new MediaSourceConfig();
                config.FFmpegOptions.Add("rtsp_transport", "tcp");
                // 直播流断线重连（对齐 pure_live fijk reconnect / network-timeout）
                config.FFmpegOptions.Add("reconnect", "1");
                config.FFmpegOptions.Add("reconnect_streamed", "1");
                config.FFmpegOptions.Add("reconnect_delay_max", "5");
                config.FFmpegOptions.Add("rw_timeout", "15000000"); // 15s, 微秒
                config.FFmpegOptions.Add("timeout", "15000000");
                // 减小首帧探测量，切房开播更快；若出现无声/花屏可去掉这两行
                config.FFmpegOptions.Add("probesize", "1000000");
                config.FFmpegOptions.Add("analyzeduration", "1000000");
                var decoder = SettingHelper.GetValue<int>(SettingHelper.VIDEO_DECODER, Utils.IsXbox ? 1 : 0);
                switch (decoder)
                {
                    case 1:
                        config.Video.VideoDecoderMode = VideoDecoderMode.ForceSystemDecoder;
                        break;
                    case 2:
                        config.Video.VideoDecoderMode = VideoDecoderMode.ForceFFmpegSoftwareDecoder;
                        break;
                    default:
                        config.Video.VideoDecoderMode = VideoDecoderMode.Automatic;
                        break;
                }
                if (liveRoomVM.SiteName == "哔哩哔哩直播")
                {
                    config.FFmpegOptions.Add("user_agent", "Mozilla/5.0 BiliDroid/1.12.0 (bbcallen@gmail.com)");
                    config.FFmpegOptions.Add("referer", "https://live.bilibili.com/");
                }
                else if (liveRoomVM.SiteName == "虎牙直播")
                {
                    // pure_live: headers = { user-agent: getHuYaUA(), origin: https://www.huya.com }
                    config.FFmpegOptions.Add("user_agent", HUYA_PLAY_UA);
                    config.FFmpegOptions.Add("headers", "Origin: https://www.huya.com\r\nReferer: https://www.huya.com/\r\n");
                }
                FFmpegInteropX.FFmpegMediaSource created;
                var playerWatch = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    var createTask = FFmpegMediaSource.CreateFromUriAsync(url, config).AsTask();
                    var createCompleted = await Task.WhenAny(createTask, Task.Delay(20000));
                    if (createCompleted != createTask)
                    {
                        // 打开超时：迟到的源后台释放，走失败重试而不是永久转圈
                        _ = createTask.ContinueWith(t =>
                        {
                            try
                            {
                                if (!t.IsFaulted && !t.IsCanceled && t.Result != null)
                                {
                                    t.Result.Dispose();
                                }
                            }
                            catch { }
                        });
                        throw new TimeoutException("播放器打开超时（20s）");
                    }
                    created = await createTask;
                    LogHelper.Log($"[切房耗时] 播放器打开 {playerWatch.ElapsedMilliseconds}ms", LogType.INFO);
                }
                catch (Exception ex)
                {
                    LogHelper.Log("播放器初始化失败", LogType.ERROR, ex);
                    if (seq == _playerSeq)
                    {
                        PlayError();
                    }
                    return;
                }

                // 创建期间已切房/换源：丢弃过期源，不覆盖新房间播放器
                if (seq != _playerSeq)
                {
                    created.Dispose();
                    return;
                }
                interopMSS = created;
                mediaPlayer.AutoPlay = true;
                mediaPlayer.Volume = SliderVolume.Value;
                mediaPlayer.Source = interopMSS.CreateMediaPlaybackItem();
                player.SetMediaPlayer(mediaPlayer);
            }
            catch (Exception ex)
            {
                if (seq == _playerSeq)
                {
                    PlayerLoading.Visibility = Visibility.Collapsed;
                    Utils.ShowMessageToast("播放失败" + ex.Message);
                }
            }

        }

        private async void PlayError()
        {
            if (_switchingRoom || liveRoomVM.Loading)
            {
                return;
            }
            if (liveRoomVM.CurrentLine == null || liveRoomVM.Lines == null || liveRoomVM.Lines.Count == 0)
            {
                // 无可用线路时收尾转圈并提示，不再永久转圈
                _bufferingStartedAt = null;
                PlayerLoading.Visibility = Visibility.Collapsed;
                Utils.ShowMessageToast("播放失败，请刷新重试");
                return;
            }

            // 播放中断流：优先重新拉流（antiCode/token 过期是虎牙断流主因）
            // 初次打开失败：先切线路，全部失败后再重新加载
            bool wasLiving = liveRoomVM.Living;
            if (wasLiving && _playRetryCount < MAX_PLAY_RETRY)
            {
                _playRetryCount++;
                PlayerLoading.Visibility = Visibility.Visible;
                PlayerLoadText.Text = $"重连中({_playRetryCount}/{MAX_PLAY_RETRY})";
                await Task.Delay(1500);
                liveRoomVM.LoadPlayUrl();
                return;
            }

            var index = liveRoomVM.Lines.IndexOf(liveRoomVM.CurrentLine);
            if (index < 0 || index >= liveRoomVM.Lines.Count - 1)
            {
                // 所有线路都失败，尝试重新加载播放地址（获取新的antiCode/token）
                if (_playRetryCount < MAX_PLAY_RETRY)
                {
                    _playRetryCount++;
                    PlayerLoading.Visibility = Visibility.Visible;
                    PlayerLoadText.Text = $"切换线路失败，刷新地址({_playRetryCount}/{MAX_PLAY_RETRY})";
                    await Task.Delay(1000);
                    liveRoomVM.LoadPlayUrl();
                }
                else
                {
                    _playRetryCount = 0;
                    _bufferingStartedAt = null;
                    PlayerLoading.Visibility = Visibility.Collapsed;
                    LogHelper.Log("直播加载失败", LogType.ERROR, new Exception("直播加载失败"));
                    await new MessageDialog($"啊，播放失败了，请尝试以下操作\r\n1、更换清晰度或线路\r\n2、请尝试在直播设置中打开/关闭硬解试试", "播放失败").ShowAsync();
                }
            }
            else
            {
                // 对齐 pure_live line_fallback：失败后稍等再切下一线路
                PlayerLoading.Visibility = Visibility.Visible;
                PlayerLoadText.Text = $"切换线路 {index + 2}/{liveRoomVM.Lines.Count}";
                await Task.Delay(800);
                liveRoomVM.CurrentLine = liveRoomVM.Lines[index + 1];
            }
        }

        private void StopPlay()
        {
            if (mediaPlayer != null)
            {
                mediaPlayer.Pause();
                mediaPlayer.Source = null;
                // 注意：MediaPlayer 不需要 Dispose，但需要取消事件订阅（已在 OnNavigatingFrom 中处理）
            }
            if (interopMSS != null)
            {
                interopMSS.Dispose();
                interopMSS = null;
            }

            if (timer_focus != null)
            {
                timer_focus.Stop();
            }
            if (controlTimer != null)
            {
                controlTimer.Stop();
            }
            
            Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);

            liveRoomVM?.Stop();

            SetFullScreen(false);
            MiniWidnows(false);
            //取消屏幕常亮
            if (dispRequest != null)
            {
                try
                {
                    dispRequest.RequestRelease();
                }
                catch (Exception)
                {
                }

                dispRequest = null;
            }
        }
        private void ControlTimer_Tick(object sender, object e)
        {
            if (showControlsFlag != -1)
            {
                if (showControlsFlag >= 5)
                {
                    var elent = FocusManager.GetFocusedElement();
                    if (!(elent is TextBox) && !(elent is AutoSuggestBox))
                    {
                        ShowControl(false);
                        showControlsFlag = -1;
                    }
                }
                else
                {
                    showControlsFlag++;
                }
            }

            // 缓冲卡顿超时自动恢复（直播流僵死时不一定触发 MediaFailed/MediaEnded）
            if (_bufferingStartedAt.HasValue
                && !_isRecoveringFromStall
                && !_switchingRoom
                && liveRoomVM?.Loading != true
                && liveRoomVM?.Living == true
                && (DateTime.UtcNow - _bufferingStartedAt.Value).TotalSeconds >= BUFFERING_STALL_SECONDS)
            {
                _ = RecoverFromBufferingStall();
            }
        }

        private async Task RecoverFromBufferingStall()
        {
            if (_isRecoveringFromStall) return;
            _isRecoveringFromStall = true;
            try
            {
                _bufferingStartedAt = null;
                LogHelper.Log("缓冲卡顿超时，自动重连", LogType.INFO, new Exception($"stall>{BUFFERING_STALL_SECONDS}s"));
                PlayerLoading.Visibility = Visibility.Visible;
                PlayerLoadText.Text = "缓冲超时，重连中";
                // 播放中优先重新拉流拿新 token/antiCode
                if (_playRetryCount < MAX_PLAY_RETRY)
                {
                    _playRetryCount++;
                    await Task.Delay(500);
                    liveRoomVM.LoadPlayUrl();
                }
                else
                {
                    PlayError();
                }
            }
            finally
            {
                _isRecoveringFromStall = false;
            }
        }

        private void Timer_focus_Tick(object sender, object e)
        {
            var elent = FocusManager.GetFocusedElement();
            if (elent is Button || elent is AppBarButton || elent is HyperlinkButton || elent is MenuFlyoutItem)
            {
                BtnFoucs.Focus(FocusState.Programmatic);
            }

        }
        //private void btnBack_Click(object sender, RoutedEventArgs e)
        //{
        //    if (this.Frame.CanGoBack)
        //    {
        //        this.Frame.GoBack();
        //    }
        //}
        protected override void OnNavigatingFrom(NavigatingCancelEventArgs e)
        {
            // 清理所有事件订阅
            CleanupEventSubscriptions();
            
            // 停止播放并清理资源
            StopPlay();

            base.OnNavigatingFrom(e);
        }
        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            if (e.NavigationMode == Windows.UI.Xaml.Navigation.NavigationMode.New)
            {
                pageArgs = e.Parameter as PageArgs;
                if (Utils.IsXbox)
                {
                    LoadSetting();
                    LoadXboxSetting();
                }
                else
                {
                    LoadSetting();
                }

                var siteInfo = MainVM.Sites.FirstOrDefault(x => x.LiveSite.Equals(pageArgs.Site));

                liveRoomVM.SiteLogo = siteInfo.Logo;
                liveRoomVM.SiteName = siteInfo.Name;
                UpdateSuperChatEmptyText(siteInfo.Name);

                var data = pageArgs.Data as LiveRoomItem;
                _currentRoomId = data.RoomID;
                GridSendDanmaku.Visibility = siteInfo.Name == "斗鱼直播" ? Visibility.Visible : Visibility.Collapsed;
                PlayBtnSendDanmaku.Visibility = GridSendDanmaku.Visibility;
                PlayBtnSendDanmaku.Visibility = GridSendDanmaku.Visibility;
                MessageCenter.ChangeTitle("", pageArgs.Site);

                liveRoomVM.LoadData(pageArgs.Site, data.RoomID);

                // 如果是XBOX，自动进入全屏
                if (Utils.IsXbox)
                {
                    SetFullScreen(true);
                }
            }
        }

        private async Task CaptureVideo()
        {
            try
            {
                string fileName = DateTime.Now.ToString("yyyyMMddHHmmss") + ".jpg";
                StorageFolder applicationFolder = KnownFolders.PicturesLibrary;
                StorageFolder folder = await applicationFolder.CreateFolderAsync("直播截图", CreationCollisionOption.OpenIfExists);
                StorageFile saveFile = await folder.CreateFileAsync(fileName, CreationCollisionOption.OpenIfExists);
                RenderTargetBitmap bitmap = new RenderTargetBitmap();
                await bitmap.RenderAsync(player);
                var pixelBuffer = await bitmap.GetPixelsAsync();
                using (var fileStream = await saveFile.OpenAsync(FileAccessMode.ReadWrite))
                {
                    var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, fileStream);
                    encoder.SetPixelData(BitmapPixelFormat.Bgra8,
                        BitmapAlphaMode.Ignore,
                         (uint)bitmap.PixelWidth,
                         (uint)bitmap.PixelHeight,
                         DisplayInformation.GetForCurrentView().LogicalDpi,
                         DisplayInformation.GetForCurrentView().LogicalDpi,
                         pixelBuffer.ToArray());
                    await encoder.FlushAsync();
                }
                Utils.ShowMessageToast("截图已经保存至图片库");
            }
            catch (Exception)
            {
                Utils.ShowMessageToast("截图失败");
            }
        }



        private void LoadSetting()
        {
            //右侧宽度
            var width = Math.Max(320, SettingHelper.GetValue<double>(SettingHelper.RIGHT_DETAIL_WIDTH, 320));
            ColumnRight.Width = new GridLength(width, GridUnitType.Pixel);
            GridRight.SizeChanged += new SizeChangedEventHandler((sender, args) =>
            {
                if (args.NewSize.Width <= 0)
                {
                    return;
                }
                SettingHelper.SetValue<double>(SettingHelper.RIGHT_DETAIL_WIDTH, args.NewSize.Width + 16);
            });
            //软解视频
            //cbDecode.SelectedIndex= SettingHelper.GetValue<int>(SettingHelper.DECODE, 0);
            //switch (cbDecode.SelectedIndex)
            //{
            //    case 1:
            //        _config.VideoDecoderMode = VideoDecoderMode.ForceSystemDecoder;
            //        break;
            //    case 2:
            //        _config.VideoDecoderMode = VideoDecoderMode.ForceFFmpegSoftwareDecoder;
            //        break;
            //    default:
            //        _config.VideoDecoderMode = VideoDecoderMode.Automatic;
            //        break;
            //}
            //cbDecode.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.DECODE, 0);
            //cbDecode.Loaded += new RoutedEventHandler((sender, e) =>
            //{
            //    cbDecode.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
            //    {
            //        SettingHelper.SetValue(SettingHelper.DECODE, cbDecode.SelectedIndex);
            //        switch (cbDecode.SelectedIndex)
            //        {
            //            case 1:
            //                _config.VideoDecoderMode = VideoDecoderMode.ForceSystemDecoder;
            //                break;
            //            case 2:
            //                _config.VideoDecoderMode = VideoDecoderMode.ForceFFmpegSoftwareDecoder;
            //                break;
            //            default:
            //                _config.VideoDecoderMode = VideoDecoderMode.Automatic;
            //                break;
            //        }
            //        Utils.ShowMessageToast("更改清晰度或刷新后生效");
            //    });
            //});

            //swSoftwareDecode.Loaded += new RoutedEventHandler((sender, e) =>
            //{
            //    swSoftwareDecode.Toggled += new RoutedEventHandler((obj, args) =>
            //    {
            //        SettingHelper.SetValue(SettingHelper.SORTWARE_DECODING, swSoftwareDecode.IsOn);
            //        //if (mediaPlayer != null)
            //        //{
            //        //    mediaPlayer.EnableHardwareDecoding = !swSoftwareDecode.IsOn;
            //        //}

            //        Utils.ShowMessageToast("更改清晰度或刷新后生效");
            //    });
            //});
            cbDecoder.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.VIDEO_DECODER, Utils.IsXbox ? 1 : 0);
            cbDecoder.Loaded += new RoutedEventHandler((sender, e) =>
            {
                cbDecoder.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.VIDEO_DECODER, cbDecoder.SelectedIndex);
                    Utils.ShowMessageToast("更改清晰度或刷新后生效");
                });
            });
            //弹幕开关
            var state = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.SHOW, true) ? Visibility.Visible : Visibility.Collapsed;
            DanmuControl.Visibility = state;
            PlaySWDanmu.IsOn = state == Visibility.Visible;
            PlaySWDanmu.Toggled += new RoutedEventHandler((e, args) =>
            {
                var visibility = PlaySWDanmu.IsOn ? Visibility.Visible : Visibility.Collapsed;
                DanmuControl.Visibility = visibility;
                SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHOW, PlaySWDanmu.IsOn);
            });

            // 保留醒目留言
            var keepSC = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.KEEP_SUPER_CHAT, true);
            swKeepSC.IsOn = keepSC;
            liveRoomVM.SetSCTimer();
            swKeepSC.Toggled += new RoutedEventHandler((e, args) =>
            {
                SettingHelper.SetValue(SettingHelper.LiveDanmaku.KEEP_SUPER_CHAT, swKeepSC.IsOn);
                liveRoomVM.SetSCTimer();
            });

            //音量
            var volume = SettingHelper.GetDefaultPlayerVolume();
            mediaPlayer.Volume = volume;
            SliderVolume.Value = volume;
            SliderVolume.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                // 手动调节只影响本次播放，不回写默认音量设置
                mediaPlayer.Volume = SliderVolume.Value;
            });
            //亮度
            _brightness = SettingHelper.GetValue<double>(SettingHelper.PLAYER_BRIGHTNESS, 0);
            BrightnessShield.Opacity = _brightness;

            //弹幕清理
            numCleanCount.Value = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.DANMU_CLEAN_COUNT, 200);
            numCleanCount.Loaded += new RoutedEventHandler((sender, e) =>
            {
                numCleanCount.ValueChanged += new TypedEventHandler<NumberBox, NumberBoxValueChangedEventArgs>((obj, args) =>
                {
                    liveRoomVM.MessageCleanCount = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.DANMU_CLEAN_COUNT, Convert.ToInt32(args.NewValue));
                    SettingHelper.SetValue(SettingHelper.LiveDanmaku.DANMU_CLEAN_COUNT, Convert.ToInt32(args.NewValue));
                });
            });

            //互动文字大小
            numFontsize.Value = SettingHelper.GetValue<double>(SettingHelper.MESSAGE_FONTSIZE, 14.0);
            numFontsize.Loaded += new RoutedEventHandler((sender, e) =>
            {
                numFontsize.ValueChanged += new TypedEventHandler<NumberBox, NumberBoxValueChangedEventArgs>((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.MESSAGE_FONTSIZE, args.NewValue);
                });
            });


            //弹幕关键词
            LiveDanmuSettingListWords.ItemsSource = settingVM.ShieldWords;

            //弹幕顶部距离
            DanmuControl.Margin = new Thickness(0, SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.TOP_MARGIN, 0), 0, 0);
            DanmuTopMargin.Value = DanmuControl.Margin.Top;
            DanmuTopMargin.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.TOP_MARGIN, DanmuTopMargin.Value);
                DanmuControl.Margin = new Thickness(0, DanmuTopMargin.Value, 0, 0);
            });
            //弹幕大小
            DanmuControl.DanmakuSizeZoom = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.FONT_ZOOM, 1);
            DanmuSettingFontZoom.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                if (isMini) return;
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.FONT_ZOOM, DanmuSettingFontZoom.Value);
            });
            //弹幕速度
            DanmuControl.DanmakuDuration = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.SPEED, 10);
            DanmuSettingSpeed.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                if (isMini) return;
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.SPEED, DanmuSettingSpeed.Value);
            });

            //保留一位小数
            DanmuControl.Opacity = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.OPACITY, 1.0);
            DanmuSettingOpacity.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.OPACITY, DanmuSettingOpacity.Value);
            });
            //弹幕字重：正常/小粗/中粗/粗（旧版加粗 bool 迁移为中粗）
            var fontWeight = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.FONT_WEIGHT, -1);
            if (fontWeight < 0 || fontWeight > 3)
            {
                fontWeight = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.BOLD, false) ? 2 : 0;
            }
            ApplyDanmakuFontWeight(fontWeight);
            DanmuSettingFontWeight.SelectedIndex = fontWeight;
            xboxSettingsDMFontWeight.SelectedIndex = fontWeight;
            DanmuSettingFontWeight.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (DanmuSettingFontWeight.SelectedIndex >= 0)
                {
                    ApplyDanmakuFontWeight(DanmuSettingFontWeight.SelectedIndex);
                    xboxSettingsDMFontWeight.SelectedIndex = DanmuSettingFontWeight.SelectedIndex;
                }
            });
            //描边粗细
            DanmuControl.DanmakuStrokeWidth = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.STROKE_WIDTH, 2);
            DanmuSettingStrokeWidth.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.STROKE_WIDTH, DanmuSettingStrokeWidth.Value);
            });
            //弹幕样式
            var danmuStyle = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.BORDER_STYLE, 2);
            if (danmuStyle > 2)
            {
                danmuStyle = 2;
            }
            DanmuControl.DanmakuStyle = (DanmakuBorderStyle)danmuStyle;
            DanmuSettingStyle.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (DanmuSettingStyle.SelectedIndex != -1)
                {
                    SettingHelper.SetValue<int>(SettingHelper.LiveDanmaku.BORDER_STYLE, DanmuSettingStyle.SelectedIndex);
                }
            });


            //弹幕显示区域
            DanmuControl.DanmakuArea = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.AREA, 1);
            DanmuSettingArea.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.AREA, DanmuSettingArea.Value);
            });

            //彩色弹幕
            DanmuSettingColourful.IsOn = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.COLOURFUL, true);
            DanmuSettingColourful.Toggled += new RoutedEventHandler((e, args) =>
            {
                SettingHelper.SetValue<bool>(SettingHelper.LiveDanmaku.COLOURFUL, DanmuSettingColourful.IsOn);
            });
        }
        private void LoadXboxSetting()
        {

            xboxSettingsDecoder.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.VIDEO_DECODER, Utils.IsXbox ? 1 : 0);
            xboxSettingsDecoder.Loaded += new RoutedEventHandler((sender, e) =>
            {
                xboxSettingsDecoder.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.VIDEO_DECODER, xboxSettingsDecoder.SelectedIndex);
                    Utils.ShowMessageToast("更改清晰度或刷新后生效");
                });
            });

            //弹幕开关
            var state = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.SHOW, true) ? Visibility.Visible : Visibility.Collapsed;

            PlaySWDanmu.IsOn = state == Visibility.Visible;
            PlaySWDanmu.Toggled += new RoutedEventHandler((e, args) =>
            {
                var visibility = PlaySWDanmu.IsOn ? Visibility.Visible : Visibility.Collapsed;
                DanmuControl.Visibility = visibility;
                SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHOW, PlaySWDanmu.IsOn);
            });

            ////音量
            var volume = SettingHelper.GetDefaultPlayerVolume();
            SliderVolume.Value = volume;
            SliderVolume.ValueChanged += new RangeBaseValueChangedEventHandler((e, args) =>
            {
                // 手动调节只影响本次播放，不回写默认音量设置
                mediaPlayer.Volume = SliderVolume.Value;
            });


            //弹幕关键词
            LiveDanmuSettingListWords.ItemsSource = settingVM.ShieldWords;

            //弹幕大小
            //DanmuControl.DanmakuSizeZoom = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.FONT_ZOOM, 1);
            xboxSettingsDMSize.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (xboxSettingsDMSize.SelectedValue == null)
                {
                    return;
                }
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.FONT_ZOOM, (double)xboxSettingsDMSize.SelectedValue);
            });

            //弹幕速度
            //DanmuControl.DanmakuDuration = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.SPEED, 10);
            xboxSettingsDMSpeed.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (xboxSettingsDMSpeed.SelectedValue == null)
                {
                    return;
                }
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.SPEED, (int)xboxSettingsDMSpeed.SelectedValue);
            });

            //弹幕透明度
            //DanmuControl.Opacity = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.OPACITY, 1.0);
            xboxSettingsDMOpacity.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (xboxSettingsDMOpacity.SelectedValue == null)
                {
                    return;
                }
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.OPACITY, (double)xboxSettingsDMOpacity.SelectedValue);
            });


            //弹幕字重（与标准面板同步）
            xboxSettingsDMFontWeight.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (xboxSettingsDMFontWeight.SelectedIndex >= 0)
                {
                    ApplyDanmakuFontWeight(xboxSettingsDMFontWeight.SelectedIndex);
                    DanmuSettingFontWeight.SelectedIndex = xboxSettingsDMFontWeight.SelectedIndex;
                }
            });

            //弹幕样式
            var danmuStyle = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.BORDER_STYLE, 2);
            if (danmuStyle > 2)
            {
                danmuStyle = 2;
            }
            //DanmuControl.DanmakuStyle = (DanmakuBorderStyle)danmuStyle;
            xboxSettingsDMStyle.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (xboxSettingsDMStyle.SelectedIndex != -1)
                {
                    SettingHelper.SetValue<int>(SettingHelper.LiveDanmaku.BORDER_STYLE, xboxSettingsDMStyle.SelectedIndex);
                }
            });


            //弹幕显示区域
            //DanmuControl.DanmakuArea = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.AREA, 1);
            xboxSettingsDMArea.SelectionChanged += new SelectionChangedEventHandler((e, args) =>
            {
                if (xboxSettingsDMArea.SelectedValue == null)
                {
                    return;
                }
                SettingHelper.SetValue<double>(SettingHelper.LiveDanmaku.AREA, (double)xboxSettingsDMArea.SelectedValue);
            });

            //彩色弹幕
            xboxSettingsDMColorful.IsOn = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.COLOURFUL, true);
            xboxSettingsDMColorful.Toggled += new RoutedEventHandler((e, args) =>
            {
                SettingHelper.SetValue<bool>(SettingHelper.LiveDanmaku.COLOURFUL, xboxSettingsDMColorful.IsOn);
            });

        }
        private void RemoveLiveDanmuWord_Click(object sender, RoutedEventArgs e)
        {
            var word = (sender as AppBarButton).DataContext as string;
            settingVM.ShieldWords.Remove(word);
            SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHIELD_WORD, JsonConvert.SerializeObject(settingVM.ShieldWords));
        }

        private void LiveDanmuSettingTxtWord_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (string.IsNullOrEmpty(LiveDanmuSettingTxtWord.Text))
            {
                Utils.ShowMessageToast("关键字不能为空");
                return;
            }
            if (!settingVM.ShieldWords.Contains(LiveDanmuSettingTxtWord.Text))
            {
                settingVM.ShieldWords.Add(LiveDanmuSettingTxtWord.Text);
                SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHIELD_WORD, JsonConvert.SerializeObject(settingVM.ShieldWords));
            }

            LiveDanmuSettingTxtWord.Text = "";
            SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHIELD_WORD, JsonConvert.SerializeObject(settingVM.ShieldWords));
        }


        #region 手势
        int showControlsFlag = 0;
        bool pointer_in_player = false;

        // 弹幕字重四档：靠微软雅黑 UI 的不同字重字体实现，
        // 粗档再叠加控件自身的加粗开关。字体缺失时系统自动回退。
        private void ApplyDanmakuFontWeight(int level)
        {
            string[] families =
            {
                "Microsoft YaHei UI",
                "Microsoft YaHei UI Semibold",
                "Microsoft YaHei UI Bold",
                "Microsoft YaHei UI Bold",
            };
            if (level < 0 || level >= families.Length)
            {
                level = 0;
            }
            DanmuControl.DanmakuFontFamily = families[level];
            DanmuControl.DanmakuBold = level == 3;
            SettingHelper.SetValue<int>(SettingHelper.LiveDanmaku.FONT_WEIGHT, level);
        }

        private void TxtSendDanmaku_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                BtnSendDanmaku_Click(sender, e);
            }
        }

        // 斗鱼发弹幕：走网页版 WebSocket 协议（见 DouyuSendClient），
        // 右边栏输入框与全屏浮层输入框共用。失败只提示，不影响播放。
        private async Task<bool> SendDouyuDanmakuAsync(string content)
        {
            if (string.IsNullOrEmpty(content) || string.IsNullOrEmpty(_currentRoomId))
            {
                return false;
            }
            var cookie = DouyuAccount.Instance.Cookie;
            if (string.IsNullOrEmpty(cookie))
            {
                Utils.ShowMessageToast("请先登录斗鱼账号");
                return false;
            }
            AllLive.Core.Danmaku.DouyuSendClient.OnDiagnostic = msg => LogHelper.Log(msg, LogType.INFO);
            try
            {
                await _douyuSend.SendAsync(_currentRoomId, cookie, content);
                return true;
            }
            catch (Exception ex)
            {
                LogHelper.Log("[DouyuSend] 发送弹幕失败", LogType.ERROR, ex);
                Utils.ShowMessageToast("发送失败：" + ex.Message);
                return false;
            }
        }

        private async void BtnSendDanmaku_Click(object sender, RoutedEventArgs e)
        {
            BtnSendDanmaku.IsEnabled = false;
            try
            {
                if (await SendDouyuDanmakuAsync(TxtSendDanmaku.Text?.Trim()))
                {
                    TxtSendDanmaku.Text = "";
                }
            }
            finally
            {
                BtnSendDanmaku.IsEnabled = true;
            }
        }

        private void PlayBtnSendDanmaku_Click(object sender, RoutedEventArgs e)
        {
            GridFullSendDanmaku.Visibility = GridFullSendDanmaku.Visibility == Visibility.Visible
                ? Visibility.Collapsed : Visibility.Visible;
            if (GridFullSendDanmaku.Visibility == Visibility.Visible)
            {
                TxtFullSendDanmaku.Focus(FocusState.Programmatic);
            }
        }

        private void TxtFullSendDanmaku_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.Escape)
            {
                e.Handled = true;
                GridFullSendDanmaku.Visibility = Visibility.Collapsed;
            }
            else if (e.Key == Windows.System.VirtualKey.Enter)
            {
                e.Handled = true;
                BtnFullSendDanmaku_Click(sender, e);
            }
        }

        private async void BtnFullSendDanmaku_Click(object sender, RoutedEventArgs e)
        {
            BtnFullSendDanmaku.IsEnabled = false;
            try
            {
                if (await SendDouyuDanmakuAsync(TxtFullSendDanmaku.Text?.Trim()))
                {
                    TxtFullSendDanmaku.Text = "";
                    GridFullSendDanmaku.Visibility = Visibility.Collapsed;
                }
            }
            finally
            {
                BtnFullSendDanmaku.IsEnabled = true;
            }
        }

        private void Grid_Tapped(object sender, TappedRoutedEventArgs e)
        {
            // 右边栏开着时，点视频区域先收起右边栏，不切换底栏显隐
            if (!_rightPanelHidden && GridRight.Visibility == Visibility.Visible
                && ColumnRight.Width.Value > 0)
            {
                _rightPanelHidden = true;
                BottomBtnToggleRight.Label = "显示侧栏";
                ApplyRightPanelWidth();
                return;
            }
            ShowControl(control.Visibility == Visibility.Collapsed);

        }
        bool runing = false;
        private async void ShowControl(bool show)
        {
            if (runing) return;
            runing = true;
            if (show)
            {
                showControlsFlag = 0;
                control.Visibility = Visibility.Visible;

                await control.FadeInAsync(280);

            }
            else
            {
                if (pointer_in_player)
                {
                    Window.Current.CoreWindow.PointerCursor = null;
                }
                await control.FadeOutAsync(280);
                control.Visibility = Visibility.Collapsed;
            }
            runing = false;
        }
        private void Grid_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
        {
            if (isMini)
            {
                MiniWidnows(false);
                return;
            }

            if (PlayBtnFullScreen.Visibility == Visibility.Visible)
            {
                PlayBtnFullScreen_Click(sender, null);
            }
            else
            {

                PlayBtnExitFullScreen_Click(sender, null);
            }
        }
        private void Grid_PointerEntered(object sender, PointerRoutedEventArgs e)
        {
            pointer_in_player = true;
        }

        private void Grid_PointerExited(object sender, PointerRoutedEventArgs e)
        {
            pointer_in_player = false;
            Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
        }

        private void Grid_PointerMoved(object sender, PointerRoutedEventArgs e)
        {
            if (Window.Current.CoreWindow.PointerCursor == null)
            {
                Window.Current.CoreWindow.PointerCursor = new Windows.UI.Core.CoreCursor(Windows.UI.Core.CoreCursorType.Arrow, 0);
            }

        }

        bool ManipulatingBrightness = false;
        private void Grid_ManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
        {
            e.Handled = true;
            //progress.Visibility = Visibility.Visible;
            if (ManipulatingBrightness)
                HandleSlideBrightnessDelta(e.Delta.Translation.Y);
            else
                HandleSlideVolumeDelta(e.Delta.Translation.Y);
        }


        private void HandleSlideVolumeDelta(double delta)
        {
            if (delta > 0)
            {
                double dd = delta / (this.ActualHeight * 0.8);

                //slider_V.Value -= d;
                var volume = mediaPlayer.Volume - dd;
                if (volume < 0) volume = 0;
                SliderVolume.Value = volume;

            }
            else
            {
                double dd = Math.Abs(delta) / (this.ActualHeight * 0.8);
                var volume = mediaPlayer.Volume + dd;
                if (volume > 1) volume = 1;
                SliderVolume.Value = volume;
                //slider_V.Value += d;
            }
            TxtToolTip.Text = "音量:" + mediaPlayer.Volume.ToString("P");

            //Utils.ShowMessageToast("音量:" +  mediaElement.MediaPlayer.Volume.ToString("P"), 3000);
        }
        private void HandleSlideBrightnessDelta(double delta)
        {
            double dd = Math.Abs(delta) / (this.ActualHeight * 0.8);
            if (delta > 0)
            {
                Brightness = Math.Min(Brightness + dd, 1);
            }
            else
            {
                Brightness = Math.Max(Brightness - dd, 0);
            }
            TxtToolTip.Text = "亮度:" + Math.Abs(Brightness - 1).ToString("P");
        }
        private void Grid_ManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
        {
            e.Handled = true;
            TxtToolTip.Text = "";
            ToolTip.Visibility = Visibility.Visible;

            if (e.Position.X < this.ActualWidth / 2)
                ManipulatingBrightness = true;
            else
                ManipulatingBrightness = false;

        }

        double _brightness;
        double Brightness
        {
            get => _brightness;
            set
            {
                _brightness = value;
                BrightnessShield.Opacity = value;
                SettingHelper.SetValue<double>(SettingHelper.PLAYER_BRIGHTNESS, _brightness);
            }
        }

        private void Grid_ManipulationCompleted(object sender, ManipulationCompletedRoutedEventArgs e)
        {
            e.Handled = true;
            ToolTip.Visibility = Visibility.Collapsed;
        }
        #endregion
        #region 窗口操作
        private void PlayBtnFullScreen_Click(object sender, RoutedEventArgs e)
        {
            SetFullScreen(true);
        }

        private void PlayBtnExitFullScreen_Click(object sender, RoutedEventArgs e)
        {
            SetFullScreen(false);
        }

        private void BottomBtnToggleRight_Click(object sender, RoutedEventArgs e)
        {
            _rightPanelHidden = !_rightPanelHidden;
            BottomBtnToggleRight.Label = _rightPanelHidden ? "显示侧栏" : "隐藏侧栏";
            ApplyRightPanelWidth();
        }

        private void ApplyRightPanelWidth()
        {
            if (_rightPanelHidden)
            {
                ColumnRight.Width = new GridLength(0, GridUnitType.Pixel);
                ColumnRight.MinWidth = 0;
                GridRight.Visibility = Visibility.Collapsed;
            }
            else
            {
                var width = Math.Max(320, SettingHelper.GetValue<double>(SettingHelper.RIGHT_DETAIL_WIDTH, 320));
                ColumnRight.Width = new GridLength(width, GridUnitType.Pixel);
                ColumnRight.MinWidth = 320;
                GridRight.Visibility = Visibility.Visible;
            }
        }

        // 醒目留言空状态文案按平台区分（可见性由 XAML 按消息数绑定控制）：
        // B 站为醒目留言，斗鱼为高能/超级弹幕，其他平台暂不支持。
        private void UpdateSuperChatEmptyText(string siteName)
        {
            TxtSuperChatEmpty.Text =
                siteName == "斗鱼直播" ? "暂无高能弹幕（有人发送高能/超级弹幕时将显示在这里）" :
                siteName == "哔哩哔哩直播" ? "暂无醒目留言" :
                "暂无醒目留言（该功能暂不支持当前平台）";
        }

        // 关注列表开关（底部栏与播放器工具栏共用，全屏/铺满时底部栏隐藏、工具栏仍可用）：
        // 侧栏已展开且停在关注 tab 时再点 = 收起侧栏；否则展开侧栏并跳到关注 tab。
        // 全屏/铺满下展开只是恢复右侧栏宽度挤压视频，不退出全屏；收起同理。
        // 小窗下两个按钮都不可见，退出小窗后 ApplyRightPanelWidth 恢复原状态。
        private void BottomBtnFollow_Click(object sender, RoutedEventArgs e)
        {
            bool panelVisible = GridRight.Visibility == Visibility.Visible
                && ColumnRight.Width.Value > 0;
            if (panelVisible && RightPivot.SelectedIndex == FOLLOW_TAB_INDEX)
            {
                _rightPanelHidden = true;
                BottomBtnToggleRight.Label = "显示侧栏";
                ApplyRightPanelWidth();
                return;
            }
            _rightPanelHidden = false;
            BottomBtnToggleRight.Label = "隐藏侧栏";
            ApplyRightPanelWidth();
            if (RightPivot.SelectedIndex == FOLLOW_TAB_INDEX)
            {
                // 已在关注 tab（只是侧栏被收起过），SelectionChanged 不会触发，手动刷新
                RefreshFollowList();
            }
            else
            {
                // 切到关注 tab，SelectionChanged 里自动刷新直播状态
                RightPivot.SelectedIndex = FOLLOW_TAB_INDEX;
            }
        }

        private void RightPivot_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            // 每次打开关注 tab 都刷新，保证直播状态是新的
            if (RightPivot.SelectedIndex == FOLLOW_TAB_INDEX)
            {
                RefreshFollowList();
            }
        }

        private void BtnFollowRefresh_Click(object sender, RoutedEventArgs e)
        {
            RefreshFollowList();
        }

        // 加载关注列表并批量刷新直播状态（复用 FavoriteVM 的查询方式）：
        // 先把列表显示出来再查状态；并发限流避免 50 个请求同时打出去卡 UI；
        // 单条失败只标“状态未知”，不影响整表；结果回 UI 线程赋值并按在播优先排序。
        private async void RefreshFollowList()
        {
            if (_followLoading || _switchingRoom || liveRoomVM.Loading)
            {
                return;
            }
            _followLoading = true;
            int seq = ++_followRefreshSeq;
            FollowLoadingRing.IsActive = true;
            FollowLoadingRing.Visibility = Visibility.Visible;
            BtnFollowRefresh.IsEnabled = false;
            try
            {
                var list = await DatabaseHelper.GetFavorites();
                foreach (var item in list)
                {
                    item.IsCurrentRoom = item.SiteName == liveRoomVM.SiteName
                        && item.RoomID == liveRoomVM.RoomID;
                }
                FollowList.ItemsSource = new ObservableCollection<FavoriteItem>(list);
                FollowEmptyText.Visibility = list.Count == 0
                    ? Visibility.Visible : Visibility.Collapsed;
                if (list.Count == 0)
                {
                    return;
                }

                using (var semaphore = new SemaphoreSlim(10))
                {
                    var tasks = list.Select(async item =>
                    {
                        await semaphore.WaitAsync();
                        try
                        {
                            var site = MainVM.Sites.FirstOrDefault(x => x.Name == item.SiteName);
                            if (site == null)
                            {
                                return Tuple.Create(item, LiveStatusType.Offline, true);
                            }
                            var status = await site.LiveSite.GetLiveStatus(item.RoomID);
                            return Tuple.Create(item, status, false);
                        }
                        catch (Exception ex)
                        {
                            LogHelper.Log($"[LiveRoomPage.Follow] {item.SiteName}-{item.RoomID} 状态查询失败", LogType.ERROR, ex);
                            return Tuple.Create(item, LiveStatusType.Offline, true);
                        }
                        finally
                        {
                            semaphore.Release();
                        }
                    }).ToArray();
                    var results = await Task.WhenAll(tasks);
                    if (seq != _followRefreshSeq)
                    {
                        return;
                    }
                    // GetLiveStatus 的 continuation 可能在线程池，赋值与排序必须回 UI 线程
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                    {
                        foreach (var result in results)
                        {
                            result.Item1.LiveStatus = result.Item2;
                            result.Item1.IsStatusUnknown = result.Item3;
                        }
                        var sorted = list
                            .OrderByDescending(x => x.LiveStatus == LiveStatusType.Live)
                            .ThenByDescending(x => x.LiveStatus == LiveStatusType.Replay)
                            .ToList();
                        FollowList.ItemsSource = new ObservableCollection<FavoriteItem>(sorted);
                    });
                }
            }
            catch (Exception ex)
            {
                LogHelper.Log("[LiveRoomPage.Follow] 加载关注列表失败", LogType.ERROR, ex);
            }
            finally
            {
                _followLoading = false;
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    FollowLoadingRing.IsActive = false;
                    FollowLoadingRing.Visibility = Visibility.Collapsed;
                    BtnFollowRefresh.IsEnabled = true;
                });
            }
        }

        // 点击关注项在当前页切换房间（不新开页面、不堆返回栈）：
        // 停旧播放器/弹幕的方式与底部“刷新”一致，再以新房间参数重新 LoadData。
        private async void FollowList_ItemClick(object sender, ItemClickEventArgs e)
        {
            var item = e.ClickedItem as FavoriteItem;
            if (item == null)
            {
                return;
            }
            if (item.IsCurrentRoom)
            {
                // 已在当前房间，不重复加载，只切回互动 tab
                RightPivot.SelectedIndex = 0;
                return;
            }
            if (liveRoomVM.Loading || _switchingRoom)
            {
                return;
            }
            var siteInfo = MainVM.Sites.FirstOrDefault(x => x.Name == item.SiteName);
            if (siteInfo == null)
            {
                Utils.ShowMessageToast("无法找到该关注的平台");
                return;
            }

            _switchingRoom = true;
            _playerSeq++;
            PlayerLoading.Visibility = Visibility.Visible;
            PlayerLoadText.Text = "切换直播间中";
            try
            {
                if (mediaPlayer != null)
                {
                    mediaPlayer.Pause();
                    mediaPlayer.Source = null;
                }
                if (interopMSS != null)
                {
                    var oldSource = interopMSS;
                    interopMSS = null;
                    _ = Task.Run(() => { try { oldSource.Dispose(); } catch { } });
                }
                _bufferingStartedAt = null;
                _playRetryCount = 0;
                // 必须等旧房间停完再加载新房间。此前 Stop() 是 async void 未等待，
                // 旧停止流程会在后台把新房间的弹幕对象置空，并与新加载竞态卡转圈。
                await liveRoomVM.StopAsync();
                // StopAsync 只清聊天消息，醒目留言与弹幕浮层需单独清，避免串到新房间
                liveRoomVM.SuperChatMessages.Clear();
                DanmuControl.ClearAll();

                pageArgs = new PageArgs()
                {
                    Site = siteInfo.LiveSite,
                    Data = new LiveRoomItem()
                    {
                        RoomID = item.RoomID,
                        UserName = item.UserName,
                    }
                };
                liveRoomVM.SiteLogo = siteInfo.Logo;
                liveRoomVM.SiteName = siteInfo.Name;
                UpdateSuperChatEmptyText(siteInfo.Name);
                RightPivot.SelectedIndex = 0;
                _currentRoomId = item.RoomID;
                GridSendDanmaku.Visibility = siteInfo.Name == "斗鱼直播" ? Visibility.Visible : Visibility.Collapsed;
                liveRoomVM.LoadData(siteInfo.LiveSite, item.RoomID);
            }
            finally
            {
                _switchingRoom = false;
            }
        }

        private void PlayBtnExitFullWindow_Click(object sender, RoutedEventArgs e)
        {
            SetFullWindow(false);
        }

        private void PlayBtnFullWindow_Click(object sender, RoutedEventArgs e)
        {
            SetFullWindow(true);
        }

        private void PlayBtnMinWindow_Click(object sender, RoutedEventArgs e)
        {
            MiniWidnows(true);
        }
        private void SetFullWindow(bool e)
        {

            if (e)
            {
                PlayBtnFullWindow.Visibility = Visibility.Collapsed;
                PlayBtnExitFullWindow.Visibility = Visibility.Visible;
                ColumnRight.Width = new GridLength(0, GridUnitType.Pixel);
                ColumnRight.MinWidth = 0;
                BottomInfo.Height = new GridLength(0, GridUnitType.Pixel);
            }
            else
            {
                PlayBtnFullWindow.Visibility = Visibility.Visible;
                PlayBtnExitFullWindow.Visibility = Visibility.Collapsed;
                ApplyRightPanelWidth();
                BottomInfo.Height = GridLength.Auto;
            }
        }
        private void SetFullScreen(bool e)
        {
            ApplicationView view = ApplicationView.GetForCurrentView();
            HideTitleBar(e);
            if (e)
            {

                PlayBtnFullScreen.Visibility = Visibility.Collapsed;
                PlayBtnExitFullScreen.Visibility = Visibility.Visible;

                ColumnRight.Width = new GridLength(0, GridUnitType.Pixel);
                ColumnRight.MinWidth = 0;

                BottomInfo.Height = new GridLength(0, GridUnitType.Pixel);
                //全屏
                if (!view.IsFullScreenMode)
                {
                    view.TryEnterFullScreenMode();
                }
            }
            else
            {
                PlayBtnFullScreen.Visibility = Visibility.Visible;
                PlayBtnExitFullScreen.Visibility = Visibility.Collapsed;
                ApplyRightPanelWidth();
                BottomInfo.Height = GridLength.Auto;
                //退出全屏
                if (view.IsFullScreenMode)
                {
                    view.ExitFullScreenMode();
                }
            }
        }
        private async void MiniWidnows(bool mini)
        {
            HideTitleBar(mini);
            isMini = mini;
            ApplicationView view = ApplicationView.GetForCurrentView();
            if (mini)
            {
                SetFullWindow(true);
                if (Utils.IsXbox && SettingHelper.GetValue<int>(SettingHelper.XBOX_MODE, 0) == 0)
                {
                    XBoxControl.Visibility = Visibility.Collapsed;
                }
                else
                {
                    StandardControl.Visibility = Visibility.Collapsed;
                }

                MiniControl.Visibility = Visibility.Visible;

                if (ApplicationView.GetForCurrentView().IsViewModeSupported(ApplicationViewMode.CompactOverlay))
                {
                    await ApplicationView.GetForCurrentView().TryEnterViewModeAsync(ApplicationViewMode.CompactOverlay);
                    DanmuControl.DanmakuSizeZoom = 0.5;
                    DanmuControl.DanmakuDuration = 6;
                    DanmuControl.ClearAll();
                }
            }
            else
            {
                SetFullWindow(false);
                if (Utils.IsXbox && SettingHelper.GetValue<int>(SettingHelper.XBOX_MODE, 0) == 0)
                {
                    XBoxControl.Visibility = Visibility.Visible;
                }
                else
                {
                    StandardControl.Visibility = Visibility.Visible;
                }

                MiniControl.Visibility = Visibility.Collapsed;
                await ApplicationView.GetForCurrentView().TryEnterViewModeAsync(ApplicationViewMode.Default);
                DanmuControl.DanmakuSizeZoom = SettingHelper.GetValue<double>(SettingHelper.LiveDanmaku.FONT_ZOOM, 1);
                DanmuControl.DanmakuDuration = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.SPEED, 10);
                DanmuControl.ClearAll();
                DanmuControl.Visibility = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.SHOW, true) ? Visibility.Visible : Visibility.Collapsed;
            }

        }
        private void BottomBtnExitMiniWindows_Click(object sender, RoutedEventArgs e)
        {
            MiniWidnows(false);
        }

        private async void PlayTopBtnScreenshot_Click(object sender, RoutedEventArgs e)
        {
            await CaptureVideo();
        }

        private void PlayBtnPlay_Click(object sender, RoutedEventArgs e)
        {
            mediaPlayer.Play();
        }

        private void PlayBtnPause_Click(object sender, RoutedEventArgs e)
        {
            mediaPlayer.Pause();
        }


        #endregion

        private void BottomBtnShare_Click(object sender, RoutedEventArgs e)
        {
            if (liveRoomVM.detail == null)
            {
                return;
            }
            Utils.SetClipboard(liveRoomVM.detail.Url);
            Utils.ShowMessageToast("已复制链接到剪切板");
        }

        private async void BottomBtnOpenBrowser_Click(object sender, RoutedEventArgs e)
        {
            if (liveRoomVM.detail == null)
            {
                return;
            }
            await Windows.System.Launcher.LaunchUriAsync(new Uri(liveRoomVM.detail.Url));
        }

        private void BottomBtnPlayUrl_Click(object sender, RoutedEventArgs e)
        {
            if (liveRoomVM.CurrentLine == null)
            {
                return;
            }
            Utils.SetClipboard(liveRoomVM.CurrentLine.Url);
            Utils.ShowMessageToast("已复制链接到剪切板");
        }

        private async void BottomBtnRefresh_Click(object sender, RoutedEventArgs e)
        {
            if (liveRoomVM.Loading || _switchingRoom) return;
            _switchingRoom = true;
            _playerSeq++;
            PlayerLoading.Visibility = Visibility.Visible;
            PlayerLoadText.Text = "刷新中";
            try
            {
                if (mediaPlayer != null)
                {
                    mediaPlayer.Pause();
                    mediaPlayer.Source = null;
                }
                if (interopMSS != null)
                {
                    var oldSource = interopMSS;
                    interopMSS = null;
                    _ = Task.Run(() => { try { oldSource.Dispose(); } catch { } });
                }

                await liveRoomVM.StopAsync();
                liveRoomVM.LoadData(pageArgs.Site, liveRoomVM.RoomID);
            }
            finally
            {
                _switchingRoom = false;
            }
        }

        private void XboxSuperChat_ItemClick(object sender, ItemClickEventArgs e)
        {
            var item = e.ClickedItem as SuperChatItem;
            if (item == null)
            {
                return;
            }

            ContentDialog dialog = new ContentDialog
            {
                Title = item.UserName,
                Content = new TextBlock
                {
                    Text = item.Message,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = 20
                },
                IsPrimaryButtonEnabled = true,
                IsSecondaryButtonEnabled = false,
                PrimaryButtonText = "确定"
            };
            _ = dialog.ShowAsync();
        }
    }
}
