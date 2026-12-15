// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace WslDiskCompactor.Core
{
    internal sealed class WslCommandException : Exception
    {
        public WslCommandException(string message) : base(message)
        {
        }
    }

    internal interface IWslCli
    {
        // wsl --mount --vhd needs the Microsoft Store build of WSL, which is also the one that has --version.
        // On ARM64 it also needs a new enough Windows build.
        Task EnsureMountSupportAsync(CancellationToken cancellationToken);
        Task<IReadOnlyList<string>> ListRunningAsync(CancellationToken cancellationToken);
        Task ShutdownAsync(CancellationToken cancellationToken);
        Task TerminateAsync(string distro, CancellationToken cancellationToken);
        Task ImportAsync(string distro, string installDirectory, string tarPath, CancellationToken cancellationToken);
        Task UnregisterAsync(string distro, CancellationToken cancellationToken);
        Task MountVhdAsync(string vhdPath, CancellationToken cancellationToken);
        Task UnmountVhdAsync(string vhdPath, CancellationToken cancellationToken);
        // Runs a Linux program as root without a shell. A non-zero exit code is returned, not thrown.
        Task<ProcessResult> RunAsync(string distro, IReadOnlyList<string> command, Action<string> onLine, CancellationToken cancellationToken);
        // Keeps the distro (and with it the WSL VM and its attached disks) from idling out between commands.
        IDisposable StartKeepAlive(string distro);
    }

    internal sealed class WslCli : IWslCli
    {
        private static string WslPath
        {
            get { return Path.Combine(Environment.SystemDirectory, "wsl.exe"); }
        }

        public async Task EnsureMountSupportAsync(CancellationToken cancellationToken)
        {
            string problem = MountSupport.FindProblem(NativePlatform.Machine, NativePlatform.WindowsBuild);
            if (problem != null)
            {
                throw new CompactionException(problem);
            }

            ProcessResult result = await ProcessRunner.RunAsync(WslPath, new[] { "--version" }, null, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new CompactionException("This version of WSL cannot mount virtual disks. Update it with: wsl --update");
            }

            problem = MountSupport.FindWslProblem(result.Lines);
            if (problem != null)
            {
                throw new CompactionException(problem);
            }
        }

        public async Task<IReadOnlyList<string>> ListRunningAsync(CancellationToken cancellationToken)
        {
            // Exits non-zero when nothing is running.
            ProcessResult result = await ProcessRunner.RunAsync(WslPath, new[] { "--list", "--running", "--quiet" }, null, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                return new string[0];
            }
            return result.Lines.Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        }

        public Task ShutdownAsync(CancellationToken cancellationToken)
        {
            return RunChecked(cancellationToken, "--shutdown");
        }

        public Task TerminateAsync(string distro, CancellationToken cancellationToken)
        {
            return RunChecked(cancellationToken, "--terminate", distro);
        }

        public Task ImportAsync(string distro, string installDirectory, string tarPath, CancellationToken cancellationToken)
        {
            return RunChecked(cancellationToken, "--import", distro, installDirectory, tarPath, "--version", "2");
        }

        public Task UnregisterAsync(string distro, CancellationToken cancellationToken)
        {
            return RunChecked(cancellationToken, "--unregister", distro);
        }

        public Task MountVhdAsync(string vhdPath, CancellationToken cancellationToken)
        {
            return RunChecked(cancellationToken, "--mount", "--vhd", vhdPath, "--bare");
        }

        public Task UnmountVhdAsync(string vhdPath, CancellationToken cancellationToken)
        {
            return RunChecked(cancellationToken, "--unmount", vhdPath);
        }

        public Task<ProcessResult> RunAsync(string distro, IReadOnlyList<string> command, Action<string> onLine, CancellationToken cancellationToken)
        {
            List<string> args = new List<string> { "--distribution", distro, "--user", "root", "--exec" };
            args.AddRange(command);
            return ProcessRunner.RunAsync(WslPath, args, onLine, cancellationToken);
        }

        public IDisposable StartKeepAlive(string distro)
        {
            Process process = ProcessRunner.StartDetached(WslPath, new[] { "--distribution", distro, "--user", "root", "--exec", "/bin/sleep", "86400" });
            return new KeepAlive(process);
        }

        private static async Task RunChecked(CancellationToken cancellationToken, params string[] args)
        {
            ProcessResult result = await ProcessRunner.RunAsync(WslPath, args, null, cancellationToken).ConfigureAwait(false);
            if (result.ExitCode != 0)
            {
                throw new WslCommandException(string.Format("wsl.exe {0} failed with exit code {1}.{2}{3}",
                    string.Join(" ", args), result.ExitCode, Environment.NewLine, result.Text));
            }
        }

        private sealed class KeepAlive : IDisposable
        {
            private readonly Process process;

            public KeepAlive(Process process)
            {
                this.process = process;
            }

            public void Dispose()
            {
                ProcessRunner.TryKill(process);
                process.Dispose();
            }
        }
    }
}
