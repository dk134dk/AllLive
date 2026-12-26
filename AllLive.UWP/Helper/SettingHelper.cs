using Microsoft.Toolkit.Uwp.Helpers;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AllLive.UWP.Helper
{
    public class SettingHelper
    {
        public static ApplicationDataStorageHelper storageHelper = ApplicationDataStorageHelper.GetCurrent(new Microsoft.Toolkit.Helpers.SystemSerializer());
        public static T GetValue<T>(string key, T _default)
        {
            if (storageHelper.KeyExists(key))
            {
                var value = storageHelper.Read<T>(key);
                return value==null?_default:value;
            }
            else
            {
                return _default;
            }
        }
        public static void SetValue<T>(string key, T value)
        {
            storageHelper.Save<T>(key, value);
        }
        /// <summary>
        /// 主题,0为默认，1为浅色，2为深色
        /// </summary>
        public const string THEME = "theme";
        /// <summary>
        /// 互动文字大小
        /// </summary>
        public const string MESSAGE_FONTSIZE = "MessageFontSize";
        /// <summary>
        /// 右侧详情宽度
        /// </summary>
        public const string RIGHT_DETAIL_WIDTH = "PlayerRightDetailWidthV4";

        /// <summary>
        /// 新窗口打开直播间
        /// </summary>
        public const string NEW_WINDOW_LIVEROOM = "newWindowLiveRoom";
        /// <summary>
        /// 鼠标功能键返回、关闭页面
        /// </summary>
        public const string MOUSE_BACK = "MouseBack";

        /// <summary>
        /// 视频解码
        /// </summary>
        public const string VIDEO_DECODER = "VideoDecoder";

        /// <summary>
        /// 音量（旧版上次音量记忆键，仅作默认音量未设置时的回退）
        /// </summary>
        public const string PLAYER_VOLUME = "PlayerVolume";
        /// <summary>
        /// 默认音量（0~1）：进入播放页时的初始音量，播放中手动调节不回写此值
        /// </summary>
        public const string DEFAULT_PLAYER_VOLUME = "DefaultPlayerVolume";

        /// <summary>
        /// 生效的默认音量：已设置默认音量则用它；未设置则回退旧版上次音量记忆
        /// （再无则 1.0，保持原有行为）。结果钳制到 0~1。
        /// </summary>
        public static double GetDefaultPlayerVolume()
        {
            var volume = GetValue<double>(DEFAULT_PLAYER_VOLUME, -1);
            if (volume < 0)
            {
                volume = GetValue<double>(PLAYER_VOLUME, 1.0);
            }
            if (volume < 0) return 0;
            if (volume > 1) return 1;
            return volume;
        }
        /// <summary>
        /// 亮度
        /// </summary>
        public const string PLAYER_BRIGHTNESS = "PlayeBrightness";

        /// <summary>
        /// 哔哩哔哩Cookie
        /// </summary>
        public const string BILI_COOKIE = "BiliCookie";

        /// <summary>
        /// 哔哩哔哩用户ID
        /// </summary>
        public const string BILI_USER_ID = "BiliUserId";

        /// <summary>
        /// NavigationView导航栏显示模式
        /// </summary>
        public const string PANE_DISPLAY_MODE = "PaneDisplayMode";
        /// <summary>
        /// 启动时默认显示页索引：0推荐 1分类 2关注 3历史 4同步
        /// </summary>
        public const string START_PAGE = "StartPage";
        /// <summary>
        /// 平台顺序（SiteType 枚举值逗号分隔，如 "1,0,3,2"），推荐/分类页共用
        /// </summary>
        public const string SITE_ORDER = "SiteOrder";
        /// <summary>
        /// 导航栏顺序（页面 Tag 逗号分隔，如 "FavoritePage,RecomendPage,..."），
        /// 左边栏/上边栏共用；设置入口固定在底部不参与排序。
        /// </summary>
        public const string NAV_ORDER = "NavOrder";
        /// <summary>上次搜索选中的平台（SiteType 枚举值，-1 表示未选过，用平台顺序第一位）。</summary>
        public const string LAST_SEARCH_SITE = "LastSearchSite";

        /// <summary>
        /// 忽略哔哩哔哩登录提醒
        /// </summary>
        public const string IGNORE_BILI_LOGIN_TIP = "IgnoreBiliLoginTip";

        /// <summary>
        /// XBOX模式
        /// </summary>
        public const string XBOX_MODE = "XboxMode";

        /// <summary>
        /// 抖音Cookie
        /// </summary>
        public const string DOUYIN_COOKIE = "DouyinCookie";
        /// <summary>
        /// 斗鱼Cookie（旧版明文键，仅用于迁移到加密存储）
        /// </summary>
        public const string DOUYU_COOKIE = "DouyuCookie";
        /// <summary>
        /// 斗鱼本设备持久化匿名设备号（32 位 hex，非敏感）
        /// </summary>
        public const string DOUYU_DEVICE_ID = "DouyuDeviceId";
        /// <summary>
        /// WebDAV 服务地址
        /// </summary>
        public const string WEBDAV_URL = "WebDavUrl";
        /// <summary>
        /// WebDAV 用户名
        /// </summary>
        public const string WEBDAV_USER = "WebDavUser";
        /// <summary>
        /// WebDAV 最近上传时间（毫秒时间戳）
        /// </summary>
        public const string WEBDAV_LAST_UPLOAD = "WebDavLastUpload";
        /// <summary>
        /// WebDAV 最近下载时间（毫秒时间戳）
        /// </summary>
        public const string WEBDAV_LAST_DOWNLOAD = "WebDavLastDownload";
        public class LiveDanmaku
        {
            public const string TOP_MARGIN = "LiveTopMargin";
            /// <summary>
            /// 显示弹幕 
            /// </summary>
            public const string SHOW = "LiveDanmuShowBool";
            /// <summary>
            /// 弹幕显示区域
            /// </summary>
            public const string AREA = "LiveDanmuArea";
            /// <summary>
            /// 弹幕缩放 double
            /// </summary>
            public const string FONT_ZOOM = "LiveDanmuFontZoom";
            /// <summary>
            /// 弹幕速度 int
            /// </summary>
            public const string SPEED = "LiveDanmuSpeed";
            /// <summary>
            /// 弹幕加粗 bool
            /// </summary>
            public const string BOLD = "LiveDanmuBold";
            /// <summary>
            /// 弹幕字重 int 0正常 1小粗 2中粗 3粗
            /// </summary>
            public const string FONT_WEIGHT = "LiveDanmuFontWeight";
            /// <summary>
            /// 弹幕描边粗细 double，默认 2
            /// </summary>
            public const string STROKE_WIDTH = "LiveDanmuStrokeWidth";
            /// <summary>
            /// 彩色弹幕 bool
            /// </summary>
            public const string COLOURFUL = "LiveDanmuColourful";
            /// <summary>
            /// 弹幕边框样式 int
            /// </summary>
            public const string BORDER_STYLE = "LiveDanmuStyle";

            /// <summary>
            /// 弹幕透明度 double，0-1
            /// </summary>
            public const string OPACITY = "LiveDanmuOpacity";
            /// <summary>
            /// 关键词屏蔽 ObservableCollection<string>
            /// </summary>
            public const string SHIELD_WORD = "LiveDanmuShieldWordString1";

            /// <summary>
            /// 直播弹幕清理
            /// </summary>
            public const string DANMU_CLEAN_COUNT = "LiveCleanCount";

            /// <summary>
            /// 保留醒目留言
            /// </summary>
            public const string KEEP_SUPER_CHAT = "KeepSuperChat";
        }
    }
}
