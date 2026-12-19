using NLog;
using NLog.Config;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;


namespace AllLive.UWP.Helper
{
    public enum LogType
    {
        INFO,
        DEBUG,
        ERROR,
        FATAL
    }
    public class LogHelper
    {
        public static LoggingConfiguration config;
        public static NLog.Logger logger = NLog.LogManager.GetCurrentClassLogger();
        /// <summary>
        /// 日志脱敏：Cookie / LTP0 / 授权头 / 播放地址签名参数一律打码，
        /// 防止账号凭据与带签名的流地址落盘到日志文件。
        /// </summary>
        public static string Sanitize(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var result = Regex.Replace(text,
                @"(?i)\b(cookie|ltp0|acf_auth|acf_jwt_token|acf_stk|acf_ltkid|dy_did|acf_did|authorization|password|passwd|token|auth|wsAuth|sign|key)\s*[:=]\s*[^;\s,\x22']+",
                "$1=***");
            result = Regex.Replace(result,
                @"(?i)(https?://[^\s\x22']+?\.flv[^\s\x22']*)",
                m =>
                {
                    var url = m.Value;
                    var q = url.IndexOf('?');
                    return q >= 0 ? url.Substring(0, q) + "?***" : url;
                });
            return result;
        }

        public static void Log(string message, LogType type, Exception ex = null)
        {
            message = Sanitize(message);
            if (ex != null && !string.IsNullOrEmpty(ex.Message))
            {
                // 异常对象本身无法改写消息，脱敏后拼入日志正文，堆栈仍由 NLog 记录
                message = message + " | " + Sanitize(ex.Message);
            }
            if (config == null)
            {
                config = new NLog.Config.LoggingConfiguration();
                Windows.Storage.StorageFolder storageFolder = Windows.Storage.ApplicationData.Current.LocalFolder;
                var logfile = new NLog.Targets.FileTarget()
                {
                    Name = "logfile",
                    CreateDirs = true,
                    FileName = storageFolder.Path + @"\log\" + DateTime.Now.ToString("yyyyMMdd") + ".log",
                    Layout = "${longdate}|${level:uppercase=true}|${logger}|${threadid}|${message}|${exception:format=StackTrace}"
                };
                config.AddRule(LogLevel.Info, LogLevel.Info, logfile);
                config.AddRule(LogLevel.Debug, LogLevel.Debug, logfile);
                config.AddRule(LogLevel.Error, LogLevel.Error, logfile);
                config.AddRule(LogLevel.Fatal, LogLevel.Fatal, logfile);
                NLog.LogManager.Configuration = config;
            }
            Debug.WriteLine("[" + LogType.INFO.ToString() + "]" + message);
            switch (type)
            {
                case LogType.INFO:
                    logger.Info(message);
                    break;
                case LogType.DEBUG:
                    logger.Debug(message);
                    break;
                case LogType.ERROR:
                    logger.Error(ex, message);
                    break;
                case LogType.FATAL:
                    logger.Fatal(ex, message);
                    break;
                default:
                    break;
            }
        }
        public static bool IsNetworkError(Exception ex)
        {
            if (ex.HResult == -2147012867 || ex.HResult == -2147012889)
            {
                return true;
            }
            {
                return false;
            }
        }

    }
}
