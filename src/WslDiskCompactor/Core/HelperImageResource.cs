// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

namespace WslDiskCompactor.Core
{
    // The helper rootfs has to match the CPU architecture of the WSL VM, which is the architecture of Windows itself.
    internal static class HelperImageResource
    {
        // IMAGE_FILE_MACHINE values as reported by IsWow64Process2.
        public const ushort MachineAmd64 = 0x8664;
        public const ushort MachineArm64 = 0xAA64;

        public static string NameFor(ushort nativeMachine)
        {
            switch (nativeMachine)
            {
                case MachineAmd64:
                    return "HelperImage.x64.tar.gz";
                case MachineArm64:
                    return "HelperImage.arm64.tar.gz";
                default:
                    throw new CompactionException(string.Format("WSL 2 is only supported on x64 and ARM64 Windows, not machine type 0x{0:X}.", nativeMachine));
            }
        }

        public static string Describe(ushort nativeMachine)
        {
            return nativeMachine == MachineArm64 ? "ARM64" : nativeMachine == MachineAmd64 ? "x64" : string.Format("machine type 0x{0:X}", nativeMachine);
        }
    }
}
