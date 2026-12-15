// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using System.Linq;
using WslDiskCompactor.Core;
using Xunit;

namespace WslDiskCompactor.Tests
{
    public class HelperImageResourceTests
    {
        [Theory]
        [InlineData(0x8664, "HelperImage.x64.tar.gz")]
        [InlineData(0xAA64, "HelperImage.arm64.tar.gz")]
        public void PicksTheImageForTheNativeMachine(int machine, string expected)
        {
            Assert.Equal(expected, HelperImageResource.NameFor((ushort)machine));
        }

        [Theory]
        [InlineData(0x014C)]
        [InlineData(0x01C4)]
        public void RejectsMachinesThatCannotRunWsl2(int machine)
        {
            Assert.Throws<CompactionException>(() => HelperImageResource.NameFor((ushort)machine));
        }
    }

    public class MountSupportTests
    {
        [Theory]
        [InlineData(0x8664, 19045)]
        [InlineData(0x8664, 26200)]
        [InlineData(0xAA64, 27653)]
        [InlineData(0xAA64, 28000)]
        public void AcceptsMachinesThatCanMount(int machine, int build)
        {
            Assert.Null(MountSupport.FindProblem((ushort)machine, (uint)build));
        }

        [Theory]
        [InlineData(26100)]
        [InlineData(26200)]
        [InlineData(26300)]
        [InlineData(27652)]
        public void RejectsArm64BuildsBeforeTheMountCutoff(int build)
        {
            string problem = MountSupport.FindProblem(HelperImageResource.MachineArm64, (uint)build);

            Assert.Contains("27653", problem);
            Assert.Contains(build.ToString(), problem);
        }

        [Theory]
        [InlineData("WSL version: 3.0.5.0")]
        [InlineData("WSL-Version: 3.0.5.0")]
        [InlineData("WSL 版本: 3.0.5.0")]
        public void ReadsTheVersionWhateverTheLabelSays(string firstLine)
        {
            string[] output = { firstLine, "Kernel version: 6.18.58.1-1", "WSLg version: 1.0.79" };

            Assert.Equal(new System.Version(3, 0, 5, 0), MountSupport.ParseWslVersion(output));
        }

        [Fact]
        public void SkipsWarningsBeforeTheVersion()
        {
            string[] output = { @"wsl: Unknown key 'x' in C:\Users\a\.wslconfig:2", "WSL version: 2.1.5.0" };

            Assert.Equal(new System.Version(2, 1, 5, 0), MountSupport.ParseWslVersion(output));
        }

        [Fact]
        public void ReadsUtf16OutputFromOldBuilds()
        {
            string[] output = { string.Concat("WSL version: 0.48.2.0".Select(c => c + "\0")) };

            Assert.Equal(new System.Version(0, 48, 2, 0), MountSupport.ParseWslVersion(output));
        }

        [Theory]
        [InlineData("WSL version: 0.48.2.0")]
        [InlineData("WSL version: 0.48.2")]
        [InlineData("WSL version: 2.6.1.0")]
        [InlineData("no version here")]
        public void AcceptsWslThatCanAttachAVhd(string firstLine)
        {
            Assert.Null(MountSupport.FindWslProblem(new[] { firstLine }));
        }

        [Theory]
        [InlineData("WSL version: 0.47.1.0")]
        [InlineData("WSL version: 0.48.1.9")]
        public void RejectsWslOlderThanTheMinimum(string firstLine)
        {
            string problem = MountSupport.FindWslProblem(new[] { firstLine });

            Assert.Contains("0.48.2", problem);
        }
    }

    public class CommandLineTests
    {
        [Theory]
        [InlineData("plain", "plain")]
        [InlineData("", "\"\"")]
        [InlineData("has space", "\"has space\"")]
        [InlineData("say \"hi\"", "\"say \\\"hi\\\"\"")]
        [InlineData(@"C:\Program Files\x", "\"C:\\Program Files\\x\"")]
        [InlineData(@"C:\dir with space\", "\"C:\\dir with space\\\\\"")]
        [InlineData(@"C:\nospace\", @"C:\nospace\")]
        [InlineData("back\\\"quote", "\"back\\\\\\\"quote\"")]
        public void QuoteFollowsCommandLineToArgvW(string input, string expected)
        {
            Assert.Equal(expected, CommandLine.Quote(input));
        }

        [Fact]
        public void JoinSeparatesArgumentsWithSpaces()
        {
            Assert.Equal("--mount --vhd \"C:\\a b\\ext4.vhdx\" --bare",
                CommandLine.Join(new[] { "--mount", "--vhd", @"C:\a b\ext4.vhdx", "--bare" }));
        }
    }

    public class LineSplitterTests
    {
        private static List<string> Split(params string[] chunks)
        {
            List<string> lines = new List<string>();
            LineSplitter splitter = new LineSplitter();
            foreach (string chunk in chunks)
            {
                splitter.Append(chunk.ToCharArray(), chunk.Length, lines.Add);
            }
            splitter.Flush(lines.Add);
            return lines;
        }

        [Fact]
        public void SplitsOnLineFeedAndCarriageReturnLineFeed()
        {
            Assert.Equal(new[] { "a", "b", "c" }, Split("a\nb\r\nc"));
        }

        [Fact]
        public void BareCarriageReturnsSeparateProgressUpdates()
        {
            Assert.Equal(new[] { "  0.0%", "  0.1%", "100.0%" }, Split("\r  0.0%\r  0.1%\r100.0%\n"));
        }

        [Fact]
        public void CarriageReturnLineFeedSplitAcrossChunksIsOneBreak()
        {
            Assert.Equal(new[] { "a", "b" }, Split("a\r", "\nb"));
        }

        [Fact]
        public void LineSplitAcrossChunksIsJoined()
        {
            Assert.Equal(new[] { "hello world" }, Split("hello ", "world"));
        }
    }

    public class GuestToolsTests
    {
        private static readonly string[] Partitions =
        {
            "major minor  #blocks  name",
            "",
            "   1        0       4096 ram0",
            "   8        0     740272 sda",
            "   8        1     740000 sda1",
            "   8       16      99728 sdb",
            "   8       32    8388612 sdc",
            "   8       48 1073741824 sdd",
        };

        [Fact]
        public void ParseDisksKeepsWholeScsiDisksInBytes()
        {
            IDictionary<string, long> disks = GuestTools.ParseDisks(Partitions);
            Assert.Equal(new[] { "sda", "sdb", "sdc", "sdd" }, new List<string>(disks.Keys));
            Assert.Equal(1073741824L * 1024, disks["sdd"]);
        }

        [Fact]
        public void FindNewDiskReturnsNullUntilADiskAppears()
        {
            IDictionary<string, long> before = GuestTools.ParseDisks(Partitions);
            Assert.Null(GuestTools.FindNewDisk(before, before, 1024));
        }

        [Fact]
        public void FindNewDiskPicksTheAddedDiskOfTheExpectedSize()
        {
            IDictionary<string, long> before = GuestTools.ParseDisks(Partitions);
            IDictionary<string, long> after = new Dictionary<string, long>(before) { { "sde", 4096L * 1024 } };
            Assert.Equal("sde", GuestTools.FindNewDisk(before, after, 4096L * 1024));
        }

        [Fact]
        public void FindNewDiskRejectsAnAddedDiskOfTheWrongSize()
        {
            IDictionary<string, long> before = GuestTools.ParseDisks(Partitions);
            IDictionary<string, long> after = new Dictionary<string, long>(before) { { "sde", 1L } };
            Assert.Throws<CompactionException>(() => GuestTools.FindNewDisk(before, after, 4096L * 1024));
        }

        [Fact]
        public void FindNewDiskRejectsTwoAddedDisksOfTheExpectedSize()
        {
            IDictionary<string, long> before = GuestTools.ParseDisks(Partitions);
            IDictionary<string, long> after = new Dictionary<string, long>(before) { { "sde", 8 }, { "sdf", 8 } };
            Assert.Throws<CompactionException>(() => GuestTools.FindNewDisk(before, after, 8));
        }

        [Fact]
        public void ParseDumpe2fsReadsTheSuperblockSummary()
        {
            string[] lines =
            {
                "dumpe2fs 1.47.4 (6-Mar-2025)",
                "Filesystem volume name:   <none>",
                "Filesystem features:      has_journal ext_attr extent",
                "Filesystem state:         clean",
                "Block count:              262144",
                "Free blocks:              235161",
                "Block size:               1024",
            };
            FilesystemInfo info = GuestTools.ParseDumpe2fs(lines);
            Assert.Equal("clean", info.State);
            Assert.Equal(235161L * 1024, info.FreeBytes);
            Assert.Equal(262144L * 1024, info.TotalBytes);
        }

        [Fact]
        public void ParseDumpe2fsReturnsNullForAnErrorMessage()
        {
            Assert.Null(GuestTools.ParseDumpe2fs(new[] { "dumpe2fs: Bad magic number in super-block while trying to open /dev/sde" }));
        }

        [Theory]
        [InlineData("  0.0%", 0.0)]
        [InlineData(" 12.3%", 12.3)]
        [InlineData("100.0%", 100.0)]
        public void ParsesZerofreeProgress(string line, double expected)
        {
            double percent;
            Assert.True(GuestTools.TryParsePercent(line, out percent));
            Assert.Equal(expected, percent);
        }

        [Theory]
        [InlineData("zerofree: something went wrong")]
        [InlineData("")]
        [InlineData("50")]
        public void IgnoresOtherZerofreeOutput(string line)
        {
            double percent;
            Assert.False(GuestTools.TryParsePercent(line, out percent));
        }

        [Theory]
        [InlineData(0, true)]
        [InlineData(1, true)]
        [InlineData(2, true)]
        [InlineData(3, true)]
        [InlineData(4, false)]
        [InlineData(8, false)]
        [InlineData(12, false)]
        public void FsckExitCodesAreABitMask(int exitCode, bool success)
        {
            Assert.Equal(success, GuestTools.IsFsckSuccess(exitCode));
        }
    }

    public class WslDistroCatalogTests
    {
        private static long? Exists(string path)
        {
            return 1000;
        }

        private static LxssRegistration Registration(string name, string basePath = @"C:\wsl\x", int? version = 2, int? state = 1, string vhd = null)
        {
            return new LxssRegistration { Id = System.Guid.NewGuid(), Name = name, BasePath = basePath, Version = version, State = state, VhdFileName = vhd };
        }

        [Fact]
        public void BuildsTheVhdPathAndStripsTheLongPathPrefix()
        {
            IReadOnlyList<WslDistro> distros = WslDistroCatalog.FromRegistrations(new[] { Registration("Ubuntu", @"\\?\C:\wsl\ubuntu") }, Exists);
            Assert.Single(distros);
            Assert.Equal(@"C:\wsl\ubuntu\ext4.vhdx", distros[0].VhdPath);
        }

        [Fact]
        public void HonorsACustomVhdFileName()
        {
            IReadOnlyList<WslDistro> distros = WslDistroCatalog.FromRegistrations(new[] { Registration("Custom", vhd: "disk.vhdx") }, Exists);
            Assert.Equal(@"C:\wsl\x\disk.vhdx", distros[0].VhdPath);
        }

        [Fact]
        public void SkipsWsl1HelperUnfinishedAndMissingDisks()
        {
            LxssRegistration[] registrations =
            {
                Registration("OldWsl1", version: 1),
                Registration(WslDistroCatalog.HelperName),
                Registration("Installing", state: 3),
                Registration("NoDisk", @"C:\wsl\missing"),
                Registration("Good"),
            };
            IReadOnlyList<WslDistro> distros = WslDistroCatalog.FromRegistrations(registrations, path => path.Contains("missing") ? null : (long?)1);
            Assert.Equal(new[] { "Good" }, distros.Select(d => d.Name).ToArray());
        }

        [Fact]
        public void SortsByNameAndFlagsDockerDesktop()
        {
            IReadOnlyList<WslDistro> distros = WslDistroCatalog.FromRegistrations(new[] { Registration("docker-desktop"), Registration("Alpine") }, Exists);
            Assert.Equal("Alpine", distros[0].Name);
            Assert.True(distros[1].IsDockerDesktop);
        }

        [Fact]
        public void DetectsALeftoverHelper()
        {
            Assert.True(WslDistroCatalog.IsHelperRegistered(new[] { Registration(WslDistroCatalog.HelperName.ToLowerInvariant()) }));
            Assert.False(WslDistroCatalog.IsHelperRegistered(new[] { Registration("Ubuntu") }));
        }
    }
}
