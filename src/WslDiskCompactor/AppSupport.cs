// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.IO;
using System.Reflection;
using System.Security.Principal;
using WslDiskCompactor.Core;

namespace WslDiskCompactor
{
    internal static class AppPaths
    {
        public static readonly string Root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WslDiskCompactor");

        public static string JournalPath
        {
            get { return Path.Combine(Root, "pending.json"); }
        }

        public static string WorkDirectory
        {
            get { return Path.Combine(Root, "work"); }
        }

        public static string LogDirectory
        {
            get { return Path.Combine(Root, "logs"); }
        }

        public static string NewLogFile()
        {
            Directory.CreateDirectory(LogDirectory);
            return Path.Combine(LogDirectory, DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".log");
        }
    }

    internal static class Elevation
    {
        public static bool IsElevated()
        {
            using (WindowsIdentity identity = WindowsIdentity.GetCurrent())
            {
                return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }
    }

    // The helper rootfs is built by helper-image\build-helper.ps1 and embedded by the csproj, one per architecture.
    internal sealed class EmbeddedHelperImage : IHelperImageSource
    {
        private static string ResourceName
        {
            get { return HelperImageResource.NameFor(NativePlatform.Machine); }
        }

        public void EnsureAvailable()
        {
            if (Assembly.GetExecutingAssembly().GetManifestResourceInfo(ResourceName) == null)
            {
                throw new CompactionException("This build of WSL Disk Compactor has no helper image for "
                    + HelperImageResource.Describe(NativePlatform.Machine)
                    + ". Run helper-image\\build-helper.ps1 on a matching machine, copy its out folder here, and rebuild.");
            }
        }

        public void CopyTo(string path)
        {
            using (Stream resource = Assembly.GetExecutingAssembly().GetManifestResourceStream(ResourceName))
            using (FileStream file = File.Create(path))
            {
                resource.CopyTo(file);
            }
        }
    }
}
