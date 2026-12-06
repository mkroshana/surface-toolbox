using SurfaceToolbox.UI.ViewModels;

namespace SurfaceToolbox.UI.Views
{
    public partial class BatteryPage : System.Windows.Controls.UserControl
    {
        public BatteryPage()
        {
            InitializeComponent();

            // IsVisibleChanged fires both on tab switches and when the main window hides to the tray.
            IsVisibleChanged += (_, _) =>
            {
                if (IsVisible) (DataContext as BatteryViewModel)?.Start();
                else (DataContext as BatteryViewModel)?.Stop();
            };
            Unloaded += (_, _) => (DataContext as BatteryViewModel)?.Stop();
        }
    }
}
