// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Microsoft.Win32;

namespace WslDiskCompactor.Core
{
    internal sealed class WslDistro
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string VhdPath { get; set; }
        public long VhdBytes { get; set; }

        public bool IsDockerDesktop
        {
            get { return Name.StartsWith("docker-desktop", StringComparison.OrdinalIgnoreCase); }
        }
    }

    // One subkey of HKCU\Software\Microsoft\Windows\CurrentVersion\Lxss.
    internal sealed class LxssRegistration
    {
        public Guid Id { get; set; }
        public string Name { get; set; }
        public string BasePath { get; set; }
        public int? Version { get; set; }
        public int? State { get; set; }
        public string VhdFileName { get; set; }
    }

    internal static class WslDistroCatalog
    {
        public const string HelperName = "WslDiskCompactor-Helper";

        private const string LxssKey = @"Software\Microsoft\Windows\CurrentVersion\Lxss";
        private const string DefaultVhdFileName = "ext4.vhdx";
        private const int StateInstalled = 1;

        public static IReadOnlyList<LxssRegistration> ReadRegistry()
        {
            List<LxssRegistration> registrations = new List<LxssRegistration>();
            using (RegistryKey lxss = Registry.CurrentUser.OpenSubKey(LxssKey))
            {
                if (lxss == null)
                {
                    return registrations;
                }
                foreach (string subKeyName in lxss.GetSubKeyNames())
                {
                    Guid id;
                    if (!Guid.TryParse(subKeyName, out id))
                    {
                        continue;
                    }
                    using (RegistryKey key = lxss.OpenSubKey(subKeyName))
                    {
                        registrations.Add(new LxssRegistration
                        {
                            Id = id,
                            Name = key.GetValue("DistributionName") as string,
                            BasePath = key.GetValue("BasePath") as string,
                            Version = key.GetValue("Version") as int?,
                            State = key.GetValue("State") as int?,
                            VhdFileName = key.GetValue("VhdFileName") as string,
                        });
                    }
                }
            }
            return registrations;
        }

        public static bool IsHelperRegistered(IEnumerable<LxssRegistration> registrations)
        {
            return registrations.Any(r => string.Equals(r.Name, HelperName, StringComparison.OrdinalIgnoreCase));
        }

        // Only WSL 2 distros have a VHDX to compact.
        public static IReadOnlyList<WslDistro> FromRegistrations(IEnumerable<LxssRegistration> registrations, Func<string, long?> getFileLength)
        {
            List<WslDistro> distros = new List<WslDistro>();
            foreach (LxssRegistration registration in registrations)
            {
                if (string.IsNullOrEmpty(registration.Name)
                    || string.IsNullOrEmpty(registration.BasePath)
                    || registration.Version != 2
                    || (registration.State.HasValue && registration.State.Value != StateInstalled)
                    || string.Equals(registration.Name, HelperName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string basePath = registration.BasePath;
                if (basePath.StartsWith(@"\\?\", StringComparison.Ordinal))
                {
                    basePath = basePath.Substring(4);
                }
                string vhdFileName = string.IsNullOrEmpty(registration.VhdFileName) ? DefaultVhdFileName : registration.VhdFileName;
                string vhdPath = Path.Combine(basePath, vhdFileName);
                long? length = getFileLength(vhdPath);
                if (!length.HasValue)
                {
                    continue;
                }

                distros.Add(new WslDistro { Id = registration.Id, Name = registration.Name, VhdPath = vhdPath, VhdBytes = length.Value });
            }
            return distros.OrderBy(d => d.Name, StringComparer.OrdinalIgnoreCase).ToList();
        }

        public static IReadOnlyList<WslDistro> Load()
        {
            return FromRegistrations(ReadRegistry(), delegate (string path)
            {
                FileInfo file = new FileInfo(path);
                return file.Exists ? file.Length : (long?)null;
            });
        }
    }
}
