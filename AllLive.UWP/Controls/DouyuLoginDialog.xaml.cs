using AllLive.Core.Helper;
using AllLive.UWP.Helper;
using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Input;

namespace AllLive.UWP.Controls
{
    /// <summary>
    /// 斗鱼扫码登录框：纯 HTTP Passport 协议生成二维码并轮询，
    /// 不依赖 WebView2。确认后保存续期凭据（LTP0/dy_did）并换取播放 Cookie。
    /// </summary>
    public sealed partial class DouyuLoginDialog : ContentDialog
    {
        private DouyuPassportSession _session;
        private CancellationTokenSource _pollCts;
        private int _pollGeneration = 0;

        public bool LoginSuccess { get; private set; } = false;

        public DouyuLoginDialog()
        {
            this.InitializeComponent();
            this.Loaded += DouyuLoginDialog_Loaded;
            this.Unloaded += DouyuLoginDialog_Unloaded;
        }

        /// <summary>打开登录框，返回是否登录成功（与旧版 WebView 登录框约定一致）。</summary>
        public new async Task<bool> ShowAsync()
        {
            await base.ShowAsync();
            return LoginSuccess;
        }

        private void DouyuLoginDialog_Loaded(object sender, RoutedEventArgs e)
        {
            var ignored = LoadQrCodeAsync();
        }

        private void DouyuLoginDialog_Unloaded(object sender, RoutedEventArgs e)
        {
            StopPolling();
            _session?.Dispose();
            _session = null;
        }

        private void ContentDialog_PrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            // 主按钮为刷新二维码，不关闭对话框
            args.Cancel = true;
            var ignored = LoadQrCodeAsync();
        }

        private void ContentDialog_SecondaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
        {
            StopPolling();
        }

        private void imgQR_Tapped(object sender, TappedRoutedEventArgs e)
        {
            var ignored = LoadQrCodeAsync();
        }

        private async Task LoadQrCodeAsync()
        {
            StopPolling();
            _session?.Dispose();
            _session = new DouyuPassportSession();
            try
            {
                loadingImage.Visibility = Visibility.Visible;
                txtStatus.Text = "正在获取二维码...";
                imgQR.Source = null;
                var qrUrl = await _session.GenerateQrCodeAsync();
                var qrCode = new ZXing.BarcodeWriter
                {
                    Format = ZXing.BarcodeFormat.QR_CODE,
                    Options = new ZXing.Common.EncodingOptions
                    {
                        Width = 260,
                        Height = 260,
                        Margin = 4,
                    }
                };
                imgQR.Source = qrCode.Write(qrUrl);
                txtStatus.Text = "等待扫描";
                StartPolling();
            }
            catch (Exception ex)
            {
                LogHelper.Log("加载斗鱼登录二维码失败", LogType.ERROR, ex);
                txtStatus.Text = "二维码加载失败：" + ex.Message + "（点击二维码重试）";
            }
            finally
            {
                loadingImage.Visibility = Visibility.Collapsed;
            }
        }

        private void StartPolling()
        {
            StopPolling();
            _pollCts = new CancellationTokenSource();
            var token = _pollCts.Token;
            var generation = ++_pollGeneration;
            var ignored = PollLoopAsync(token, generation);
        }

        private void StopPolling()
        {
            try { _pollCts?.Cancel(); } catch { }
            _pollCts = null;
        }

        private async Task PollLoopAsync(CancellationToken token, int generation)
        {
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(3000, token);
                    if (token.IsCancellationRequested || generation != _pollGeneration || _session == null) return;
                    DouyuQrStatus status;
                    try
                    {
                        status = await _session.PollAsync();
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        LogHelper.Log("轮询斗鱼扫码状态失败", LogType.ERROR, ex);
                        txtStatus.Text = "轮询失败：" + ex.Message;
                        continue;
                    }
                    switch (status)
                    {
                        case DouyuQrStatus.Waiting:
                            break;
                        case DouyuQrStatus.Scanned:
                            txtStatus.Text = "已扫描，请在斗鱼 App 中确认登录";
                            break;
                        case DouyuQrStatus.Expired:
                            txtStatus.Text = "二维码已过期，点击二维码或「刷新二维码」重试";
                            return;
                        case DouyuQrStatus.Authorized:
                            await ApplyCredentialsAsync();
                            return;
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // 对话框关闭，正常取消
            }
        }

        private async Task ApplyCredentialsAsync()
        {
            try
            {
                txtStatus.Text = "已确认，正在换取播放 Cookie...";
                await DouyuAccount.Instance.ApplyQrCredentialsAsync(_session.Did, _session.Ltp0);
                LoginSuccess = true;
                Helper.Utils.ShowMessageToast("斗鱼登录成功");
                this.Hide();
            }
            catch (Exception ex)
            {
                // 续期凭据已在 ApplyQrCredentialsAsync 中先行落盘，
                // 换票失败时取流会自动重试续期，仍视为登录成功
                LogHelper.Log("斗鱼扫码换取 Cookie 失败，凭据已保存", LogType.ERROR, ex);
                if (DouyuAccount.Instance.HasRenewalCredential)
                {
                    LoginSuccess = true;
                    Helper.Utils.ShowMessageToast("斗鱼登录成功（播放 Cookie 将自动续期）");
                    this.Hide();
                }
                else
                {
                    txtStatus.Text = "登录失败：" + ex.Message + "（请刷新二维码重试）";
                }
            }
        }

        private async void BtnCookieLogin_Click(object sender, RoutedEventArgs e)
        {
            var cookie = (txtCookie.Text ?? string.Empty).Trim();
            if (cookie.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
            {
                cookie = cookie.Substring("Cookie:".Length).Trim();
            }
            if (string.IsNullOrEmpty(DouyuPassport.CookieValue(cookie, "acf_auth"))
                && string.IsNullOrEmpty(DouyuPassport.CookieValue(cookie, "acf_uid")))
            {
                txtStatus.Text = "粘贴内容不像斗鱼登录 Cookie（缺少 acf_auth/acf_uid）";
                return;
            }
            try
            {
                await DouyuAccount.Instance.SetCookieAsync(cookie);
                LoginSuccess = true;
                Helper.Utils.ShowMessageToast("斗鱼登录成功");
                this.Hide();
            }
            catch (Exception ex)
            {
                LogHelper.Log("斗鱼 Cookie 登录失败", LogType.ERROR, ex);
                txtStatus.Text = "登录失败：" + ex.Message;
            }
        }
    }
}
