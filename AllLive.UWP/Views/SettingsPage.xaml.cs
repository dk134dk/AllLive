using AllLive.UWP.Helper;
using AllLive.UWP.ViewModels;
using Microsoft.Toolkit.Uwp.Helpers;
using Microsoft.UI.Xaml.Controls;
using Newtonsoft.Json;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Foundation;
using Windows.Foundation.Collections;
using Windows.System;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Controls.Primitives;
using Windows.UI.Xaml.Data;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Navigation;

// https://go.microsoft.com/fwlink/?LinkId=234238 上介绍了“空白页”项模板

namespace AllLive.UWP.Views
{
    /// <summary>
    /// 可用于自身或导航至 Frame 内部的空白页。
    /// </summary>
    public sealed partial class SettingsPage : Page
    {
        readonly SettingVM settingVM;
        public SettingsPage()
        {
            settingVM = new SettingVM();
            this.InitializeComponent();
            if (Utils.IsXbox)
            {
                SettingsPaneDiaplsyMode.Visibility = Visibility.Collapsed;
                SettingsMouseClosePage.Visibility = Visibility.Collapsed;
                SettingsFontSize.Visibility = Visibility.Collapsed;
                SettingsAutoClean.Visibility = Visibility.Collapsed;
                SettingsXboxMode.Visibility = Visibility.Visible;
                SettingsNewWindow.Visibility = Visibility.Collapsed;
            }
            BiliAccount.Instance.OnAccountChanged += BiliAccount_OnAccountChanged;
            DouyuAccount.Instance.OnAccountChanged += DouyuAccount_OnAccountChanged;
            LoadUI();
            
            // 页面卸载时取消事件订阅
            this.Unloaded += SettingsPage_Unloaded;
        }

        private void SettingsPage_Unloaded(object sender, RoutedEventArgs e)
        {
            BiliAccount.Instance.OnAccountChanged -= BiliAccount_OnAccountChanged;
            DouyuAccount.Instance.OnAccountChanged -= DouyuAccount_OnAccountChanged;
            this.Unloaded -= SettingsPage_Unloaded;
        }

        private void BiliAccount_OnAccountChanged(object sender, EventArgs e)
        {
            if (BiliAccount.Instance.Logined)
            {
                txtBili.Text = $"已登录：{BiliAccount.Instance.UserName}";
                BtnLoginBili.Visibility = Visibility.Collapsed;
                BtnLogoutBili.Visibility = Visibility.Visible;
            }
            else
            {
                txtBili.Text = "登录可享受高清直播";
                BtnLoginBili.Visibility = Visibility.Visible;
                BtnLogoutBili.Visibility = Visibility.Collapsed;
            }
        }

        private void DouyuAccount_OnAccountChanged(object sender, EventArgs e)
        {
            var ignored = Dispatcher.RunAsync(Windows.UI.Core.CoreDispatcherPriority.Normal, RefreshDouyuLoginUI);
        }

        private void RefreshDouyuLoginUI()
        {
            if (DouyuAccount.Instance.Logined)
            {
                var expiry = DouyuAccount.Instance.CookieExpiryLocal;
                txtDouyu.Text = expiry.HasValue
                    ? "已登录（播放 Cookie 至 " + expiry.Value.ToString("MM-dd HH:mm") + "，到期自动续期）"
                    : "已登录";
                BtnLoginDouyu.Visibility = Visibility.Collapsed;
                BtnLogoutDouyu.Visibility = Visibility.Visible;
            }
            else
            {
                txtDouyu.Text = "扫码登录后可观看原画高画质且不断流";
                BtnLoginDouyu.Visibility = Visibility.Visible;
                BtnLogoutDouyu.Visibility = Visibility.Collapsed;
            }
        }

        private void LoadUI()
        {
            //主题
            cbTheme.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.THEME, 0);
            cbTheme.Loaded += new RoutedEventHandler((sender, e) =>
            {
                cbTheme.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.THEME, cbTheme.SelectedIndex);
                    Frame rootFrame = Window.Current.Content as Frame;
                    switch (cbTheme.SelectedIndex)
                    {
                        case 1:
                            rootFrame.RequestedTheme = ElementTheme.Light;
                            break;
                        case 2:
                            rootFrame.RequestedTheme = ElementTheme.Dark;
                            break;
                        default:
                            rootFrame.RequestedTheme = ElementTheme.Default;
                            break;
                    }
                    App.SetTitleBar();
                });
            });

            // xbox操作模式
            cbXboxMode.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.XBOX_MODE, 0);
            cbXboxMode.Loaded += new RoutedEventHandler((sender, e) =>
            {
                cbXboxMode.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.XBOX_MODE, cbXboxMode.SelectedIndex);
                    Utils.ShowMessageToast("重启应用生效");
                });
            });

            //导航栏显示模式
            cbPaneDisplayMode.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.PANE_DISPLAY_MODE, 0);
            cbPaneDisplayMode.Loaded += new RoutedEventHandler((sender, e) =>
            {
                cbPaneDisplayMode.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.PANE_DISPLAY_MODE, cbPaneDisplayMode.SelectedIndex);
                    MessageCenter.UpdatePanelDisplayMode();
                });
            });

            //启动时默认显示
            cbStartPage.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.START_PAGE, 0);
            cbStartPage.Loaded += new RoutedEventHandler((sender, e) =>
            {
                cbStartPage.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.START_PAGE, cbStartPage.SelectedIndex);
                });
            });

            //平台顺序（推荐/分类/搜索页共用，即时生效）
            RefreshSiteOrderPanel();
            //导航顺序（左边栏/上边栏共用，即时生效）
            RefreshNavOrderPanel();

            //鼠标侧键返回
            swMouseClosePage.IsOn = SettingHelper.GetValue<bool>(SettingHelper.MOUSE_BACK, true);
            swMouseClosePage.Loaded += new RoutedEventHandler((sender, e) =>
            {
                swMouseClosePage.Toggled += new RoutedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.MOUSE_BACK, swMouseClosePage.IsOn);
                });
            });
            //视频解码
            cbDecoder.SelectedIndex = SettingHelper.GetValue<int>(SettingHelper.VIDEO_DECODER, 0);
            cbDecoder.Loaded += new RoutedEventHandler((sender, e) =>
            {
                cbDecoder.SelectionChanged += new SelectionChangedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.VIDEO_DECODER, cbDecoder.SelectedIndex);
                });
            });

            //默认音量（0~100%）：未设置时显示旧版上次音量记忆的生效值
            sliderDefaultVolume.Value = Math.Round(SettingHelper.GetDefaultPlayerVolume() * 100);
            txtDefaultVolume.Text = ((int)sliderDefaultVolume.Value) + "%";
            sliderDefaultVolume.Loaded += new RoutedEventHandler((sender, e) =>
            {
                sliderDefaultVolume.ValueChanged += new RangeBaseValueChangedEventHandler((obj, args) =>
                {
                    txtDefaultVolume.Text = ((int)Math.Round(args.NewValue)) + "%";
                    SettingHelper.SetValue<double>(
                        SettingHelper.DEFAULT_PLAYER_VOLUME,
                        Math.Round(args.NewValue) / 100.0);
                });
            });

            numFontsize.Value = SettingHelper.GetValue<double>(SettingHelper.MESSAGE_FONTSIZE, 14.0);
            numFontsize.Loaded += new RoutedEventHandler((sender, e) =>
            {
                numFontsize.ValueChanged += new TypedEventHandler<NumberBox, NumberBoxValueChangedEventArgs>((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.MESSAGE_FONTSIZE, args.NewValue);
                });
            });

            //新窗口打开
            swNewWindow.IsOn = SettingHelper.GetValue<bool>(SettingHelper.NEW_WINDOW_LIVEROOM, false);
            swNewWindow.Loaded += new RoutedEventHandler((sender, e) =>
            {
                swNewWindow.Toggled += new RoutedEventHandler((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.NEW_WINDOW_LIVEROOM, swNewWindow.IsOn);
                });
            });
            //弹幕开关
            var state = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.SHOW, true);
            DanmuSettingState.IsOn = state;
            DanmuSettingState.Toggled += new RoutedEventHandler((e, args) =>
            {
                SettingHelper.SetValue(SettingHelper.LiveDanmaku.SHOW, DanmuSettingState.IsOn);
            });

            // 保留醒目留言
            var keepSC = SettingHelper.GetValue<bool>(SettingHelper.LiveDanmaku.KEEP_SUPER_CHAT, true);
            SettingKeepSC.IsOn = keepSC;
            SettingKeepSC.Toggled += new RoutedEventHandler((e, args) =>
            {
                SettingHelper.SetValue(SettingHelper.LiveDanmaku.KEEP_SUPER_CHAT, SettingKeepSC.IsOn);
            });

            //弹幕清理
            numCleanCount.Value = SettingHelper.GetValue<int>(SettingHelper.LiveDanmaku.DANMU_CLEAN_COUNT, 200);
            numCleanCount.Loaded += new RoutedEventHandler((sender, e) =>
            {
                numCleanCount.ValueChanged += new TypedEventHandler<NumberBox, NumberBoxValueChangedEventArgs>((obj, args) =>
                {
                    SettingHelper.SetValue(SettingHelper.LiveDanmaku.DANMU_CLEAN_COUNT, Convert.ToInt32(args.NewValue));
                });
            });
            //弹幕关键词
            LiveDanmuSettingListWords.ItemsSource = settingVM.ShieldWords;


            if(BiliAccount.Instance.Logined)
            {
                txtBili.Text = $"已登录：{BiliAccount.Instance.UserName}";
                BtnLoginBili.Visibility = Visibility.Collapsed;
                BtnLogoutBili.Visibility = Visibility.Visible;
            }

            if (DouyinAccount.Instance.Logined)
            {
                txtDouyin.Text = "已登录";
                BtnLoginDouyin.Visibility = Visibility.Collapsed;
                BtnLogoutDouyin.Visibility = Visibility.Visible;
            }

            RefreshDouyuLoginUI();

        }
        private void RefreshSiteOrderPanel()
        {
            SiteOrderPanel.Children.Clear();
            var ordered = MainVM.OrderedSites();
            for (int i = 0; i < ordered.Count; i++)
            {
                var site = ordered[i];
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var left = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                left.Children.Add(new Image
                {
                    Width = 20,
                    Height = 20,
                    Margin = new Thickness(0, 0, 8, 0),
                    Source = new Windows.UI.Xaml.Media.Imaging.BitmapImage(new Uri(site.Logo))
                });
                left.Children.Add(new TextBlock { Text = site.Name, VerticalAlignment = VerticalAlignment.Center });
                row.Children.Add(left);
                var btnUp = new Button { Content = "上移", Margin = new Thickness(4, 0, 0, 0), IsEnabled = i > 0, Tag = i };
                btnUp.Click += SiteOrderMove_Click;
                Grid.SetColumn(btnUp, 1);
                row.Children.Add(btnUp);
                var btnDown = new Button { Content = "下移", Margin = new Thickness(4, 0, 0, 0), IsEnabled = i < ordered.Count - 1, Tag = i };
                btnDown.Click += SiteOrderMove_Click;
                Grid.SetColumn(btnDown, 2);
                row.Children.Add(btnDown);
                SiteOrderPanel.Children.Add(row);
            }
        }

        private void SiteOrderMove_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null || !(btn.Tag is int)) return;
            var index = (int)btn.Tag;
            var delta = btn.Content.ToString() == "上移" ? -1 : 1;
            var ordered = MainVM.OrderedSites();
            var target = index + delta;
            if (target < 0 || target >= ordered.Count) return;
            var tmp = ordered[index];
            ordered[index] = ordered[target];
            ordered[target] = tmp;
            MainVM.SaveSiteOrder(ordered);
            RefreshSiteOrderPanel();
        }

        private void RefreshNavOrderPanel()
        {
            NavOrderPanel.Children.Clear();
            var ordered = MainVM.OrderedNavTags();
            for (int i = 0; i < ordered.Count; i++)
            {
                var name = MainVM.NavItems.First(n => n.Item1 == ordered[i]).Item2;
                var row = new Grid { Margin = new Thickness(0, 2, 0, 2) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock { Text = name, VerticalAlignment = VerticalAlignment.Center });
                var btnUp = new Button { Content = "上移", Margin = new Thickness(4, 0, 0, 0), IsEnabled = i > 0, Tag = i };
                btnUp.Click += NavOrderMove_Click;
                Grid.SetColumn(btnUp, 1);
                row.Children.Add(btnUp);
                var btnDown = new Button { Content = "下移", Margin = new Thickness(4, 0, 0, 0), IsEnabled = i < ordered.Count - 1, Tag = i };
                btnDown.Click += NavOrderMove_Click;
                Grid.SetColumn(btnDown, 2);
                row.Children.Add(btnDown);
                NavOrderPanel.Children.Add(row);
            }
        }

        private void NavOrderMove_Click(object sender, RoutedEventArgs e)
        {
            var btn = sender as Button;
            if (btn == null || !(btn.Tag is int)) return;
            var index = (int)btn.Tag;
            var delta = btn.Content.ToString() == "上移" ? -1 : 1;
            var ordered = MainVM.OrderedNavTags();
            var target = index + delta;
            if (target < 0 || target >= ordered.Count) return;
            var tmp = ordered[index];
            ordered[index] = ordered[target];
            ordered[target] = tmp;
            MainVM.SaveNavOrder(ordered);
            RefreshNavOrderPanel();
            MessageCenter.UpdateNavOrder();
        }

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            var v = SystemInformation.Instance.ApplicationVersion;
            version.Text = $"{v.Major}.{v.Minor}.{v.Build}.{v.Revision}";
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

        private async void BtnGithub_Click(object sender, RoutedEventArgs e)
        {
            await Launcher.LaunchUriAsync(new Uri("https://github.com/xiaoyaocz/AllLive"));
        }

        private async void BtnLog_Click(object sender, RoutedEventArgs e)
        {
            Windows.Storage.StorageFolder storageFolder = Windows.Storage.ApplicationData.Current.LocalFolder;
            var logFolder = await storageFolder.CreateFolderAsync("log", Windows.Storage.CreationCollisionOption.OpenIfExists);
            await Launcher.LaunchFolderAsync(logFolder);
        }

        private async void BtnLoginBili_Click(object sender, RoutedEventArgs e)
        {
            if (BiliAccount.Instance.Logined)
            {
                Utils.ShowMessageToast("已登录");
                return;
            }
            var result= await MessageCenter.BiliBiliLogin();
            if (result)
            {
                txtBili.Text = $"已登录：{BiliAccount.Instance.UserName}";
                BtnLoginBili.Visibility = Visibility.Collapsed;
                BtnLogoutBili.Visibility = Visibility.Visible;
            }
        }

        private void BtnLogoutBili_Click(object sender, RoutedEventArgs e)
        {
            BiliAccount.Instance.Logout();
            txtBili.Text = "登录可享受高清直播";
            BtnLoginBili.Visibility = Visibility.Visible;
            BtnLogoutBili.Visibility = Visibility.Collapsed;

        }

        private async void BtnLoginDouyin_Click(object sender, RoutedEventArgs e)
        {
            if (DouyinAccount.Instance.Logined)
            {
                Utils.ShowMessageToast("已登录");
                return;
            }
            var dialog = new AllLive.UWP.Controls.DouyinLoginDialog();
            await dialog.ShowAsync();
            if (dialog.LoginSuccess)
            {
                txtDouyin.Text = "已登录";
                BtnLoginDouyin.Visibility = Visibility.Collapsed;
                BtnLogoutDouyin.Visibility = Visibility.Visible;
            }
        }

        private void BtnLogoutDouyin_Click(object sender, RoutedEventArgs e)
        {
            DouyinAccount.Instance.Logout();
            txtDouyin.Text = "登录后可搜索直播间";
            BtnLoginDouyin.Visibility = Visibility.Visible;
            BtnLogoutDouyin.Visibility = Visibility.Collapsed;
        }

        private async void BtnLoginDouyu_Click(object sender, RoutedEventArgs e)
        {
            if (DouyuAccount.Instance.Logined)
            {
                Utils.ShowMessageToast("已登录");
                return;
            }
            var dialog = new AllLive.UWP.Controls.DouyuLoginDialog();
            var loginOk = await dialog.ShowAsync();
            if (loginOk)
            {
                RefreshDouyuLoginUI();
            }
        }

        private void BtnLogoutDouyu_Click(object sender, RoutedEventArgs e)
        {
            DouyuAccount.Instance.Logout();
            RefreshDouyuLoginUI();
        }
    }
}
