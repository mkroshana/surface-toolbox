using System;
using System.ComponentModel;
using System.Threading.Tasks;
using SurfaceToolbox.UI.Services;

namespace SurfaceToolbox.UI.ViewModels
{
    /// <summary>Backs the Settings page. For now that is one thing: whether the app starts when you sign in.</summary>
    public class SettingsViewModel : INotifyPropertyChanged
    {
        private readonly AutostartService _autostart;
        private readonly string _executablePath;
        private bool _startWithWindows;
        private bool _isBusy;
        private string _startupStatus = string.Empty;

        public event PropertyChangedEventHandler? PropertyChanged;

        public SettingsViewModel(AutostartService? autostart = null, string? executablePath = null)
        {
            _autostart = autostart ?? new AutostartService();
            _executablePath = executablePath ?? Environment.ProcessPath ?? string.Empty;
            // The state is read when the page is first shown (Refresh), not here, so opening the
            // app does not pay for a Task Scheduler query nobody asked for.
        }

        /// <summary>Whether the sign-in task exists. Setting it creates or removes the task off the UI thread.</summary>
        public bool StartWithWindows
        {
            get => _startWithWindows;
            set
            {
                if (value == _startWithWindows || _isBusy) return;
                _isBusy = true;
                StartupStatus = value ? "Enabling startup task..." : "Disabling startup task...";
                _ = Task.Run(() =>
                {
                    bool ok = value ? _autostart.Enable(_executablePath, out string error) : _autostart.Disable(out error);
                    string? command = _autostart.GetRegisteredCommand();
                    Dispatch(() =>
                    {
                        _isBusy = false;
                        ApplyState(command);
                        if (!ok)
                            StartupStatus = $"Could not change the startup setting: {error}";
                    });
                });
            }
        }

        public string StartupStatus
        {
            get => _startupStatus;
            private set { _startupStatus = value; Raise(nameof(StartupStatus)); }
        }

        /// <summary>Re-reads the real state from Task Scheduler off the UI thread, so the switch never freezes or guesses.</summary>
        public void Refresh()
        {
            _ = Task.Run(() =>
            {
                string? command = _autostart.GetRegisteredCommand();
                Dispatch(() => ApplyState(command));
            });
        }

        private void ApplyState(string? command)
        {
            _startWithWindows = command != null;
            Raise(nameof(StartWithWindows));

            if (command == null)
                StartupStatus = "Off. The app starts only when you open it.";
            else if (command.Length == 0 || string.Equals(command, _executablePath, StringComparison.OrdinalIgnoreCase))
                StartupStatus = "On. The app starts in the tray when you sign in.";
            else
                StartupStatus = $"On, but for a different copy of the app: {command}. Turn it off and on again to use this copy.";
        }

        private static void Dispatch(Action action)
        {
            var dispatcher = System.Windows.Application.Current?.Dispatcher;
            if (dispatcher != null && !dispatcher.CheckAccess())
                dispatcher.InvokeAsync(action);
            else
                action();
        }

        private void Raise(string propertyName) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}
