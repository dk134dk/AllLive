using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AllLive.UWP.ViewModels
{
    public  class SearchVM:BaseViewModel
    {
        public SearchVM()
        {
            List<SearchItemVM> ls = new List<SearchItemVM>();
            foreach (var item in MainVM.OrderedSites())
            {
                ls.Add(new SearchItemVM(item));
            }
            Items = ls;
        }

        private List<SearchItemVM> items;
        public List<SearchItemVM> Items
        {
            get { return items; }
            set { items = value; DoPropertyChanged("Items"); }
        }

        /// <summary>平台顺序变更后即时重排 tab，保留已有搜索结果。</summary>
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
    public class SearchItemVM : BaseViewModel
    {
        public readonly Site site;
        public SearchItemVM(Site site)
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
        private string _keyword="";
        public async void LoadData(string keyword)
        {
            if (Loading) return;
            try
            {
                _keyword = keyword;
                Loading = true;
                CanLoadMore = false;
                IsEmpty = false;
                var result = await site.LiveSite.Search(keyword, Page);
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
            LoadData(_keyword);
        }

        public override void LoadMore()
        {
            base.LoadMore();
            LoadData(_keyword);
        }
    }
}
