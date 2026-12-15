// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using WslDiskCompactor.Core;
using Xunit;

namespace WslDiskCompactor.Tests
{
    internal sealed class FakeWsl : IWslCli
    {
        public const long DiskBytes = 4096L * 1024;

        private readonly List<string> calls;

        public FakeWsl(List<string> calls)
        {
            this.calls = calls;
            ExitCodes = new Dictionary<string, int>();
        }

        // Names a call that throws: Import, Mount, Unmount, Unregister, Terminate.
        public string FailOn { get; set; }
        // Keys: dumpe2fs, e2fsck-p, e2fsck-n, zerofree.
        public Dictionary<string, int> ExitCodes { get; private set; }
        public Func<CancellationToken, Task> OnZerofree { get; set; }
        private bool mounted;

        public Task EnsureMountSupportAsync(CancellationToken cancellationToken)
        {
            return Record("Version");
        }

        public Task<IReadOnlyList<string>> ListRunningAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult<IReadOnlyList<string>>(new string[0]);
        }

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            mounted = false;
            return Record("Shutdown");
        }

        public Task TerminateAsync(string distro, CancellationToken cancellationToken)
        {
            return Record("Terminate");
        }

        public Task ImportAsync(string distro, string installDirectory, string tarPath, CancellationToken cancellationToken)
        {
            return Record("Import");
        }

        public Task UnregisterAsync(string distro, CancellationToken cancellationToken)
        {
            return Record("Unregister");
        }

        public Task MountVhdAsync(string vhdPath, CancellationToken cancellationToken)
        {
            if (FailOn != "Mount")
            {
                mounted = true;
            }
            return Record("Mount");
        }

        public Task UnmountVhdAsync(string vhdPath, CancellationToken cancellationToken)
        {
            mounted = false;
            return Record("Unmount");
        }

        public IDisposable StartKeepAlive(string distro)
        {
            calls.Add("KeepAlive");
            return new Stopper(calls);
        }

        public async Task<ProcessResult> RunAsync(string distro, IReadOnlyList<string> command, Action<string> onLine, CancellationToken cancellationToken)
        {
            string tool = command[0];
            if (tool == GuestTools.Cat)
            {
                List<string> lines = new List<string> { "major minor  #blocks  name", "   8        0     740272 sda" };
                if (mounted)
                {
                    lines.Add(string.Format("   8       64 {0} sde", DiskBytes / 1024));
                }
                return new ProcessResult(0, lines);
            }
            if (tool == GuestTools.Dumpe2fs)
            {
                calls.Add("Dumpe2fs " + command[2]);
                int code = ExitCode("dumpe2fs");
                return new ProcessResult(code, code == 0
                    ? new[] { "Filesystem state: clean", "Block count: 4096", "Free blocks: 3000", "Block size: 1024" }
                    : new[] { "dumpe2fs: Bad magic number in super-block" });
            }
            if (tool == GuestTools.E2fsck)
            {
                string mode = command[2];
                calls.Add("E2fsck " + mode);
                return new ProcessResult(ExitCode(mode == "-p" ? "e2fsck-p" : "e2fsck-n"), new string[0]);
            }
            if (tool == GuestTools.Zerofree)
            {
                calls.Add("Zerofree");
                foreach (string line in new[] { "  1.0%", " 50.0%", "100.0%" })
                {
                    onLine(line);
                }
                if (OnZerofree != null)
                {
                    await OnZerofree(cancellationToken);
                }
                return new ProcessResult(ExitCode("zerofree"), new string[0]);
            }
            throw new InvalidOperationException("Unexpected guest command " + tool);
        }

        private int ExitCode(string key)
        {
            int code;
            return ExitCodes.TryGetValue(key, out code) ? code : 0;
        }

        private Task Record(string name)
        {
            // Mount is recorded as one call: the argument is always the same VHDX.
            calls.Add(name);
            if (FailOn == name)
            {
                throw new WslCommandException(name + " failed");
            }
            return Task.FromResult(0);
        }

        private sealed class Stopper : IDisposable
        {
            private readonly List<string> calls;

            public Stopper(List<string> calls)
            {
                this.calls = calls;
            }

            public void Dispose()
            {
                calls.Add("KeepAliveStop");
            }
        }
    }

    internal sealed class FakeVhd : IVhdCompactor
    {
        private readonly List<string> calls;

        public FakeVhd(List<string> calls)
        {
            this.calls = calls;
        }

        public long GetVirtualSize(string path)
        {
            return FakeWsl.DiskBytes;
        }

        public Task WaitUntilClosedAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
        {
            calls.Add("WaitClosed");
            return Task.FromResult(0);
        }

        public Task CompactAsync(string path, CancellationToken cancellationToken)
        {
            calls.Add("Compact");
            using (FileStream stream = new FileStream(path, FileMode.Open))
            {
                stream.SetLength(400);
            }
            return Task.FromResult(0);
        }
    }

    internal sealed class FakeHelperImage : IHelperImageSource
    {
        private readonly List<string> calls;
        private readonly bool available;

        public FakeHelperImage(List<string> calls, bool available = true)
        {
            this.calls = calls;
            this.available = available;
        }

        public void EnsureAvailable()
        {
            if (!available)
            {
                throw new CompactionException("no helper image");
            }
        }

        public void CopyTo(string path)
        {
            calls.Add("CopyHelper");
            File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
        }
    }

    internal sealed class RecordingObserver : ICompactionObserver
    {
        public Dictionary<CompactionStep, StepState> States = new Dictionary<CompactionStep, StepState>();
        public List<string> Logs = new List<string>();
        public List<double?> Percents = new List<double?>();

        public void StepChanged(CompactionStep step, StepState state)
        {
            States[step] = state;
        }

        public void Progress(double? percent, string text)
        {
            Percents.Add(percent);
        }

        public void Log(string line)
        {
            Logs.Add(line);
        }
    }

    internal sealed class Harness : IDisposable
    {
        public Harness()
        {
            Directory = Path.Combine(Path.GetTempPath(), "wdc-tests-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(Directory);
            VhdPath = Path.Combine(Directory, "ext4.vhdx");
            File.WriteAllBytes(VhdPath, new byte[1000]);

            Calls = new List<string>();
            Wsl = new FakeWsl(Calls);
            Journal = new RecoveryJournal(Path.Combine(Directory, "pending.json"));
            Observer = new RecordingObserver();
            Elevated = true;
            HelperImageAvailable = true;
            Target = new WslDistro { Name = "Test", VhdPath = VhdPath, VhdBytes = 1000 };
        }

        public string Directory { get; private set; }
        public string VhdPath { get; private set; }
        public List<string> Calls { get; private set; }
        public FakeWsl Wsl { get; private set; }
        public RecoveryJournal Journal { get; private set; }
        public RecordingObserver Observer { get; private set; }
        public bool Elevated { get; set; }
        public bool HelperImageAvailable { get; set; }
        public WslDistro Target { get; private set; }

        public Task<CompactionResult> RunAsync(CancellationToken cancellationToken = default(CancellationToken))
        {
            CompactionWorkflow workflow = new CompactionWorkflow(Wsl, new FakeVhd(Calls), new FakeHelperImage(Calls, HelperImageAvailable), Journal, Observer,
                Path.Combine(Directory, "work"), () => Elevated);
            return workflow.RunAsync(Target, cancellationToken);
        }

        public void Dispose()
        {
            System.IO.Directory.Delete(Directory, true);
        }
    }

    public class CompactionWorkflowTests
    {
        [Fact]
        public async Task HappyPathRunsEveryStepInOrder()
        {
            using (Harness h = new Harness())
            {
                CompactionResult result = await h.RunAsync();

                Assert.Equal(new[]
                {
                    "Version", "Shutdown", "WaitClosed", "CopyHelper", "Import", "KeepAlive", "Mount",
                    "Dumpe2fs /dev/sde", "E2fsck -p", "Zerofree", "E2fsck -n",
                    "KeepAliveStop", "Terminate", "Unmount", "Unregister", "Shutdown", "WaitClosed", "Compact",
                }, h.Calls.ToArray());
                Assert.All(h.Observer.States.Values, state => Assert.Equal(StepState.Done, state));
                Assert.Equal(Enum.GetValues(typeof(CompactionStep)).Length, h.Observer.States.Count);
                Assert.False(h.Journal.Exists);
                Assert.Equal(1000, result.BytesBefore);
                Assert.Equal(400, result.BytesAfter);
                Assert.Equal(600, result.BytesReclaimed);
                Assert.Empty(result.Warnings);
                Assert.Contains(50.0, h.Observer.Percents);
            }
        }

        [Fact]
        public async Task RefusesToRunWithoutAdministratorRights()
        {
            using (Harness h = new Harness())
            {
                h.Elevated = false;

                await Assert.ThrowsAsync<CompactionException>(() => h.RunAsync());

                Assert.Empty(h.Calls);
                Assert.Equal(StepState.Failed, h.Observer.States[CompactionStep.Preflight]);
                Assert.Equal(StepState.Skipped, h.Observer.States[CompactionStep.Detach]);
                Assert.Equal(StepState.Skipped, h.Observer.States[CompactionStep.CompactDisk]);
            }
        }

        [Fact]
        public async Task RefusesToRunWhenThisBuildHasNoHelperImageForTheMachine()
        {
            using (Harness h = new Harness())
            {
                h.HelperImageAvailable = false;

                await Assert.ThrowsAsync<CompactionException>(() => h.RunAsync());

                // WSL must not be shut down for a run that cannot start.
                Assert.Empty(h.Calls);
                Assert.Equal(StepState.Skipped, h.Observer.States[CompactionStep.Detach]);
            }
        }

        [Fact]
        public async Task RefusesToRunWhileAnEarlierRunNeedsRepair()
        {
            using (Harness h = new Harness())
            {
                h.Journal.Save(new RecoveryRecord { HelperName = "x" });

                await Assert.ThrowsAsync<CompactionException>(() => h.RunAsync());

                Assert.Empty(h.Calls);
                Assert.True(h.Journal.Exists);
            }
        }

        [Theory]
        [InlineData("Import", true, false, false)]
        [InlineData("Mount", true, true, true)]
        [InlineData("dumpe2fs", true, true, true)]
        [InlineData("e2fsck-p", true, true, true)]
        [InlineData("zerofree", true, true, true)]
        public async Task AFailureAnywhereStillTearsEverythingDown(string failure, bool shutdown, bool unmount, bool unregister)
        {
            using (Harness h = new Harness())
            {
                if (failure == "Import" || failure == "Mount")
                {
                    h.Wsl.FailOn = failure;
                }
                else
                {
                    h.Wsl.ExitCodes[failure] = failure == "e2fsck-p" ? 4 : 1;
                }

                Exception error = await Record.ExceptionAsync(() => h.RunAsync());

                Assert.NotNull(error);
                Assert.DoesNotContain("Compact", h.Calls);
                Assert.Equal(shutdown, h.Calls.Count(c => c == "Shutdown") == 2);
                Assert.Equal(unmount, h.Calls.Contains("Unmount"));
                Assert.Equal(unregister, h.Calls.Contains("Unregister"));
                Assert.Equal(unregister, h.Calls.Contains("Terminate"));
                Assert.Equal("Shutdown", h.Calls.Last());
                Assert.False(h.Journal.Exists);
                Assert.Equal(StepState.Done, h.Observer.States[CompactionStep.Detach]);
                Assert.Equal(StepState.Skipped, h.Observer.States[CompactionStep.CompactDisk]);
            }
        }

        [Fact]
        public async Task CancellingDuringZerofreeStillTearsEverythingDown()
        {
            using (Harness h = new Harness())
            {
                h.Wsl.OnZerofree = token => Task.Delay(Timeout.Infinite, token);
                using (CancellationTokenSource cancellation = new CancellationTokenSource())
                {
                    Task<CompactionResult> run = h.RunAsync(cancellation.Token);
                    while (!h.Calls.Contains("Zerofree"))
                    {
                        await Task.Delay(10);
                    }
                    cancellation.Cancel();

                    await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
                }

                Assert.Contains("Unregister", h.Calls);
                Assert.DoesNotContain("Compact", h.Calls);
                Assert.False(h.Journal.Exists);
            }
        }

        [Fact]
        public async Task ProblemsFoundAfterZeroingAreOnlyAWarning()
        {
            using (Harness h = new Harness())
            {
                h.Wsl.ExitCodes["e2fsck-n"] = 4;

                CompactionResult result = await h.RunAsync();

                Assert.Single(result.Warnings);
                Assert.Contains("Compact", h.Calls);
            }
        }

        [Fact]
        public async Task AFailedDetachDoesNotStopTheRun()
        {
            using (Harness h = new Harness())
            {
                h.Wsl.FailOn = "Unmount";

                await h.RunAsync();

                Assert.Contains("Compact", h.Calls);
            }
        }

        [Fact]
        public async Task AHelperThatCannotBeUnregisteredStopsBeforeCompactionAndKeepsTheJournal()
        {
            using (Harness h = new Harness())
            {
                h.Wsl.FailOn = "Unregister";

                await Assert.ThrowsAsync<CompactionException>(() => h.RunAsync());

                Assert.DoesNotContain("Compact", h.Calls);
                Assert.True(h.Journal.Exists);
                Assert.Equal(StepState.Failed, h.Observer.States[CompactionStep.Detach]);
            }
        }
    }

    public class RecoveryJournalTests
    {
        [Fact]
        public void RoundTripsARecord()
        {
            string path = Path.Combine(Path.GetTempPath(), "wdc-journal-" + Guid.NewGuid().ToString("N"), "pending.json");
            try
            {
                RecoveryJournal journal = new RecoveryJournal(path);
                Assert.False(journal.Exists);
                Assert.Null(journal.Load());

                journal.Save(new RecoveryRecord { HelperName = "helper", VhdPath = @"C:\a b\ext4.vhdx", WorkDirectory = @"C:\work" });
                RecoveryRecord loaded = journal.Load();

                Assert.True(journal.Exists);
                Assert.Equal("helper", loaded.HelperName);
                Assert.Equal(@"C:\a b\ext4.vhdx", loaded.VhdPath);

                journal.Delete();
                Assert.False(journal.Exists);
            }
            finally
            {
                string directory = Path.GetDirectoryName(path);
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }
            }
        }

        [Fact]
        public void ACorruptJournalLoadsAsNull()
        {
            string path = Path.GetTempFileName();
            try
            {
                File.WriteAllText(path, "not json");
                Assert.Null(new RecoveryJournal(path).Load());
            }
            finally
            {
                File.Delete(path);
            }
        }
    }
}
