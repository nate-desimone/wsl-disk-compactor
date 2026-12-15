// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;

namespace WslDiskCompactor.Core
{
    internal sealed class FilesystemInfo
    {
        public string State { get; set; }
        public string Features { get; set; }
        public long BlockCount { get; set; }
        public long FreeBlocks { get; set; }
        public long BlockSize { get; set; }

        public long FreeBytes { get { return FreeBlocks * BlockSize; } }
        public long TotalBytes { get { return BlockCount * BlockSize; } }
    }

    // Paths inside the helper image. See helper-image/setup.sh.
    internal static class GuestTools
    {
        public const string Cat = "/bin/cat";
        public const string Sleep = "/bin/sleep";
        public const string E2fsck = "/sbin/e2fsck";
        public const string Dumpe2fs = "/usr/sbin/dumpe2fs";
        public const string Zerofree = "/usr/bin/zerofree";

        private static readonly Regex PartitionLine = new Regex(@"^\s*\d+\s+\d+\s+(\d+)\s+(sd[a-z]+)\s*$", RegexOptions.CultureInvariant);
        private static readonly Regex PercentLine = new Regex(@"^\s*(\d+(?:\.\d+)?)%\s*$", RegexOptions.CultureInvariant);

        // Whole SCSI disks from /proc/partitions, mapped to their size in bytes. Partitions end in a digit and do not match.
        public static IDictionary<string, long> ParseDisks(IEnumerable<string> procPartitionsLines)
        {
            Dictionary<string, long> disks = new Dictionary<string, long>();
            foreach (string line in procPartitionsLines)
            {
                Match match = PartitionLine.Match(line);
                if (match.Success)
                {
                    disks[match.Groups[2].Value] = long.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture) * 1024;
                }
            }
            return disks;
        }

        // Returns null while the new disk has not shown up yet.
        public static string FindNewDisk(IDictionary<string, long> before, IDictionary<string, long> after, long expectedBytes)
        {
            List<KeyValuePair<string, long>> added = after.Where(d => !before.ContainsKey(d.Key)).ToList();
            if (added.Count == 0)
            {
                return null;
            }
            List<KeyValuePair<string, long>> matching = added.Where(d => d.Value == expectedBytes).ToList();
            if (matching.Count == 1)
            {
                return matching[0].Key;
            }
            throw new CompactionException(string.Format(
                "Expected one new disk of {0} after attaching the VHDX, but found: {1}.",
                ByteSize.Format(expectedBytes),
                string.Join(", ", added.Select(d => d.Key + " (" + ByteSize.Format(d.Value) + ")"))));
        }

        public static FilesystemInfo ParseDumpe2fs(IEnumerable<string> lines)
        {
            Dictionary<string, string> fields = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (string line in lines)
            {
                int colon = line.IndexOf(':');
                if (colon > 0)
                {
                    fields[line.Substring(0, colon).Trim()] = line.Substring(colon + 1).Trim();
                }
            }

            string blockCount, freeBlocks, blockSize;
            if (!fields.TryGetValue("Block count", out blockCount)
                || !fields.TryGetValue("Free blocks", out freeBlocks)
                || !fields.TryGetValue("Block size", out blockSize))
            {
                return null;
            }

            string state, features;
            fields.TryGetValue("Filesystem state", out state);
            fields.TryGetValue("Filesystem features", out features);
            return new FilesystemInfo
            {
                State = state,
                Features = features,
                BlockCount = long.Parse(blockCount, CultureInfo.InvariantCulture),
                FreeBlocks = long.Parse(freeBlocks, CultureInfo.InvariantCulture),
                BlockSize = long.Parse(blockSize, CultureInfo.InvariantCulture),
            };
        }

        // zerofree -v redraws "  12.3%" with carriage returns.
        public static bool TryParsePercent(string line, out double percent)
        {
            percent = 0;
            Match match = PercentLine.Match(line);
            return match.Success && double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out percent);
        }

        // e2fsck returns a bit mask: 1 = errors corrected, 2 = corrected and reboot advised, 4 and up = a problem remains.
        public static bool IsFsckSuccess(int exitCode)
        {
            return (exitCode & ~3) == 0;
        }
    }
}
