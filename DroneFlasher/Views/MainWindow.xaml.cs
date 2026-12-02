using DroneFlasher.Helpers;
using DroneFlasher.Services.Notifications;
using DroneFlasher.ViewModels;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DroneFlasher.Views
{
    public partial class MainWindow : Window
    {
        private readonly SoundNotificationService _sounds;

        public MainWindow(MainViewModel viewModel, SoundNotificationService sounds)
        {
            _sounds = sounds;
            InitializeComponent();

            DataContext = viewModel;

            ThemeManager.LoadSettings(this);

            Loaded += async (_, _) => await viewModel.InitializeAsync();
        }

        private void TitleBar_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ChangedButton == MouseButton.Left)
                DragMove();
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        }

        private void AutoFlashCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.IsAutoFlashEnabled = true;
                e.Handled = true;
            }
        }
        private void ManualFlashCard_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (DataContext is MainViewModel vm)
            {
                vm.IsAutoFlashEnabled = false;
                e.Handled = true;
            }
        }

        private void SettingsButton_Click(
            object sender,
            RoutedEventArgs e)
        {
            var settingsWindow = new ThemeSettingsWindow(this, _sounds);
            settingsWindow.ShowDialog();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();
    }
}