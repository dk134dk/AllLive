using AllLive.Core.Helper;
using System;
using System.Threading.Tasks;

namespace AllLive.UWP.Helper
{
    /// <summary>
    /// 斗鱼账号：播放 Cookie + 续期凭据（LTP0/dy_did）加密存储（DPAPI），
    /// 取流前 Cookie 过期时由 Core 回调自动续期。日志不记录凭据值。
    /// </summary>
    public class DouyuAccount
    {
        public event EventHandler OnAccountChanged;

        private static DouyuAccount instance;
        public static DouyuAccount Instance
        {
            get
            {
                if (instance == null)
                {
                    instance = new DouyuAccount();
                }
                return instance;
            }
        }

        private const string SecureCookieKey = "DouyuCookie";
        private const string SecureLtp0Key = "DouyuLtp0";
        private const string SecurePassportDidKey = "DouyuPassportDid";

        private string _cookie = string.Empty;
        private string _ltp0 = string.Empty;
        private string _dyDid = string.Empty;
        private bool _loaded = false;

        public bool Logined { get; private set; } = false;

        /// <summary>播放 Cookie（进程内缓存，落盘为 DPAPI 密文）。</summary>
        public string Cookie
        {
            get { return _cookie; }
        }

        /// <summary>续期凭据 LTP0（扫码登录或同步获得）。</summary>
        public string Ltp0
        {
            get { return _ltp0; }
        }

        /// <summary>续期凭据对应的设备号 dy_did。</summary>
        public string DyDid
        {
            get { return _dyDid; }
        }

        public bool HasRenewalCredential
        {
            get { return !string.IsNullOrEmpty(_ltp0) && !string.IsNullOrEmpty(_dyDid); }
        }

        /// <summary>播放 Cookie 过期时间（本地时间），无法解析返回 null。</summary>
        public DateTime? CookieExpiryLocal
        {
            get
            {
                var utc = DouyuPassport.GetPlayCookieExpiryUtc(_cookie);
                return utc.HasValue ? utc.Value.ToLocalTime() : (DateTime?)null;
            }
        }

        public void InitLoginInfo()
        {
            EnsureAnonymousDeviceId();
            DouyuSignHelper.OnCookieExpired = RenewCookieAsync;
            var ignored = LoadAsync();
        }

        private async Task LoadAsync()
        {
            try
            {
                _cookie = await SecureCredentialStore.GetAsync(SecureCookieKey);
                _ltp0 = await SecureCredentialStore.GetAsync(SecureLtp0Key);
                _dyDid = await SecureCredentialStore.GetAsync(SecurePassportDidKey);
                if (string.IsNullOrEmpty(_cookie))
                {
                    // 旧版明文 Cookie 迁移到加密存储，并清除明文
                    var legacy = SettingHelper.GetValue<string>(SettingHelper.DOUYU_COOKIE, string.Empty);
                    if (!string.IsNullOrEmpty(legacy))
                    {
                        _cookie = legacy.Trim();
                        ExtractRenewalCredentialFromCookie(_cookie);
                        await PersistAsync();
                        SettingHelper.SetValue(SettingHelper.DOUYU_COOKIE, string.Empty);
                    }
                }
                _loaded = true;
                ApplyToSite();
                OnAccountChanged?.Invoke(this, null);
            }
            catch (Exception ex)
            {
                LogHelper.Log("斗鱼账号加载失败", LogType.ERROR, ex);
            }
        }

        /// <summary>匿名身份用的本设备持久化 did：首次生成落盘，之后复用。</summary>
        private void EnsureAnonymousDeviceId()
        {
            var stored = SettingHelper.GetValue<string>(SettingHelper.DOUYU_DEVICE_ID, string.Empty);
            if (string.IsNullOrEmpty(stored))
            {
                stored = DouyuSignHelper.GenerateDeviceId();
                SettingHelper.SetValue(SettingHelper.DOUYU_DEVICE_ID, stored);
            }
            DouyuSignHelper.AnonymousDeviceId = stored;
        }

        /// <summary>
        /// 设置 Cookie 的统一入口（扫码 / 粘贴 / 同步）。
        /// 显式传入的续期凭据优先；未传入时尝试从 Cookie 串提取 LTP0/dy_did；
        /// 清空 Cookie 时续期凭据一并清除。
        /// </summary>
        public void SetCookie(string cookie, string ltp0 = null, string dyDid = null)
        {
            var ignored = SetCookieAsync(cookie, ltp0, dyDid);
        }

        public async Task SetCookieAsync(string cookie, string ltp0 = null, string dyDid = null)
        {
            _cookie = (cookie ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(_cookie))
            {
                _ltp0 = string.Empty;
                _dyDid = string.Empty;
            }
            else
            {
                if (!string.IsNullOrEmpty(ltp0))
                {
                    _ltp0 = ltp0.Trim();
                }
                if (!string.IsNullOrEmpty(dyDid))
                {
                    _dyDid = dyDid.Trim();
                }
                ExtractRenewalCredentialFromCookie(_cookie);
            }
            _loaded = true;
            ApplyToSite();
            await PersistAsync();
            SettingHelper.SetValue(SettingHelper.DOUYU_COOKIE, string.Empty);
            OnAccountChanged?.Invoke(this, null);
        }

        private void ExtractRenewalCredentialFromCookie(string cookie)
        {
            if (string.IsNullOrEmpty(_ltp0))
            {
                _ltp0 = DouyuPassport.CookieValue(cookie, "LTP0");
            }
            if (string.IsNullOrEmpty(_dyDid))
            {
                _dyDid = DouyuPassport.CookieValue(cookie, "dy_did");
            }
        }

        /// <summary>
        /// 扫码确认成功后落库：先存续期凭据，再换取播放 Cookie。
        /// 换取失败时凭据已保存，之后取流会自动续期，不阻塞登录成功。
        /// </summary>
        public async Task ApplyQrCredentialsAsync(string dyDid, string ltp0)
        {
            _dyDid = (dyDid ?? string.Empty).Trim();
            _ltp0 = (ltp0 ?? string.Empty).Trim();
            _loaded = true;
            await PersistAsync();
            var renewed = await DouyuPassport.RefreshPlayCookieAsync(_dyDid, _ltp0);
            await SetCookieAsync(renewed, _ltp0, _dyDid);
        }

        /// <summary>Core 取流前回调：播放 Cookie 过期时用续期凭据换新并落盘。</summary>
        private async Task<string> RenewCookieAsync()
        {
            if (!_loaded)
            {
                await LoadAsync();
            }
            if (!HasRenewalCredential)
            {
                return null;
            }
            var renewed = await DouyuPassport.RefreshPlayCookieAsync(_dyDid, _ltp0);
            // safeAuth 可能顺带刷新凭据字段，SetCookieAsync 会重新提取并落盘
            await SetCookieAsync(renewed, _ltp0, _dyDid);
            LogHelper.Log("斗鱼播放 Cookie 已自动续期", LogType.INFO);
            return renewed;
        }

        private async Task PersistAsync()
        {
            await SecureCredentialStore.SetAsync(SecureCookieKey, _cookie);
            await SecureCredentialStore.SetAsync(SecureLtp0Key, _ltp0);
            await SecureCredentialStore.SetAsync(SecurePassportDidKey, _dyDid);
        }

        private void ApplyToSite()
        {
            Logined = !string.IsNullOrEmpty(_cookie) || HasRenewalCredential;
            DouyuSignHelper.AccountCookie = _cookie;
        }

        public void SetDouyuSiteCookie()
        {
            ApplyToSite();
        }

        public void Logout()
        {
            var ignored = SetCookieAsync(string.Empty);
        }
    }
}
