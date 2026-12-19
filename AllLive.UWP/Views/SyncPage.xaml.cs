using AllLive.UWP.Helper;
using AllLive.UWP.ViewModels;
using System;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Navigation;

namespace AllLive.UWP.Views
{
    /// <summary>
    /// 数据同步页：WebDAV、局域网（与手机端 Simple Live 互通）与原有房间同步。
    /// 局域网服务只在本页开启时监听，离开页面自动关闭。
    /// </summary>
    public sealed partial class SyncPage : Page
    {
        private readonly SyncVM syncVM;
        private readonly WebDavSyncService webDavService = new WebDavSyncService();
        private readonly LanSyncService lanService = new LanSyncService();
        private readonly ObservableCollection<LanSyncDevice> lanDevices =
            new ObservableCollection<LanSyncDevice>();

        private bool webDavConfigLoaded;
        private bool webDavBusy;
        private bool lanBusy;
        private bool suppressLanToggle;

        public SyncPage()
        {
            InitializeComponent();
            NavigationCacheMode = NavigationCacheMode.Enabled;
            syncVM = new SyncVM();
            syncVM.Dispatcher = Dispatcher;
            listLanDevices.ItemsSource = lanDevices;
            lanService.DevicesChanged += LanService_DevicesChanged;
            lanService.StatusChanged += LanService_StatusChanged;
            lanService.ConfirmAccountAsync = ConfirmReceiveLanAccountAsync;
        }

        protected override async void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            UpdateWebDavLastSync();
            if (!webDavConfigLoaded)
            {
                try
                {
                    await webDavService.LoadConfigAsync();
                    txtWebDavUrl.Text = webDavService.Url;
                    txtWebDavUser.Text = webDavService.User;
                    UpdateWebDavPasswordPlaceholder();
                    webDavConfigLoaded = true;
                    if (webDavService.IsConfigured)
                    {
                        txtWebDavStatus.Text = "已加载保存的 WebDAV 配置";
                    }
                }
                catch (Exception ex)
                {
                    LogHelper.Log("加载 WebDAV 配置失败", LogType.ERROR, ex);
                    txtWebDavStatus.Text = "加载 WebDAV 配置失败：" + ex.Message;
                }
            }
            suppressLanToggle = true;
            toggleLanSync.IsOn = lanService.IsRunning;
            suppressLanToggle = false;
        }

        protected override void OnNavigatedFrom(NavigationEventArgs e)
        {
            // 局域网协议无鉴权，只允许在本页开启时监听
            if (lanService.IsRunning)
            {
                lanService.Stop();
            }
            suppressLanToggle = true;
            toggleLanSync.IsOn = false;
            suppressLanToggle = false;
            base.OnNavigatedFrom(e);
        }

        #region WebDAV

        private void UpdateWebDavPasswordPlaceholder()
        {
            pwdWebDavPassword.PlaceholderText = webDavService.HasPassword
                ? "已保存密码，留空不修改"
                : "WebDAV 密码";
        }

        private void UpdateWebDavLastSync()
        {
            var upload = SettingHelper.GetValue<long>(SettingHelper.WEBDAV_LAST_UPLOAD, 0L);
            var download = SettingHelper.GetValue<long>(SettingHelper.WEBDAV_LAST_DOWNLOAD, 0L);
            txtWebDavLastSync.Text = "最近上传：" + FormatSyncTime(upload)
                + "    最近下载：" + FormatSyncTime(download);
        }

        private static string FormatSyncTime(long epochMilliseconds)
        {
            if (epochMilliseconds <= 0) return "无";
            return DateTimeOffset.FromUnixTimeMilliseconds(epochMilliseconds)
                .ToLocalTime()
                .ToString("yyyy-MM-dd HH:mm:ss");
        }

        private async Task SaveWebDavConfigFromUiAsync()
        {
            var url = (txtWebDavUrl.Text ?? string.Empty).Trim().TrimEnd('/');
            if (string.IsNullOrEmpty(url))
            {
                throw new InvalidOperationException("请填写 WebDAV 地址");
            }
            Uri uri;
            if (!Uri.TryCreate(url, UriKind.Absolute, out uri)
                || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            {
                throw new InvalidOperationException("WebDAV 地址格式不正确，请填写 http:// 或 https:// 开头的完整地址");
            }
            txtWebDavUrl.Text = url;
            await webDavService.SaveConfigAsync(url, txtWebDavUser.Text, pwdWebDavPassword.Password);
            pwdWebDavPassword.Password = string.Empty;
            webDavConfigLoaded = true;
            UpdateWebDavPasswordPlaceholder();
        }

        private WebDavSyncOptions BuildWebDavOptions()
        {
            return new WebDavSyncOptions
            {
                Follows = chkWebDavFollows.IsChecked == true,
                Histories = chkWebDavHistories.IsChecked == true,
                ShieldWords = chkWebDavShieldWords.IsChecked == true,
                IncludeAccounts = chkWebDavAccounts.IsChecked == true,
                OverwriteOnDownload = chkWebDavOverwrite.IsChecked == true
            };
        }

        private void SetWebDavBusy(bool busy)
        {
            webDavBusy = busy;
            progressWebDav.IsActive = busy;
            progressWebDav.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            btnWebDavSave.IsEnabled = !busy;
            btnWebDavTest.IsEnabled = !busy;
            btnWebDavUpload.IsEnabled = !busy;
            btnWebDavDownload.IsEnabled = !busy;
            btnWebDavClear.IsEnabled = !busy;
        }

        private async Task RunWebDavAsync(string busyText, Func<Task<string>> action)
        {
            if (webDavBusy) return;
            SetWebDavBusy(true);
            txtWebDavStatus.Text = busyText;
            try
            {
                await SaveWebDavConfigFromUiAsync();
                var result = await action();
                txtWebDavStatus.Text = result;
                Utils.ShowMessageToast(result);
            }
            catch (Exception ex)
            {
                LogHelper.Log("WebDAV 同步失败", LogType.ERROR, ex);
                txtWebDavStatus.Text = "操作失败：" + ex.Message;
                Utils.ShowMessageToast("WebDAV 操作失败：" + ex.Message);
            }
            finally
            {
                SetWebDavBusy(false);
                UpdateWebDavLastSync();
            }
        }

        private async void btnWebDavSave_Click(object sender, RoutedEventArgs e)
        {
            await RunWebDavAsync("正在保存 WebDAV 配置…",
                () => Task.FromResult("WebDAV 配置已保存"));
        }

        private async void btnWebDavTest_Click(object sender, RoutedEventArgs e)
        {
            await RunWebDavAsync("正在测试 WebDAV 连接…", async () =>
            {
                var ok = await webDavService.PingAsync();
                if (!ok)
                {
                    throw new InvalidOperationException("服务器拒绝连接，请检查地址、用户名和密码");
                }
                return "WebDAV 连接成功";
            });
        }

        private async void btnWebDavUpload_Click(object sender, RoutedEventArgs e)
        {
            var options = BuildWebDavOptions();
            if (!options.Follows && !options.Histories && !options.ShieldWords && !options.IncludeAccounts)
            {
                Utils.ShowMessageToast("请至少勾选一项同步内容");
                return;
            }
            if (options.IncludeAccounts)
            {
                var confirmed = await ShowConfirmDialogAsync("包含账号上传？",
                    "哔哩哔哩、抖音、斗鱼的 Cookie（斗鱼含续期凭据）将以明文写入 WebDAV 备份文件。"
                    + "能访问该 WebDAV 的人即可使用这些账号登录态。确定继续吗？");
                if (!confirmed) return;
            }
            await RunWebDavAsync("正在上传到 WebDAV…",
                () => webDavService.UploadAsync(options));
        }

        private async void btnWebDavDownload_Click(object sender, RoutedEventArgs e)
        {
            var options = BuildWebDavOptions();
            if (!options.Follows && !options.Histories && !options.ShieldWords && !options.IncludeAccounts)
            {
                Utils.ShowMessageToast("请至少勾选一项同步内容");
                return;
            }
            if (options.IncludeAccounts || options.OverwriteOnDownload)
            {
                var message = string.Empty;
                if (options.OverwriteOnDownload)
                {
                    message += "下载将先清空本地所选类别（关注/历史/屏蔽词），再写入备份内容。";
                }
                if (options.IncludeAccounts)
                {
                    message += "备份中的账号 Cookie 将覆盖本机当前登录账号。";
                }
                message += "确定继续吗？";
                var confirmed = await ShowConfirmDialogAsync("确认下载？", message);
                if (!confirmed) return;
            }
            await RunWebDavAsync("正在从 WebDAV 下载…",
                () => webDavService.DownloadAsync(options));
        }

        private async void btnWebDavClear_Click(object sender, RoutedEventArgs e)
        {
            if (webDavBusy) return;
            var confirmed = await ShowConfirmDialogAsync("清除 WebDAV 配置？",
                "将删除本机保存的 WebDAV 地址、用户名和密码，不会删除服务器上的备份文件。");
            if (!confirmed) return;
            SetWebDavBusy(true);
            try
            {
                await webDavService.ClearConfigAsync();
                txtWebDavUrl.Text = string.Empty;
                txtWebDavUser.Text = string.Empty;
                pwdWebDavPassword.Password = string.Empty;
                UpdateWebDavPasswordPlaceholder();
                txtWebDavStatus.Text = "WebDAV 配置已清除";
            }
            catch (Exception ex)
            {
                LogHelper.Log("清除 WebDAV 配置失败", LogType.ERROR, ex);
                txtWebDavStatus.Text = "清除失败：" + ex.Message;
            }
            finally
            {
                SetWebDavBusy(false);
            }
        }

        #endregion

        #region 局域网

        private void LanService_DevicesChanged(object sender, EventArgs e)
        {
            var devices = lanService.Devices;
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                var selected = listLanDevices.SelectedItem as LanSyncDevice;
                var selectedId = selected?.Id;
                lanDevices.Clear();
                foreach (var device in devices.OrderBy(x => x.DisplayName))
                {
                    lanDevices.Add(device);
                }
                if (!string.IsNullOrEmpty(selectedId))
                {
                    listLanDevices.SelectedItem =
                        lanDevices.FirstOrDefault(x => x.Id == selectedId);
                }
                else if (lanDevices.Count == 1)
                {
                    listLanDevices.SelectedIndex = 0;
                }
            });
        }

        private void LanService_StatusChanged(object sender, string message)
        {
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
            {
                txtLanStatus.Text = message;
            });
        }

        private Task<bool> ConfirmReceiveLanAccountAsync(string siteName)
        {
            var completion = new TaskCompletionSource<bool>();
            var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
            {
                try
                {
                    var confirmed = await ShowConfirmDialogAsync("接收账号？",
                        "局域网设备请求同步" + siteName + "账号到本机，将覆盖本机当前登录状态。"
                        + "仅在你确认发送方是自己的设备时接受。");
                    completion.TrySetResult(confirmed);
                }
                catch (Exception ex)
                {
                    LogHelper.Log("局域网账号接收确认失败", LogType.ERROR, ex);
                    completion.TrySetResult(false);
                }
            });
            return completion.Task;
        }

        private void SetLanBusy(bool busy)
        {
            lanBusy = busy;
            progressLan.IsActive = busy;
            progressLan.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            btnLanDiscover.IsEnabled = !busy;
            btnLanManualConnect.IsEnabled = !busy;
            btnLanSendFollow.IsEnabled = !busy;
            btnLanSendHistory.IsEnabled = !busy;
            btnLanSendShieldWord.IsEnabled = !busy;
            btnLanSendBili.IsEnabled = !busy;
            btnLanSendDouyin.IsEnabled = !busy;
            btnLanSendDouyu.IsEnabled = !busy;
        }

        private async void toggleLanSync_Toggled(object sender, RoutedEventArgs e)
        {
            if (suppressLanToggle || lanBusy) return;
            if (toggleLanSync.IsOn)
            {
                SetLanBusy(true);
                try
                {
                    await lanService.StartAsync();
                    txtLanStatus.Text = "局域网同步已开启（" + lanService.LocalAddress
                        + ":" + LanSyncService.HttpPort + "），正在发现设备…";
                }
                catch (Exception ex)
                {
                    LogHelper.Log("开启局域网同步失败", LogType.ERROR, ex);
                    txtLanStatus.Text = "开启失败：" + ex.Message
                        + "。请确认端口 " + LanSyncService.HttpPort + "/" + LanSyncService.UdpPort
                        + " 未被占用，并允许应用访问专用网络。";
                    suppressLanToggle = true;
                    toggleLanSync.IsOn = false;
                    suppressLanToggle = false;
                }
                finally
                {
                    SetLanBusy(false);
                }
            }
            else
            {
                lanService.Stop();
                txtLanStatus.Text = "局域网同步已关闭";
            }
        }

        private async void btnLanDiscover_Click(object sender, RoutedEventArgs e)
        {
            if (!lanService.IsRunning)
            {
                Utils.ShowMessageToast("请先开启局域网服务");
                return;
            }
            await lanService.DiscoverAsync();
            txtLanStatus.Text = "已广播发现请求，等待设备响应…";
        }

        private async void btnLanManualConnect_Click(object sender, RoutedEventArgs e)
        {
            var address = (txtLanManualAddress.Text ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(address))
            {
                Utils.ShowMessageToast("请输入对方 IP 地址");
                return;
            }
            // 容忍用户粘贴带端口或 http:// 前缀的地址
            address = address.Replace("http://", string.Empty).Replace("https://", string.Empty)
                .TrimEnd('/');
            var portIndex = address.LastIndexOf(':');
            if (portIndex > 0)
            {
                address = address.Substring(0, portIndex);
            }
            await RunLanAsync("正在连接 " + address + "…", async () =>
            {
                var device = await lanService.GetDeviceInfoAsync(address);
                return "已连接设备：" + device.DisplayName + "（" + device.Address + "）";
            });
            var matched = lanDevices.FirstOrDefault(x => x.Address == address);
            if (matched != null)
            {
                listLanDevices.SelectedItem = matched;
            }
        }

        private void listLanDevices_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            var device = listLanDevices.SelectedItem as LanSyncDevice;
            if (device != null)
            {
                txtLanStatus.Text = "已选择设备：" + device.DisplayName
                    + "（" + device.Address + ":" + device.Port + "）";
            }
        }

        private LanSyncDevice GetSelectedLanDevice()
        {
            var device = listLanDevices.SelectedItem as LanSyncDevice;
            if (device == null)
            {
                Utils.ShowMessageToast("请先发现并选择一台设备，或手动输入 IP 连接");
            }
            return device;
        }

        private async Task RunLanAsync(string busyText, Func<Task<string>> action)
        {
            if (lanBusy) return;
            SetLanBusy(true);
            txtLanStatus.Text = busyText;
            try
            {
                var result = await action();
                txtLanStatus.Text = result;
                Utils.ShowMessageToast(result);
            }
            catch (Exception ex)
            {
                LogHelper.Log("局域网同步失败", LogType.ERROR, ex);
                txtLanStatus.Text = "操作失败：" + ex.Message;
                Utils.ShowMessageToast("局域网同步失败：" + ex.Message);
            }
            finally
            {
                SetLanBusy(false);
            }
        }

        private async void btnLanSendFollow_Click(object sender, RoutedEventArgs e)
        {
            var device = GetSelectedLanDevice();
            if (device == null) return;
            var overlay = chkLanOverlay.IsChecked == true;
            await RunLanAsync("正在发送关注…",
                () => lanService.SendFollowsAsync(device, overlay));
        }

        private async void btnLanSendHistory_Click(object sender, RoutedEventArgs e)
        {
            var device = GetSelectedLanDevice();
            if (device == null) return;
            var overlay = chkLanOverlay.IsChecked == true;
            await RunLanAsync("正在发送历史…",
                () => lanService.SendHistoriesAsync(device, overlay));
        }

        private async void btnLanSendShieldWord_Click(object sender, RoutedEventArgs e)
        {
            var device = GetSelectedLanDevice();
            if (device == null) return;
            var overlay = chkLanOverlay.IsChecked == true;
            await RunLanAsync("正在发送屏蔽词…",
                () => lanService.SendShieldWordsAsync(device, overlay));
        }

        private async Task SendLanAccountAsync(string siteId, string siteName, bool hasAccount)
        {
            var device = GetSelectedLanDevice();
            if (device == null) return;
            if (!hasAccount)
            {
                Utils.ShowMessageToast("尚未登录" + siteName + "账号");
                return;
            }
            var confirmed = await ShowConfirmDialogAsync("发送" + siteName + "账号？",
                siteName + "账号 Cookie"
                + (siteId == "douyu" ? "及续期凭据" : string.Empty)
                + "将通过局域网明文发送到 " + device.DisplayName + "（" + device.Address + "）。"
                + "仅在可信局域网、且对方是自己的设备时继续。");
            if (!confirmed) return;
            await RunLanAsync("正在发送" + siteName + "账号…",
                () => lanService.SendAccountAsync(device, siteId));
        }

        private async void btnLanSendBili_Click(object sender, RoutedEventArgs e)
        {
            await SendLanAccountAsync("bilibili", "哔哩哔哩",
                BiliAccount.Instance.Logined && !string.IsNullOrEmpty(BiliAccount.Instance.Cookie));
        }

        private async void btnLanSendDouyin_Click(object sender, RoutedEventArgs e)
        {
            await SendLanAccountAsync("douyin", "抖音",
                DouyinAccount.Instance.Logined && !string.IsNullOrEmpty(DouyinAccount.Instance.Cookie));
        }

        private async void btnLanSendDouyu_Click(object sender, RoutedEventArgs e)
        {
            await SendLanAccountAsync("douyu", "斗鱼",
                DouyuAccount.Instance.Logined
                && (!string.IsNullOrEmpty(DouyuAccount.Instance.Cookie)
                    || DouyuAccount.Instance.HasRenewalCredential));
        }

        #endregion

        private static async Task<bool> ShowConfirmDialogAsync(string title, string content)
        {
            var dialog = new ContentDialog
            {
                Title = title,
                Content = new TextBlock
                {
                    Text = content,
                    TextWrapping = TextWrapping.Wrap
                },
                PrimaryButtonText = "确定",
                SecondaryButtonText = "取消"
            };
            return await dialog.ShowAsync() == ContentDialogResult.Primary;
        }

        #region 原有房间同步

        private void btnCreateRoom_Click(object sender, RoutedEventArgs e)
        {
            syncVM.ConnectSignalR("");
        }

        private async void btnJoinRoom_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog();
            dialog.Title = "加入房间";
            var textBox = new TextBox();
            textBox.PlaceholderText = "请输入房间号";
            dialog.Content = textBox;
            dialog.PrimaryButtonText = "加入";
            dialog.SecondaryButtonText = "取消";
            dialog.PrimaryButtonClick += (s, a) =>
            {
                a.Cancel = true;
                if (string.IsNullOrEmpty(textBox.Text) || textBox.Text.Length != 5)
                {
                    Utils.ShowMessageToast("请输入5位房间号");
                    return;
                }
                dialog.Hide();
                syncVM.ConnectSignalR(textBox.Text);
            };
            await dialog.ShowAsync();
        }

        private void btnQR_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog
            {
                Title = "二维码",
                IsSecondaryButtonEnabled = false,
                PrimaryButtonText = "关闭"
            };
            var image = new Image
            {
                Width = 260,
                Height = 260
            };
            var qrCode = new ZXing.BarcodeWriter
            {
                Format = ZXing.BarcodeFormat.QR_CODE,
                Options = new ZXing.Common.EncodingOptions
                {
                    Width = 260,
                    Height = 260,
                    Margin = 4
                }
            };
            image.Source = qrCode.Write(syncVM.RoomID);
            dialog.Content = image;
            dialog.PrimaryButtonClick += (s, a) =>
            {
                dialog.Hide();
            };
            var ignored = dialog.ShowAsync();
        }

        private void btnDisconnect_Click(object sender, RoutedEventArgs e)
        {
            syncVM.DisconnectSignalR();
        }

        private void btnSendFollow_Click(object sender, RoutedEventArgs e)
        {
            syncVM.SendFollow();
        }

        private void btnSendHistory_Click(object sender, RoutedEventArgs e)
        {
            syncVM.SendHistory();
        }

        private void btnSendShieldWord_Click(object sender, RoutedEventArgs e)
        {
            syncVM.SendShieldWord();
        }

        private void btnSendBiliBili_Click(object sender, RoutedEventArgs e)
        {
            syncVM.SendBiliBili();
        }

        #endregion
    }
}
