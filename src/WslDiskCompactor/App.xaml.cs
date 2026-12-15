// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System.Windows;
using System.Windows.Threading;

namespace WslDiskCompactor
{
    public partial class App : Application
    {
        internal const string Caption = "WSL Disk Compactor";

        private void Application_Startup(object sender, StartupEventArgs e)
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            Wpf.Ui.Appearance.ApplicationThemeManager.ApplySystemTheme();
            new MainWindow().Show();
        }

        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            MessageBox.Show(e.Exception.ToString(), Caption, MessageBoxButton.OK, MessageBoxImage.Error);
            e.Handled = true;
            Shutdown(1);
        }
    }
}
