// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace WslDiskCompactor.Core
{
    // The CPU architecture and build of Windows itself, which can differ from this process (Ex: x64 code emulated on ARM64).
    internal static class NativePlatform
    {
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct OsVersionInfo
        {
            public uint Size;
            public uint Major;
            public uint Minor;
            public uint Build;
            public uint PlatformId;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string ServicePack;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool IsWow64Process2(IntPtr process, out ushort processMachine, out ushort nativeMachine);

        [DllImport("ntdll.dll")]
        private static extern int RtlGetVersion(ref OsVersionInfo versionInfo);

        // The pseudo-handle -1 means the current process.
        public static ushort Machine
        {
            get
            {
                ushort processMachine, nativeMachine;
                if (!IsWow64Process2(new IntPtr(-1), out processMachine, out nativeMachine))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error());
                }
                return nativeMachine;
            }
        }

        // Environment.OSVersion can report a lower build than the real one, depending on the application manifest.
        public static uint WindowsBuild
        {
            get
            {
                OsVersionInfo info = new OsVersionInfo { Size = (uint)Marshal.SizeOf(typeof(OsVersionInfo)) };
                int status = RtlGetVersion(ref info);
                if (status != 0)
                {
                    throw new InvalidOperationException(string.Format("RtlGetVersion failed with status 0x{0:X8}.", status));
                }
                return info.Build;
            }
        }
    }
}
