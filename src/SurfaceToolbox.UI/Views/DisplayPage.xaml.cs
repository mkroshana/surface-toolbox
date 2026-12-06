using SurfaceToolbox.UI.ViewModels;

namespace SurfaceToolbox.UI.Views
{
    public partial class DisplayPage : System.Windows.Controls.UserControl
    {
        public DisplayPage()
        {
            InitializeComponent();

            // Poll the display only while this page is visible (pauses when hidden to tray too).
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) (DataContext as DisplayViewModel)?.Start();
                else (DataContext as DisplayViewModel)?.Stop();
            };
            Unloaded += (_, _) => (DataContext as DisplayViewModel)?.Stop();
        }
    }
}
