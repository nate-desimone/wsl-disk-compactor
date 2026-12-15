// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace WslDiskCompactor.Core
{
    // An expected failure whose message is safe to show to the user as is.
    internal sealed class CompactionException : Exception
    {
        public CompactionException(string message) : base(message)
        {
        }

        public CompactionException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    internal static class ByteSize
    {
        public static string Format(long bytes)
        {
            string[] units = { "B", "KiB", "MiB", "GiB", "TiB" };
            double value = Math.Abs((double)bytes);
            int unit = 0;
            while (value >= 1024 && unit < units.Length - 1)
            {
                value /= 1024;
                unit++;
            }
            string sign = bytes < 0 ? "-" : string.Empty;
            return unit == 0
                ? string.Format("{0}{1:0} {2}", sign, value, units[unit])
                : string.Format("{0}{1:0.0} {2}", sign, value, units[unit]);
        }
    }

    internal interface IVhdCompactor
    {
        long GetVirtualSize(string path);
        Task WaitUntilClosedAsync(string path, TimeSpan timeout, CancellationToken cancellationToken);
        Task CompactAsync(string path, CancellationToken cancellationToken);
    }

    internal sealed class VhdCompactor : IVhdCompactor
    {
        public long GetVirtualSize(string path)
        {
            return VirtDisk.GetVirtualSize(path);
        }

        // vmmem can hold the VHDX for a few seconds after wsl --shutdown returns.
        public async Task WaitUntilClosedAsync(string path, TimeSpan timeout, CancellationToken cancellationToken)
        {
            DateTime deadline = DateTime.UtcNow + timeout;
            while (true)
            {
                try
                {
                    using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                    {
                        return;
                    }
                }
                catch (IOException e)
                {
                    if (DateTime.UtcNow >= deadline)
                    {
                        throw new CompactionException("Windows still has " + path + " open: " + e.Message, e);
                    }
                }
                await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            }
        }

        public Task CompactAsync(string path, CancellationToken cancellationToken)
        {
            return Task.Run(delegate { VirtDisk.Compact(path, cancellationToken); }, CancellationToken.None);
        }
    }
}
