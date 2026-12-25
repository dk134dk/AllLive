using AllLive.Core.Interface;
using AllLive.UWP.Helper;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AllLive.UWP.ViewModels
{
    public class MainVM
    {

        public static List<Site> Sites = new List<Site>() {
            new Site()
            {
                SiteType=LiveSite.Bilibili,
                Name="哔哩哔哩直播",
                Logo="ms-appx:///Assets/Logo/bilibili.png",
                LiveSite=new AllLive.Core.BiliBili(),
            },
            new Site()
            {
                SiteType=LiveSite.Douyu,
                Name="斗鱼直播",
                Logo="ms-appx:///Assets/Logo/douyu.png",
                LiveSite=new AllLive.Core.Douyu(),
            },
            new Site()
            {
                SiteType=LiveSite.Huya,
                Name="虎牙直播",
                Logo="ms-appx:///Assets/Logo/huya.png",
                LiveSite=new AllLive.Core.Huya(),
            },
            new Site()
            {
                SiteType=LiveSite.Douyin,
                Name="抖音直播",
                Logo="ms-appx:///Assets/Logo/douyin.png",
                LiveSite=new AllLive.Core.Douyin(),
            },
        };

        /// <summary>
        /// 按用户设置的平台顺序返回站点列表（推荐/分类页用）。
        /// 注意 Sites 本体不能重排：有代码按 LiveSite 枚举下标索引 Sites。
        /// </summary>
        public static List<Site> OrderedSites()
        {
            var orderText = SettingHelper.GetValue<string>(SettingHelper.SITE_ORDER, string.Empty);
            var result = new List<Site>();
            if (!string.IsNullOrEmpty(orderText))
            {
                foreach (var part in orderText.Split(','))
                {
                    int value;
                    if (int.TryParse(part.Trim(), out value))
                    {
                        var site = Sites.FirstOrDefault(s => (int)s.SiteType == value);
                        if (site != null && !result.Contains(site))
                        {
                            result.Add(site);
                        }
                    }
                }
            }
            foreach (var site in Sites)
            {
                if (!result.Contains(site))
                {
                    result.Add(site);
                }
            }
            return result;
        }

        public static void SaveSiteOrder(List<Site> ordered)
        {
            SettingHelper.SetValue(SettingHelper.SITE_ORDER,
                string.Join(",", ordered.Select(s => ((int)s.SiteType).ToString())));
        }

        /// <summary>可排序的导航项（Tag 与 MainPage.xaml 中 NavigationViewItem 一致）。</summary>
        public static readonly List<Tuple<string, string>> NavItems = new List<Tuple<string, string>>
        {
            Tuple.Create("RecomendPage", "推荐"),
            Tuple.Create("CategoryPage", "分类"),
            Tuple.Create("FavoritePage", "关注"),
            Tuple.Create("HistoryPage", "历史"),
            Tuple.Create("SyncPage", "同步"),
        };

        /// <summary>按用户设置的导航顺序返回 Tag 列表，未设置/缺失项按默认顺序补齐。</summary>
        public static List<string> OrderedNavTags()
        {
            var orderText = SettingHelper.GetValue<string>(SettingHelper.NAV_ORDER, string.Empty);
            var result = new List<string>();
            if (!string.IsNullOrEmpty(orderText))
            {
                foreach (var part in orderText.Split(','))
                {
                    var tag = part.Trim();
                    if (NavItems.Any(n => n.Item1 == tag) && !result.Contains(tag))
                    {
                        result.Add(tag);
                    }
                }
            }
            foreach (var item in NavItems)
            {
                if (!result.Contains(item.Item1))
                {
                    result.Add(item.Item1);
                }
            }
            return result;
        }

        public static void SaveNavOrder(List<string> orderedTags)
        {
            SettingHelper.SetValue(SettingHelper.NAV_ORDER, string.Join(",", orderedTags));
        }

    }
    public class Site
    {
        public LiveSite SiteType { get; set; }
        public string Name { get; set; }
        public ILiveSite LiveSite { get; set; }
        public string Logo { get; set; }
    }
}
