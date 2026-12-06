using SurfaceToolbox.UI.ViewModels;

namespace SurfaceToolbox.UI.Views
{
    public partial class HistoryPage : System.Windows.Controls.UserControl
    {
        public HistoryPage()
        {
            InitializeComponent();

            // Readings are recorded all the time; redraw charts only while the page is visible.
            IsVisibleChanged += (_, _) => (DataContext as HistoryViewModel)?.SetVisible(IsVisible);
            Unloaded += (_, _) => (DataContext as HistoryViewModel)?.SetVisible(false);
        }
    }
}
