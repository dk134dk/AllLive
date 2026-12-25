using AllLive.Core.Interface;
using AllLive.Core.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace AllLive.UWP.ViewModels
{
    public class CategoryDetailVM:BaseViewModel
    {
        public CategoryDetailVM()
        {
            Items = new ObservableCollection<Core.Models.LiveRoomItem>();
        }

        private ObservableCollection<AllLive.Core.Models.LiveRoomItem> _items;
        public ObservableCollection<AllLive.Core.Models.LiveRoomItem> Items
        {
            get { return _items; }
            set { _items = value; DoPropertyChanged("Items"); }
        }

        
        private ILiveSite _site;
        public ILiveSite Site
        {
            get { return _site; }
            set { _site = value; }
        }
        private LiveSubCategory _category;
        public LiveSubCategory Category
        {
            get { return _category; }
            set { _category = value; }
        }

        public async void LoadData(ILiveSite site, LiveSubCategory category)
        {
            if (Loading) return;
            try
            {
                Site = site;
                Category = category;
                Loading = true;
                CanLoadMore = false;
                IsEmpty = false;
                var result = await site.GetCategoryRooms(category, Page);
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
            LoadData(_site, _category);
        }

        public override void LoadMore()
        {
            base.LoadMore();
            LoadData(_site, _category);
        }
    }
}
