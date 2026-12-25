using AllLive.Core.Interface;
using AllLive.UWP.Helper;
using AllLive.UWP.Models;
using AllLive.UWP.ViewModels;
using AllLive.UWP.Views;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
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
using Windows.ApplicationModel.Core;
using System.Threading.Tasks;
using Windows.Services.Store;
using Windows.UI.Popups;

// https://go.microsoft.com/fwlink/?LinkId=402352&clcid=0x804 上介绍了“空白页”项模板

namespace AllLive.UWP
{
    /// <summary>
    /// 可用于自身或导航至 Frame 内部的空白页。
    /// </summary>
    public sealed partial class MainPage : Page
    {

        public MainPage()
        {

            this.NavigationCacheMode = NavigationCacheMode.Enabled;
            this.InitializeComponent();
            ApplyNavOrder();
            MessageCenter.UpdatePanelDisplayModeEvent += MessageCenter_UpdatePanelDisplayModeEvent;
            MessageCenter.UpdateNavOrderEvent += (s, e) => ApplyNavOrder();
            this.KeyDown += MainPage_KeyDown;
            SetPaneMode();
        }

        private void MainPage_KeyDown(object sender, KeyRoutedEventArgs e)
        {
            if (e.Key == Windows.System.VirtualKey.GamepadMenu)
            {
                e.Handled = true;
                // 切换设置

                navigationView.SelectedItem = navigationView.SettingsItem;
            }
            else if (e.Key == Windows.System.VirtualKey.GamepadY)
            {
                e.Handled = true;
                searchBox.Focus(FocusState.Programmatic);
            }
        }

        private void MessageCenter_UpdatePanelDisplayModeEvent(object sender, EventArgs e)
        {
            SetPaneMode();
        }

        private void SetPaneMode()
        {
            if (Utils.IsXbox)
            {
                navigationView.PaneDisplayMode = Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.Top;
                MessageCenter.HideTitlebar(true);
                return;
            }
            if (SettingHelper.GetValue<int>(SettingHelper.PANE_DISPLAY_MODE, 0) == 0)
            {
                navigationView.PaneDisplayMode = Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.Left;
            }
            else
            {
                navigationView.PaneDisplayMode = Microsoft.UI.Xaml.Controls.NavigationViewPaneDisplayMode.Top;
            }
        }

        private static bool _loginInfoInitialized = false;

        protected override void OnNavigatedTo(NavigationEventArgs e)
        {
            base.OnNavigatedTo(e);
            // 账号初始化只做一次：此前每次返回主页都重复拉 B 站用户信息、
            // 重走斗鱼凭据加载，切页面时白白增加网络与 UI 开销。
            // 登录状态变化由各账号的 SetCookie/扫码流程自行更新，不依赖这里重复初始化。
            if (!_loginInfoInitialized)
            {
                _loginInfoInitialized = true;
                _ = BiliAccount.Instance.InitLoginInfo();
                DouyinAccount.Instance.InitLoginInfo();
                DouyuAccount.Instance.InitLoginInfo();
            }
            // 自编译侧载版不走应用商店，禁用更新检测（CheckUpdate 代码保留，
            // 如需恢复取消下一行注释即可）
            // _ = CheckUpdate();
        }

        /// <summary>按设置重排导航菜单项（左边栏/上边栏共用），保留当前选中项。</summary>
        private void ApplyNavOrder()
        {
            var order = MainVM.OrderedNavTags();
            var items = navigationView.MenuItems
                .OfType<Microsoft.UI.Xaml.Controls.NavigationViewItem>()
                .ToList();
            if (items.Count == 0) return;
            var selected = navigationView.SelectedItem;
            var sorted = items
                .OrderBy(i =>
                {
                    var idx = order.IndexOf(i.Tag?.ToString());
                    return idx < 0 ? order.Count : idx;
                })
                .ToList();
            navigationView.MenuItems.Clear();
            foreach (var item in sorted)
            {
                navigationView.MenuItems.Add(item);
            }
            if (selected != null)
            {
                navigationView.SelectedItem = selected;
            }
        }

        private void NavigationView_SelectionChanged(Microsoft.UI.Xaml.Controls.NavigationView sender, Microsoft.UI.Xaml.Controls.NavigationViewSelectionChangedEventArgs args)
        {
            var item = args.SelectedItem as Microsoft.UI.Xaml.Controls.NavigationViewItem;
            if (item == null || item.Tag == null) return;
            if (item.Tag.ToString() == "设置" || item.Tag.ToString() == "Settings")
            {
                item.Tag = "SettingsPage";
            }
            frame.Navigate(Type.GetType("AllLive.UWP.Views." + item.Tag));

        }

        private async void searchBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
        {
            if (string.IsNullOrEmpty(args.QueryText))
            {
                Helper.Utils.ShowMessageToast("关键字不能为空");
                return;
            }
            if (!await ParseUrl(args.QueryText))
            {
                this.Frame.Navigate(typeof(SearchPage), args.QueryText);
            }
        }

        private async Task<bool> ParseUrl(string url)
        {
            var parseResult = await SiteParser.ParseUrl(url);
            if (parseResult.Item1 != LiveSite.Unknown && !string.IsNullOrEmpty(parseResult.Item2))
            {
                this.Frame.Navigate(typeof(LiveRoomPage), new PageArgs()
                {
                    Site = MainVM.Sites[(int)parseResult.Item1].LiveSite,
                    Data = new LiveRoomItem()
                    {
                        RoomID = parseResult.Item2,
                    }
                });
                return true;
            }
            else
            {
                return false;
            }


        }

        private bool _startPageApplied = false;
        private void navigationView_Loaded(object sender, RoutedEventArgs e)
        {
            navigationView.IsPaneOpen = false;
            if (_startPageApplied) return;
            _startPageApplied = true;
            // 启动时默认显示页（设置中可改，默认推荐保持原行为）
            var startIndex = SettingHelper.GetValue<int>(SettingHelper.START_PAGE, 0);
            var tags = new[] { "RecomendPage", "CategoryPage", "FavoritePage", "HistoryPage", "SyncPage" };
            if (startIndex <= 0 || startIndex >= tags.Length) return;
            foreach (var obj in navigationView.MenuItems)
            {
                var item = obj as Microsoft.UI.Xaml.Controls.NavigationViewItem;
                if (item != null && item.Tag != null && item.Tag.ToString() == tags[startIndex])
                {
                    navigationView.SelectedItem = item;
                    break;
                }
            }
        }

        private async Task CheckUpdate()
        {
            try
            {
                StoreContext context = StoreContext.GetDefault();
                IReadOnlyList<StorePackageUpdate> updates = await context.GetAppAndOptionalStorePackageUpdatesAsync();

                if (updates.Count > 0)
                {
                    MessageDialog dialog = new MessageDialog("发现新版本，是否前往应用商店更新？", "发现新版本");
                    dialog.Commands.Add(new UICommand("确定", async (cmd) =>
                    {
                        var product = await context.GetStoreProductForCurrentAppAsync();
                        // 打开应用商店
                        var uri = new Uri($"ms-windows-store://pdp?productid={product.Product.StoreId}");
                        await Windows.System.Launcher.LaunchUriAsync(uri);
                    }));
                    dialog.Commands.Add(new UICommand("取消"));
                    await dialog.ShowAsync();

                }

            }
            catch (Exception ex)
            {
                LogHelper.Log("CheckUpdate", LogType.ERROR, ex);
                await Helper.Utils.CheckVersion();
            }


        }
    }
}
