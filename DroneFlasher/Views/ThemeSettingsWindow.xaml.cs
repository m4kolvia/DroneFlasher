using DroneFlasher.Helpers;
using DroneFlasher.Services.Notifications;
using DroneFlasher.ViewModels;
using Microsoft.Win32;
using System.Windows;
using System.Windows.Input;

namespace DroneFlasher.Views
{
    public partial class ThemeSettingsWindow : Window
    {
        public ThemeSettingsWindow(MainWindow mainWindow, SoundNotificationService sounds)
        {
            InitializeComponent();

            Owner = mainWindow;
            Resources.MergedDictionaries.Add(mainWindow.Resources);

            DataContext = new ThemeViewModel(
                applyThemeAction: themeKey =>
                    ThemeManager.ApplyTheme(mainWindow, themeKey),

                applyBackgroundAction: (imagePath, opacity) =>
                    ThemeManager.SetBackgroundImage(mainWindow, imagePath, opacity),

                openFileDialogFunc: () =>
                {
                    var dlg = new OpenFileDialog
                    {
                        Title = "Оберіть фонове зображення",
                        Filter = "Зображення (*.jpg;*.jpeg;*.png)|*.jpg;*.jpeg;*.png",
                        CheckFileExists = true,
                        Multiselect = false
                    };

                    return dlg.ShowDialog() == true ? dlg.FileName : null;
                },

                showErrorAction: (title, message) =>
                    MessageBox.Show(
                        this,
                        message,
                        title,
                        MessageBoxButton.OK,
                        MessageBoxImage.Error)
            );

            SoundsCard.DataContext = new SoundSettingsViewModel(
                sounds,
                pickFile: () =>
                {
                    var dlg = new OpenFileDialog
                    {
                        Title = "Оберіть звук сповіщення",
                        Filter = SoundNotificationService.FileDialogFilter,
                        CheckFileExists = true
                    };
                    return dlg.ShowDialog(this) == true ? dlg.FileName : null;
                },
                showError: (title, message) =>
                    MessageBox.Show(this, message, title, MessageBoxButton.OK, MessageBoxImage.Warning));
        }

        private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed)
                DragMove();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}