// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WslDiskCompactor.Core
{
    internal enum CompactionStep
    {
        Preflight,
        ShutdownWsl,
        StartHelper,
        AttachDisk,
        CheckFilesystem,
        ZeroFreeSpace,
        VerifyFilesystem,
        Detach,
        CompactDisk,
    }

    internal enum StepState
    {
        Pending,
        Running,
        Done,
        Failed,
        Skipped,
    }

    internal interface ICompactionObserver
    {
        void StepChanged(CompactionStep step, StepState state);
        // percent is null when the step cannot report progress.
        void Progress(double? percent, string text);
        void Log(string line);
    }

    internal interface IHelperImageSource
    {
        // Throws a CompactionException if this build has no helper image for the current machine.
        void EnsureAvailable();
        void CopyTo(string path);
    }

    internal sealed class CompactionResult
    {
        public CompactionResult()
        {
            Warnings = new List<string>();
        }

        public long BytesBefore { get; set; }
        public long BytesAfter { get; set; }
        public List<string> Warnings { get; private set; }

        public long BytesReclaimed
        {
            get { return Math.Max(0, BytesBefore - BytesAfter); }
        }
    }

    // Registers a tiny helper distro, attaches the target's VHDX to it, runs zerofree on the raw device, tears
    // everything down, and then compacts the detached VHDX so the zeroed blocks are returned to Windows.
    internal sealed class CompactionWorkflow
    {
        private static readonly TimeSpan DiskAppearTimeout = TimeSpan.FromSeconds(30);
        private static readonly TimeSpan UnlockTimeout = TimeSpan.FromSeconds(60);

        private readonly IWslCli wsl;
        private readonly IVhdCompactor vhd;
        private readonly IHelperImageSource helperImage;
        private readonly RecoveryJournal journal;
        private readonly ICompactionObserver observer;
        private readonly string workDirectory;
        private readonly Func<bool> isElevated;
        private readonly HashSet<CompactionStep> started = new HashSet<CompactionStep>();

        public CompactionWorkflow(IWslCli wsl, IVhdCompactor vhd, IHelperImageSource helperImage, RecoveryJournal journal,
            ICompactionObserver observer, string workDirectory, Func<bool> isElevated)
        {
            this.wsl = wsl;
            this.vhd = vhd;
            this.helperImage = helperImage;
            this.journal = journal;
            this.observer = observer;
            this.workDirectory = workDirectory;
            this.isElevated = isElevated;
        }

        public static string Describe(CompactionStep step)
        {
            switch (step)
            {
                case CompactionStep.Preflight: return "Check prerequisites";
                case CompactionStep.ShutdownWsl: return "Shut down WSL";
                case CompactionStep.StartHelper: return "Start the helper distro";
                case CompactionStep.AttachDisk: return "Attach the virtual disk";
                case CompactionStep.CheckFilesystem: return "Check the filesystem";
                case CompactionStep.ZeroFreeSpace: return "Zero the free space";
                case CompactionStep.VerifyFilesystem: return "Verify the filesystem";
                case CompactionStep.Detach: return "Detach the disk and clean up";
                case CompactionStep.CompactDisk: return "Compact the virtual disk";
                default: return step.ToString();
            }
        }

        public async Task<CompactionResult> RunAsync(WslDistro target, CancellationToken cancellationToken)
        {
            started.Clear();
            CompactionResult result = new CompactionResult();
            string helper = WslDistroCatalog.HelperName;
            string runDirectory = Path.Combine(workDirectory, DateTime.UtcNow.ToString("yyyyMMdd-HHmmss"));
            long virtualSize = 0;
            string device = null;
            bool helperImported = false;
            bool diskMounted = false;
            bool stateChanged = false;
            IDisposable keepAlive = null;
            List<string> cleanupErrors = new List<string>();

            try
            {
                await Step(CompactionStep.Preflight, async delegate
                {
                    CheckPrerequisites(target);
                    helperImage.EnsureAvailable();
                    await wsl.EnsureMountSupportAsync(cancellationToken).ConfigureAwait(false);
                    result.BytesBefore = new FileInfo(target.VhdPath).Length;
                }).ConfigureAwait(false);

                stateChanged = true;
                await Step(CompactionStep.ShutdownWsl, async delegate
                {
                    // One shutdown detaches every VHDX, so the new disk is the only one that appears later.
                    await wsl.ShutdownAsync(cancellationToken).ConfigureAwait(false);
                    await vhd.WaitUntilClosedAsync(target.VhdPath, UnlockTimeout, cancellationToken).ConfigureAwait(false);
                    virtualSize = vhd.GetVirtualSize(target.VhdPath);
                    observer.Log(string.Format("{0}: {1} on disk, {2} virtual size", target.Name, ByteSize.Format(result.BytesBefore), ByteSize.Format(virtualSize)));
                }).ConfigureAwait(false);

                IDictionary<string, long> disksBefore = null;
                await Step(CompactionStep.StartHelper, async delegate
                {
                    Directory.CreateDirectory(runDirectory);
                    string tarPath = Path.Combine(runDirectory, "helper.tar.gz");
                    string installDirectory = Path.Combine(runDirectory, "distro");
                    Directory.CreateDirectory(installDirectory);
                    helperImage.CopyTo(tarPath);

                    journal.Save(new RecoveryRecord { HelperName = helper, WorkDirectory = runDirectory, StartedUtc = DateTime.UtcNow });
                    await wsl.ImportAsync(helper, installDirectory, tarPath, cancellationToken).ConfigureAwait(false);
                    helperImported = true;
                    keepAlive = wsl.StartKeepAlive(helper);
                    disksBefore = await ReadDisksAsync(helper, 3, cancellationToken).ConfigureAwait(false);
                }).ConfigureAwait(false);

                await Step(CompactionStep.AttachDisk, async delegate
                {
                    journal.Save(new RecoveryRecord { HelperName = helper, WorkDirectory = runDirectory, VhdPath = target.VhdPath, StartedUtc = DateTime.UtcNow });
                    // Set first: a mount that fails half way still needs the unmount.
                    diskMounted = true;
                    await wsl.MountVhdAsync(target.VhdPath, cancellationToken).ConfigureAwait(false);

                    DateTime deadline = DateTime.UtcNow + DiskAppearTimeout;
                    while (device == null)
                    {
                        IDictionary<string, long> after = await ReadDisksAsync(helper, 1, cancellationToken).ConfigureAwait(false);
                        device = GuestTools.FindNewDisk(disksBefore, after, virtualSize);
                        if (device == null)
                        {
                            if (DateTime.UtcNow >= deadline)
                            {
                                throw new CompactionException("The attached disk did not appear in the helper distro.");
                            }
                            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
                        }
                    }
                    device = "/dev/" + device;
                    observer.Log("Attached as " + device);
                }).ConfigureAwait(false);

                await Step(CompactionStep.CheckFilesystem, async delegate
                {
                    ProcessResult info = await wsl.RunAsync(helper, new[] { GuestTools.Dumpe2fs, "-h", device }, null, cancellationToken).ConfigureAwait(false);
                    FilesystemInfo filesystem = info.ExitCode == 0 ? GuestTools.ParseDumpe2fs(info.Lines) : null;
                    if (filesystem == null)
                    {
                        throw new CompactionException(target.Name + " does not hold an ext2, ext3 or ext4 filesystem that zerofree can process." + Environment.NewLine + info.Text);
                    }
                    observer.Log(string.Format("Filesystem is {0}, {1} free of {2}", filesystem.State, ByteSize.Format(filesystem.FreeBytes), ByteSize.Format(filesystem.TotalBytes)));

                    // Zeroing with stale free-block bitmaps would destroy data, so repair first. Preen mode stays quiet unless something is wrong.
                    ProcessResult fsck = await wsl.RunAsync(helper, new[] { GuestTools.E2fsck, "-f", "-p", device }, observer.Log, cancellationToken).ConfigureAwait(false);
                    if (!GuestTools.IsFsckSuccess(fsck.ExitCode))
                    {
                        throw new CompactionException(string.Format(
                            "e2fsck found problems it could not fix automatically (exit code {0}). The disk was not changed. Repair {1} from inside WSL, then try again.", fsck.ExitCode, target.Name));
                    }
                }).ConfigureAwait(false);

                await Step(CompactionStep.ZeroFreeSpace, async delegate
                {
                    int lastWholePercent = -1;
                    ProcessResult zerofree = await wsl.RunAsync(helper, new[] { GuestTools.Zerofree, "-v", device }, delegate (string line)
                    {
                        double percent;
                        if (GuestTools.TryParsePercent(line, out percent))
                        {
                            if ((int)percent != lastWholePercent)
                            {
                                lastWholePercent = (int)percent;
                                observer.Progress(percent, "Zeroing free space");
                            }
                        }
                        else
                        {
                            observer.Log(line);
                        }
                    }, cancellationToken).ConfigureAwait(false);
                    if (zerofree.ExitCode != 0)
                    {
                        throw new CompactionException("zerofree failed with exit code " + zerofree.ExitCode + ".");
                    }
                }).ConfigureAwait(false);

                await Step(CompactionStep.VerifyFilesystem, async delegate
                {
                    ProcessResult fsck = await wsl.RunAsync(helper, new[] { GuestTools.E2fsck, "-f", "-n", device }, observer.Log, cancellationToken).ConfigureAwait(false);
                    if (fsck.ExitCode != 0)
                    {
                        result.Warnings.Add(string.Format("e2fsck reported problems after zeroing (exit code {0}). Run e2fsck on {1} from inside WSL.", fsck.ExitCode, target.Name));
                    }
                }).ConfigureAwait(false);
            }
            catch
            {
                SkipUnstartedSteps();
                throw;
            }
            finally
            {
                if (stateChanged)
                {
                    await TearDownAsync(helper, target.VhdPath, runDirectory, helperImported, diskMounted, keepAlive, cleanupErrors).ConfigureAwait(false);
                }
                else
                {
                    observer.StepChanged(CompactionStep.Detach, StepState.Skipped);
                }
            }

            if (cleanupErrors.Count > 0)
            {
                SkipUnstartedSteps();
                throw new CompactionException("WSL could not be cleaned up: " + string.Join(" ", cleanupErrors)
                    + " Restart the app to repair it.");
            }

            await Step(CompactionStep.CompactDisk, async delegate
            {
                await vhd.WaitUntilClosedAsync(target.VhdPath, UnlockTimeout, cancellationToken).ConfigureAwait(false);
                // CompactVirtualDisk progress stalls for minutes and looks like a hang, so the bar stays indeterminate.
                observer.Progress(null, "Compacting " + target.VhdPath);
                await vhd.CompactAsync(target.VhdPath, cancellationToken).ConfigureAwait(false);
                result.BytesAfter = new FileInfo(target.VhdPath).Length;
            }).ConfigureAwait(false);

            return result;
        }

        private void CheckPrerequisites(WslDistro target)
        {
            if (!isElevated())
            {
                throw new CompactionException("Administrator rights are required to attach a disk to WSL. Restart the app as administrator.");
            }
            if (journal.Exists)
            {
                throw new CompactionException("A previous run did not finish cleaning up. Restart the app to repair it.");
            }
            if (!File.Exists(target.VhdPath))
            {
                throw new CompactionException("The virtual disk " + target.VhdPath + " does not exist.");
            }

            FileAttributes attributes = File.GetAttributes(target.VhdPath);
            if ((attributes & FileAttributes.SparseFile) != 0)
            {
                throw new CompactionException(target.Name + " uses a sparse VHDX, which WSL already shrinks by itself and Windows cannot compact. To compact it anyway, run \"wsl --manage "
                    + target.Name + " --set-sparse false\" first.");
            }
            if ((attributes & (FileAttributes.Compressed | FileAttributes.Encrypted)) != 0)
            {
                throw new CompactionException("NTFS compression or encryption is turned on for " + target.VhdPath + ", and Windows cannot compact a virtual disk like that.");
            }
        }

        private async Task Step(CompactionStep step, Func<Task> body)
        {
            started.Add(step);
            observer.StepChanged(step, StepState.Running);
            observer.Progress(null, Describe(step));
            try
            {
                await body().ConfigureAwait(false);
            }
            catch
            {
                observer.StepChanged(step, StepState.Failed);
                throw;
            }
            observer.StepChanged(step, StepState.Done);
        }

        private void SkipUnstartedSteps()
        {
            foreach (CompactionStep step in Enum.GetValues(typeof(CompactionStep)))
            {
                // Detach is decided by the finally block.
                if (step != CompactionStep.Detach && !started.Contains(step))
                {
                    observer.StepChanged(step, StepState.Skipped);
                }
            }
        }

        private async Task<IDictionary<string, long>> ReadDisksAsync(string helper, int attempts, CancellationToken cancellationToken)
        {
            ProcessResult result = null;
            for (int attempt = 1; attempt <= attempts; attempt++)
            {
                result = await wsl.RunAsync(helper, new[] { GuestTools.Cat, "/proc/partitions" }, null, cancellationToken).ConfigureAwait(false);
                if (result.ExitCode == 0)
                {
                    return GuestTools.ParseDisks(result.Lines);
                }
                await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
            }
            throw new CompactionException("Could not list the disks in the helper distro." + Environment.NewLine + result.Text);
        }

        // Never throws. Failures are collected in errors, because this runs while another exception may be in flight.
        private async Task TearDownAsync(string helper, string vhdPath, string runDirectory, bool helperImported, bool diskMounted,
            IDisposable keepAlive, List<string> errors)
        {
            started.Add(CompactionStep.Detach);
            observer.StepChanged(CompactionStep.Detach, StepState.Running);
            observer.Progress(null, Describe(CompactionStep.Detach));

            if (keepAlive != null)
            {
                keepAlive.Dispose();
            }

            if (helperImported)
            {
                await TryAsync("stop " + helper, () => wsl.TerminateAsync(helper, CancellationToken.None), false, errors).ConfigureAwait(false);
            }
            if (diskMounted)
            {
                // The shutdown below detaches the disk anyway, so a failure here is only logged.
                await TryAsync("detach " + vhdPath, () => wsl.UnmountVhdAsync(vhdPath, CancellationToken.None), false, errors).ConfigureAwait(false);
            }
            if (helperImported)
            {
                await TryAsync("unregister " + helper, () => wsl.UnregisterAsync(helper, CancellationToken.None), true, errors).ConfigureAwait(false);
            }
            await TryAsync("shut down WSL", () => wsl.ShutdownAsync(CancellationToken.None), true, errors).ConfigureAwait(false);

            if (errors.Count == 0)
            {
                RecoveryService.TryDeleteDirectory(runDirectory);
                journal.Delete();
            }
            observer.StepChanged(CompactionStep.Detach, errors.Count == 0 ? StepState.Done : StepState.Failed);
        }

        private async Task TryAsync(string description, Func<Task> action, bool critical, List<string> errors)
        {
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (Exception e)
            {
                observer.Log("Could not " + description + ": " + e.Message);
                if (critical)
                {
                    errors.Add("Could not " + description + ".");
                }
            }
        }
    }
}
