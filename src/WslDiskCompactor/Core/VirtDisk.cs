// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32.SafeHandles;

namespace WslDiskCompactor.Core
{
    // Win32 virtual disk API (virtdisk.dll). Opening without attaching selects file-system-agnostic compaction,
    // which reclaims every block that is entirely zero.
    internal static class VirtDisk
    {
        private const uint VirtualStorageTypeDeviceVhdx = 3;
        private const uint AccessGetInfo = 0x00080000;
        private const uint AccessMetaOps = 0x00200000;
        private const uint GetVirtualDiskInfoSize = 1;

        private const uint ErrorSuccess = 0;
        private const uint ErrorIoPending = 997;
        private const uint ErrorOperationAborted = 995;

        private static readonly Guid VendorMicrosoft = new Guid("EC984AEC-A0F9-47e9-901F-71415A66345B");

        [StructLayout(LayoutKind.Sequential)]
        private struct VirtualStorageType
        {
            public uint DeviceId;
            public Guid VendorId;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CompactVirtualDiskParameters
        {
            public uint Version;
            public uint Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct VirtualDiskProgress
        {
            public uint OperationStatus;
            public ulong CurrentValue;
            public ulong CompletionValue;
        }

        [DllImport("virtdisk.dll", CharSet = CharSet.Unicode)]
        private static extern uint OpenVirtualDisk(ref VirtualStorageType storageType, string path, uint accessMask, uint flags, IntPtr parameters, out SafeFileHandle handle);

        [DllImport("virtdisk.dll")]
        private static extern uint CompactVirtualDisk(SafeFileHandle handle, uint flags, ref CompactVirtualDiskParameters parameters, IntPtr overlapped);

        [DllImport("virtdisk.dll")]
        private static extern uint GetVirtualDiskOperationProgress(SafeFileHandle handle, IntPtr overlapped, out VirtualDiskProgress progress);

        [DllImport("virtdisk.dll")]
        private static extern uint GetVirtualDiskInformation(SafeFileHandle handle, ref uint infoSize, IntPtr info, IntPtr sizeUsed);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CancelIoEx(SafeFileHandle handle, IntPtr overlapped);

        private static SafeFileHandle Open(string path, uint access)
        {
            VirtualStorageType type = new VirtualStorageType { DeviceId = VirtualStorageTypeDeviceVhdx, VendorId = VendorMicrosoft };
            SafeFileHandle handle;
            uint error = OpenVirtualDisk(ref type, path, access, 0, IntPtr.Zero, out handle);
            if (error != ErrorSuccess)
            {
                if (handle != null)
                {
                    handle.Dispose();
                }
                throw new Win32Exception((int)error, "Cannot open " + path + ": " + new Win32Exception((int)error).Message);
            }
            return handle;
        }

        public static long GetVirtualSize(string path)
        {
            using (SafeFileHandle handle = Open(path, AccessGetInfo))
            {
                // GET_VIRTUAL_DISK_INFO is a version tag followed by a union. VirtualSize is the first union field at offset 8.
                const int bufferSize = 128;
                IntPtr buffer = Marshal.AllocHGlobal(bufferSize);
                try
                {
                    for (int offset = 0; offset < bufferSize; offset += 8)
                    {
                        Marshal.WriteInt64(buffer, offset, 0);
                    }
                    Marshal.WriteInt32(buffer, 0, (int)GetVirtualDiskInfoSize);
                    uint size = bufferSize;
                    uint error = GetVirtualDiskInformation(handle, ref size, buffer, IntPtr.Zero);
                    if (error != ErrorSuccess)
                    {
                        throw new Win32Exception((int)error);
                    }
                    return Marshal.ReadInt64(buffer, 8);
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
        }

        // Blocks until compaction finishes. A cancelled compaction is safe to interrupt and re-run.
        public static void Compact(string path, CancellationToken cancellationToken)
        {
            using (SafeFileHandle handle = Open(path, AccessMetaOps))
            using (ManualResetEvent completed = new ManualResetEvent(false))
            {
                IntPtr overlapped = Marshal.AllocHGlobal(Marshal.SizeOf(typeof(NativeOverlapped)));
                try
                {
                    NativeOverlapped native = new NativeOverlapped { EventHandle = completed.SafeWaitHandle.DangerousGetHandle() };
                    Marshal.StructureToPtr(native, overlapped, false);

                    CompactVirtualDiskParameters parameters = new CompactVirtualDiskParameters { Version = 1 };
                    uint error = CompactVirtualDisk(handle, 0, ref parameters, overlapped);
                    if (error == ErrorSuccess)
                    {
                        return;
                    }
                    if (error != ErrorIoPending)
                    {
                        throw new Win32Exception((int)error);
                    }

                    try
                    {
                        WaitForCompletion(handle, overlapped, completed, cancellationToken);
                    }
                    catch
                    {
                        // The overlapped structure must outlive the operation.
                        CancelIoEx(handle, overlapped);
                        completed.WaitOne(TimeSpan.FromSeconds(30));
                        throw;
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(overlapped);
                }
            }
        }

        private static void WaitForCompletion(SafeFileHandle handle, IntPtr overlapped, ManualResetEvent completed, CancellationToken cancellationToken)
        {
            bool cancelRequested = false;
            while (true)
            {
                if (!cancelRequested && cancellationToken.IsCancellationRequested)
                {
                    CancelIoEx(handle, overlapped);
                    cancelRequested = true;
                }
                completed.WaitOne(500);

                VirtualDiskProgress state;
                uint error = GetVirtualDiskOperationProgress(handle, overlapped, out state);
                if (error != ErrorSuccess)
                {
                    throw new Win32Exception((int)error);
                }
                if (state.OperationStatus == ErrorIoPending)
                {
                    continue;
                }
                if (state.OperationStatus == ErrorSuccess)
                {
                    return;
                }
                if (state.OperationStatus == ErrorOperationAborted)
                {
                    throw new OperationCanceledException(cancellationToken);
                }
                throw new Win32Exception((int)state.OperationStatus);
            }
        }
    }
}
