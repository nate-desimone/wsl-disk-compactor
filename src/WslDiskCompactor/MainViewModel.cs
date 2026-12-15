// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Wpf.Ui.Controls;
using WslDiskCompactor.Core;

namespace WslDiskCompactor
{
    internal sealed class DistroItem
    {
        public DistroItem(WslDistro distro, bool isRunning)
        {
            Distro = distro;
            StateText = isRunning ? "Running" : "Stopped";
        }

        public WslDistro Distro { get; private set; }
        public string Name { get { return Distro.Name; } }
        public string VhdPath { get { return Distro.VhdPath; } }
        public string SizeText { get { return ByteSize.Format(Distro.VhdBytes); } }
        public string StateText { get; private set; }
    }

    internal sealed class StepItem : ViewModelBase
    {
        private StepState state;

        public StepItem(CompactionStep step)
        {
            Step = step;
            Title = CompactionWorkflow.Describe(step);
        }

        public CompactionStep Step { get; private set; }
        public string Title { get; private set; }

        public StepState State
        {
            get { return state; }
            set
            {
                if (Set(ref state, value))
                {
                    OnPropertyChanged("Glyph");
                }
            }
        }

        public string Glyph
        {
            get
            {
                switch (state)
                {
                    case StepState.Running: return "\u25B6";
                    case StepState.Done: return "\u2713";
                    case StepState.Failed: return "\u2717";
                    case StepState.Skipped: return "\u2013";
                    default: return "\u25CB";
                }
            }
        }
    }

    internal sealed class MainViewModel : ViewModelBase, ICompactionObserver
    {
        private readonly IWslCli wsl = new WslCli();
        private readonly RecoveryJournal journal = new RecoveryJournal(AppPaths.JournalPath);
        private readonly object logLock = new object();
        private string logFile;
        private CancellationTokenSource cancellation;

        private DistroItem selectedDistro;
        private bool isBusy;
        private bool isProgressVisible;
        private bool isProgressIndeterminate;
        private double progressValue;
        private string progressText;
        private bool isStatusOpen;
        private InfoBarSeverity statusSeverity;
        private string statusTitle;
        private string statusMessage;

        public MainViewModel()
        {
            foreach (CompactionStep step in Enum.GetValues(typeof(CompactionStep)))
            {
                Steps.Add(new StepItem(step));
            }
            RefreshCommand = new AsyncRelayCommand(RefreshAsync, () => !IsBusy);
            CompactCommand = new AsyncRelayCommand(CompactAsync, () => !IsBusy && SelectedDistro != null);
            CancelCommand = new AsyncRelayCommand(CancelAsync, () => IsBusy && cancellation != null);
        }

        public ObservableCollection<DistroItem> Distros { get; } = new ObservableCollection<DistroItem>();
        public ObservableCollection<StepItem> Steps { get; } = new ObservableCollection<StepItem>();

        public ICommand RefreshCommand { get; private set; }
        public ICommand CompactCommand { get; private set; }
        public ICommand CancelCommand { get; private set; }

        // Shows a yes/no dialog. Supplied by the window.
        public Func<string, string, Task<bool>> Confirm { get; set; }
        public event Action<string> LogAppended;

        public DistroItem SelectedDistro
        {
            get { return selectedDistro; }
            set { Set(ref selectedDistro, value); }
        }

        public bool IsBusy
        {
            get { return isBusy; }
            private set
            {
                if (Set(ref isBusy, value))
                {
                    OnPropertyChanged("IsNotBusy");
                    CommandManager.InvalidateRequerySuggested();
                }
            }
        }

        public bool IsNotBusy
        {
            get { return !isBusy; }
        }

        public bool IsProgressVisible
        {
            get { return isProgressVisible; }
            private set { Set(ref isProgressVisible, value); }
        }

        public bool IsProgressIndeterminate
        {
            get { return isProgressIndeterminate; }
            private set { Set(ref isProgressIndeterminate, value); }
        }

        public double ProgressValue
        {
            get { return progressValue; }
            private set { Set(ref progressValue, value); }
        }

        public string ProgressText
        {
            get { return progressText; }
            private set { Set(ref progressText, value); }
        }

        public bool IsStatusOpen
        {
            get { return isStatusOpen; }
            set { Set(ref isStatusOpen, value); }
        }

        public InfoBarSeverity StatusSeverity
        {
            get { return statusSeverity; }
            private set { Set(ref statusSeverity, value); }
        }

        public string StatusTitle
        {
            get { return statusTitle; }
            private set { Set(ref statusTitle, value); }
        }

        public string StatusMessage
        {
            get { return statusMessage; }
            private set { Set(ref statusMessage, value); }
        }

        public string LogDirectory
        {
            get { return AppPaths.LogDirectory; }
        }

        public async Task InitializeAsync()
        {
            if (!Elevation.IsElevated())
            {
                ShowStatus(InfoBarSeverity.Warning, "Administrator rights needed",
                    "WSL Disk Compactor must run as administrator to attach disks to WSL. Restart it from an elevated session.");
            }
            await RefreshAsync();
            if (RecoveryService.IsNeeded(journal, await Task.Run(() => WslDistroCatalog.ReadRegistry())))
            {
                await RecoverAsync();
            }
        }

        private async Task RefreshAsync()
        {
            IReadOnlyList<WslDistro> distros = await Task.Run(() => WslDistroCatalog.Load());
            IReadOnlyList<string> running = new string[0];
            try
            {
                running = await wsl.ListRunningAsync(CancellationToken.None);
            }
            catch (Win32Exception e)
            {
                ShowStatus(InfoBarSeverity.Error, "WSL is not available", "wsl.exe could not be started: " + e.Message);
            }

            string selectedName = SelectedDistro == null ? null : SelectedDistro.Name;
            Distros.Clear();
            foreach (WslDistro distro in distros)
            {
                Distros.Add(new DistroItem(distro, running.Contains(distro.Name, StringComparer.OrdinalIgnoreCase)));
            }
            SelectedDistro = Distros.FirstOrDefault(d => d.Name == selectedName) ?? (Distros.Count == 1 ? Distros[0] : null);

            if (Distros.Count == 0)
            {
                ShowStatus(InfoBarSeverity.Informational, "No WSL 2 distros found",
                    "This user account has no WSL 2 distros. If you elevated with a different administrator account, WSL shows that account's distros, not yours.");
            }
        }

        private async Task RecoverAsync()
        {
            bool proceed = Confirm != null && await Confirm("Clean up an interrupted run",
                "A previous run stopped before it finished cleaning up. Clean up now?\n\nThis detaches the disk, removes the temporary helper distro, and shuts down WSL.");
            if (!proceed)
            {
                return;
            }

            BeginRun();
            try
            {
                await RecoveryService.RunAsync(wsl, journal, Log, CancellationToken.None);
                ShowStatus(InfoBarSeverity.Success, "Cleanup finished", "WSL is back in its normal state.");
                await RefreshAsync();
            }
            catch (Exception e) when (IsExpected(e))
            {
                Log(e.Message);
                ShowStatus(InfoBarSeverity.Error, "Cleanup failed", e.Message);
            }
            finally
            {
                EndRun();
            }
        }

        private async Task CompactAsync()
        {
            WslDistro target = SelectedDistro.Distro;
            StringBuilder prompt = new StringBuilder();
            prompt.AppendFormat("Compact {0}?\n\n", target.Name);
            prompt.Append("This shuts down WSL, including every running distro, and keeps it off until the compaction finishes. Save your work in WSL first.");
            if (target.IsDockerDesktop)
            {
                prompt.Append("\n\nDocker Desktop uses this distro. Quit Docker Desktop before you continue.");
            }
            if (Confirm != null && !await Confirm("Compact " + target.Name, prompt.ToString()))
            {
                return;
            }

            BeginRun();
            cancellation = new CancellationTokenSource();
            CommandManager.InvalidateRequerySuggested();
            try
            {
                CompactionWorkflow workflow = new CompactionWorkflow(wsl, new VhdCompactor(), new EmbeddedHelperImage(), journal,
                    this, AppPaths.WorkDirectory, Elevation.IsElevated);
                CompactionResult result = await workflow.RunAsync(target, cancellation.Token);

                string summary = string.Format("{0} went from {1} to {2}. Reclaimed {3}.", target.Name,
                    ByteSize.Format(result.BytesBefore), ByteSize.Format(result.BytesAfter), ByteSize.Format(result.BytesReclaimed));
                Log(summary);
                if (result.Warnings.Count > 0)
                {
                    ShowStatus(InfoBarSeverity.Warning, "Compaction finished with warnings", summary + "\n" + string.Join("\n", result.Warnings));
                }
                else
                {
                    ShowStatus(InfoBarSeverity.Success, "Compaction finished", summary);
                }
            }
            catch (OperationCanceledException)
            {
                Log("Cancelled.");
                ShowStatus(InfoBarSeverity.Warning, "Cancelled", "The run was cancelled and WSL was cleaned up. Nothing was lost; compaction can be repeated at any time.");
            }
            catch (Exception e) when (IsExpected(e))
            {
                Log(e.Message);
                ShowStatus(InfoBarSeverity.Error, "Compaction failed", e.Message);
            }
            catch (Exception e)
            {
                Log(e.ToString());
                ShowStatus(InfoBarSeverity.Error, "Unexpected error", e.Message);
            }
            finally
            {
                cancellation.Dispose();
                cancellation = null;
                EndRun();
                await RefreshAsync();
            }
        }

        private Task CancelAsync()
        {
            CancellationTokenSource source = cancellation;
            if (source != null)
            {
                Log("Cancelling...");
                source.Cancel();
            }
            return Task.FromResult(0);
        }

        private static bool IsExpected(Exception e)
        {
            return e is CompactionException || e is WslCommandException || e is Win32Exception || e is IOException;
        }

        private void BeginRun()
        {
            logFile = AppPaths.NewLogFile();
            foreach (StepItem step in Steps)
            {
                step.State = StepState.Pending;
            }
            IsStatusOpen = false;
            ProgressValue = 0;
            ProgressText = null;
            IsProgressIndeterminate = true;
            IsProgressVisible = true;
            IsBusy = true;
        }

        private void EndRun()
        {
            IsProgressVisible = false;
            IsBusy = false;
        }

        private void ShowStatus(InfoBarSeverity severity, string title, string message)
        {
            StatusSeverity = severity;
            StatusTitle = title;
            StatusMessage = message;
            IsStatusOpen = true;
        }

        // ICompactionObserver. These arrive on worker threads.
        public void StepChanged(CompactionStep step, StepState state)
        {
            OnUi(delegate { Steps.First(s => s.Step == step).State = state; });
        }

        public void Progress(double? percent, string text)
        {
            OnUi(delegate
            {
                IsProgressIndeterminate = !percent.HasValue;
                ProgressValue = percent ?? 0;
                ProgressText = text;
            });
        }

        public void Log(string line)
        {
            string stamped = DateTime.Now.ToString("HH:mm:ss") + "  " + line;
            lock (logLock)
            {
                if (logFile != null)
                {
                    File.AppendAllText(logFile, stamped + Environment.NewLine);
                }
            }
            OnUi(delegate
            {
                Action<string> handler = LogAppended;
                if (handler != null)
                {
                    handler(stamped);
                }
            });
        }

        private static void OnUi(Action action)
        {
            Application.Current.Dispatcher.BeginInvoke(action);
        }
    }
}
