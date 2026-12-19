using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Windows.Security.Cryptography;
using Windows.Security.Cryptography.DataProtection;
using Windows.Storage.Streams;

namespace AllLive.UWP.Helper
{
    /// <summary>
    /// 敏感凭据存储：用 Windows 数据保护 API（DPAPI，LOCAL=user）加密后存入本地设置，
    /// 明文只保留在进程内缓存。斗鱼播放 Cookie 较长，PasswordVault 对单条凭据长度有限制，
    /// 故采用 DPAPI 方案，保护级别同为绑定当前 Windows 用户账户。
    /// 本类不记录任何凭据值到日志。
    /// </summary>
    public static class SecureCredentialStore
    {
        private const string KeyPrefix = "Secure_";
        private const string ProtectedPrefix = "dpapi:";
        private static readonly Dictionary<string, string> Cache = new Dictionary<string, string>();
        private static readonly SemaphoreSlim Sync = new SemaphoreSlim(1, 1);

        /// <summary>同步读取进程内缓存（未加载过返回空串）。</summary>
        public static string GetCached(string key)
        {
            string value;
            lock (Cache)
            {
                return Cache.TryGetValue(key, out value) ? value : string.Empty;
            }
        }

        public static async Task<string> GetAsync(string key)
        {
            var cached = GetCached(key);
            if (!string.IsNullOrEmpty(cached))
            {
                return cached;
            }
            await Sync.WaitAsync();
            try
            {
                cached = GetCached(key);
                if (!string.IsNullOrEmpty(cached))
                {
                    return cached;
                }
                var stored = SettingHelper.GetValue<string>(KeyPrefix + key, string.Empty);
                if (string.IsNullOrEmpty(stored))
                {
                    return string.Empty;
                }
                string plain;
                if (stored.StartsWith(ProtectedPrefix, StringComparison.Ordinal))
                {
                    plain = await UnprotectAsync(stored.Substring(ProtectedPrefix.Length));
                }
                else
                {
                    plain = stored;
                }
                lock (Cache)
                {
                    Cache[key] = plain ?? string.Empty;
                }
                return plain ?? string.Empty;
            }
            catch (Exception ex)
            {
                // 解密失败（如换用户/数据损坏）按无凭据处理，要求重新登录
                LogHelper.Log("读取加密凭据失败: " + key, LogType.ERROR, ex);
                return string.Empty;
            }
            finally
            {
                Sync.Release();
            }
        }

        public static async Task SetAsync(string key, string value)
        {
            value = value ?? string.Empty;
            lock (Cache)
            {
                Cache[key] = value;
            }
            if (string.IsNullOrEmpty(value))
            {
                SettingHelper.SetValue(KeyPrefix + key, string.Empty);
                return;
            }
            try
            {
                var protectedValue = await ProtectAsync(value);
                SettingHelper.SetValue(KeyPrefix + key, ProtectedPrefix + protectedValue);
            }
            catch (Exception ex)
            {
                // 加密不可用时不落盘明文：仅保留进程内缓存，本次运行可用，重启需重新登录
                LogHelper.Log("加密凭据失败，未落盘: " + key, LogType.ERROR, ex);
                SettingHelper.SetValue(KeyPrefix + key, string.Empty);
            }
        }

        private static async Task<string> ProtectAsync(string plain)
        {
            var provider = new DataProtectionProvider("LOCAL=user");
            var buffer = CryptographicBuffer.ConvertStringToBinary(plain, BinaryStringEncoding.Utf8);
            IBuffer protectedBuffer = await provider.ProtectAsync(buffer);
            return CryptographicBuffer.EncodeToBase64String(protectedBuffer);
        }

        private static async Task<string> UnprotectAsync(string base64)
        {
            var provider = new DataProtectionProvider();
            var buffer = CryptographicBuffer.DecodeFromBase64String(base64);
            IBuffer plainBuffer = await provider.UnprotectAsync(buffer);
            return CryptographicBuffer.ConvertBinaryToString(BinaryStringEncoding.Utf8, plainBuffer);
        }
    }
}
