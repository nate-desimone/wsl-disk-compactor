// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace WslDiskCompactor.Core
{
    internal static class MountSupport
    {
        // The first WSL release that has both wsl --version and wsl --mount --vhd <path>.
        public static readonly Version MinimumWslVersion = new Version(0, 48, 2, 0);

        private static readonly Regex VersionAtEndOfLine = new Regex(@"(\d+\.\d+\.\d+(?:\.\d+)?)\s*$");

        // The version number ends the first line of wsl --version, but the label before it is in the display language.
        public static Version ParseWslVersion(IEnumerable<string> versionOutput)
        {
            foreach (string line in versionOutput)
            {
                // Old builds of WSL print UTF-16, which arrives here with a NUL after every character.
                Match match = VersionAtEndOfLine.Match(line.Replace("\0", string.Empty));
                Version version;
                if (match.Success && Version.TryParse(match.Groups[1].Value, out version))
                {
                    return new Version(version.Major, version.Minor, version.Build, Math.Max(version.Revision, 0));
                }
            }
            return null;
        }

        // Returns null when this WSL can attach a VHD, or when its version number cannot be read.
        public static string FindWslProblem(IEnumerable<string> versionOutput)
        {
            Version version = ParseWslVersion(versionOutput);
            if (version != null && version < MinimumWslVersion)
            {
                return string.Format("WSL {0} cannot attach virtual disks. Version {1} or later is required. Update it with: wsl --update",
                    version, MinimumWslVersion.ToString(3));
            }
            return null;
        }

        // WSL rejects wsl --mount on ARM64 Windows below this build. Version 26H1 is build 28000, but 24H2, 25H2 and 26H2 are 26100, 26200 and 26300.
        public const uint Arm64MinimumBuild = 27653;

        // Returns null when WSL can attach a disk on this machine, otherwise the reason it cannot.
        public static string FindProblem(ushort nativeMachine, uint windowsBuild)
        {
            if (nativeMachine == HelperImageResource.MachineArm64 && windowsBuild < Arm64MinimumBuild)
            {
                return string.Format(
                    "WSL cannot attach virtual disks on ARM64 before Windows build {0}, and this PC runs build {1}. "
                    + "Windows 11 version 26H1 (build 28000) has it. Versions 24H2, 25H2 and 26H2 do not.",
                    Arm64MinimumBuild, windowsBuild);
            }
            return null;
        }
    }
}
