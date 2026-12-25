using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Collections.ObjectModel;
using AllLive.UWP.Helper;

namespace AllLive.UWP.ViewModels
{
    public class RecomendVM : BaseViewModel
    {
        public RecomendVM()
        {
            List<RecomendItemVM> ls = new List<RecomendItemVM>();
            foreach (var item in MainVM.OrderedSites())
            {
                ls.Add(new RecomendItemVM(item));
            }
            Items = ls;
        }

        private List<RecomendItemVM> items;
        public List<RecomendItemVM> Items
        {
            get { return items; }
            set { items = value; DoPropertyChanged("Items"); }
        }

        /// <summary>平台顺序变更后即时重排 tab，保留已加载列表。</summary>
        public void ReorderSites()
        {
            var ordered = MainVM.OrderedSites()
                .Select(site => Items.FirstOrDefault(i => i.site == site))
                .Where(i => i != null)
                .ToList();
            if (!ordered.SequenceEqual(Items))
            {
                Items = ordered;
            }
        }


    }
    public class RecomendItemVM : BaseViewModel
    {
        public readonly Site site;
        public RecomendItemVM(Site site)
        {
            this.site = site;
            Items = new ObservableCollection<Core.Models.LiveRoomItem>();
        }
        private ObservableCollection<AllLive.Core.Models.LiveRoomItem> _items;
        public ObservableCollection<AllLive.Core.Models.LiveRoomItem> Items
        {
            get { return _items; }
            set { _items = value; DoPropertyChanged("Items"); }
        }
        public async void LoadData()
        {
            if (Loading) return;
            try
            {
                Loading = true;
                CanLoadMore = false;
                IsEmpty = false;
                var result = await site.LiveSite.GetRecommendRooms(Page);
                // 整页一次替换集合，避免逐条 Add 的几十次通知与网格反复测量
                Items = new ObservableCollection<Core.Models.LiveRoomItem>(Items.Concat(result.Rooms));
                IsEmpty = Items.Count == 0;
                CanLoadMore = result.HasMore;
                Page++;
            }
            catch (Exception ex)
            {
                HandleError(ex);
            }
            finally
            {
                Loading = false;
            }
        }

        public override void Refresh()
        {
            if (Loading) return;
            base.Refresh();
            Items.Clear();
            LoadData();
        }

        public override void LoadMore()
        {
            base.LoadMore();
            LoadData();
        }
    }
}
