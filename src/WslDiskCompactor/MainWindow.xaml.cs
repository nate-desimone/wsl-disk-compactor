// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace WslDiskCompactor
{
    public partial class MainWindow : FluentWindow
    {
        // DWMWA_USE_IMMERSIVE_DARK_MODE is 20 on Windows 10 20H1 and later, 19 before that.
        private const int DwmwaUseImmersiveDarkMode = 20;
        private const int DwmwaUseImmersiveDarkModeOld = 19;
        // Without this, Windows 11 paints Mica behind the caption area.
        private const int DwmwaSystemBackdropType = 38;
        private const int DwmsbtNone = 1;

        private static readonly Uri IconUri = new Uri("pack://application:,,,/Assets/WslDiskCompactor.ico");

        private readonly MainViewModel viewModel = new MainViewModel();

        [DllImport("dwmapi.dll", PreserveSig = true)]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int valueSize);

        public MainWindow()
        {
            InitializeComponent();
            DataContext = viewModel;
            viewModel.Confirm = ConfirmAsync;
            viewModel.LogAppended += OnLogAppended;

            ApplicationThemeManager.Changed += OnApplicationThemeChanged;
            Closed += delegate { ApplicationThemeManager.Changed -= OnApplicationThemeChanged; };
        }

        private void Window_SourceInitialized(object sender, EventArgs e)
        {
            SystemThemeWatcher.Watch(this, WindowBackdropType.None, true);
            SetTitleBarTheme(IsDarkTheme());
            SetTitleBarIcon(VisualTreeHelper.GetDpi(this));
        }

        protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
        {
            base.OnDpiChanged(oldDpi, newDpi);
            SetTitleBarIcon(newDpi);
        }

        // The title bar draws its icon 16 DIPs tall. Use the frame drawn for that many pixels instead of shrinking the 256 px one.
        private void SetTitleBarIcon(DpiScale dpi)
        {
            int pixels = (int)Math.Round(16 * dpi.DpiScaleY);
            BitmapDecoder icon = BitmapDecoder.Create(IconUri, BitmapCreateOptions.None, BitmapCacheOption.OnLoad);
            TitleBarIcon.Source = icon.Frames.Where(f => f.PixelHeight >= pixels).OrderBy(f => f.PixelHeight).First();
        }

        private async void Window_Loaded(object sender, RoutedEventArgs e)
        {
            await viewModel.InitializeAsync();
        }

        private void Window_Closing(object sender, CancelEventArgs e)
        {
            // Leaving mid-run would strand the helper distro and the attached disk until the next launch.
            if (viewModel.IsBusy)
            {
                e.Cancel = true;
                System.Windows.MessageBox.Show(this, "A run is in progress. Press Cancel and wait for the cleanup to finish before you close the app.",
                    App.Caption, System.Windows.MessageBoxButton.OK, MessageBoxImage.Information);
            }
        }

        private void OnLogAppended(string line)
        {
            LogBox.AppendText(line + Environment.NewLine);
            LogBox.ScrollToEnd();
        }

        private void OpenLogFolder_Click(object sender, RoutedEventArgs e)
        {
            Directory.CreateDirectory(viewModel.LogDirectory);
            Process.Start("explorer.exe", "\"" + viewModel.LogDirectory + "\"");
        }

        private async Task<bool> ConfirmAsync(string title, string message)
        {
            Wpf.Ui.Controls.MessageBox dialog = new Wpf.Ui.Controls.MessageBox
            {
                Title = title,
                Content = message,
                PrimaryButtonText = "Yes",
                CloseButtonText = "No",
                Owner = this,
            };
            Wpf.Ui.Controls.MessageBoxResult result = await dialog.ShowDialogAsync();
            return result == Wpf.Ui.Controls.MessageBoxResult.Primary;
        }

        private void OnApplicationThemeChanged(ApplicationTheme currentApplicationTheme, Color systemAccent)
        {
            Dispatcher.Invoke(delegate { SetTitleBarTheme(IsDarkTheme()); });
        }

        private static bool IsDarkTheme()
        {
            ApplicationTheme theme = ApplicationThemeManager.GetAppTheme();
            if (theme == ApplicationTheme.HighContrast)
            {
                Color window = SystemColors.WindowColor;
                return ((0.299 * window.R) + (0.587 * window.G) + (0.114 * window.B)) / 255.0 < 0.5;
            }
            return theme == ApplicationTheme.Dark;
        }

        private void SetTitleBarTheme(bool dark)
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            if (hwnd == IntPtr.Zero)
            {
                return;
            }
            int useDark = dark ? 1 : 0;
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref useDark, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeOld, ref useDark, sizeof(int));
            }
            int noBackdrop = DwmsbtNone;
            DwmSetWindowAttribute(hwnd, DwmwaSystemBackdropType, ref noBackdrop, sizeof(int));
        }
    }
}
