# WSL Disk Compactor

WSL Disk Compactor is a Windows app that shrinks the virtual disk of a WSL 2 distro. It returns space that was freed inside Linux to the Windows drive.

![WSL Disk Compactor after a finished run](Screenshot.png)

## Why This Tool Exists

WSL 2 keeps files in a virtual disk. The disk image grows as the distro writes data, but it does not shrink when the data is deleted. Deleting files inside WSL does not free any space on the Windows drive.

WSL 3.0.1 (2026-09-29) added `wsl --manage <distro> --compact` (first available in the 2.9.8 pre-release from 2026-08-24). That gets nearly the same result as this app in about the same time. The app still has two advantages. It works with older versions of WSL. It also reclaims a little more. In testing, it recovered 2 - 8 MiB more than `--compact`.

## Requirements

- Windows 10 2004 or later or Windows 11 on x64.
- Windows 11 26H1 (build 28000) on ARM64
  - On ARM64, Windows build 27653 or later is required. Windows 26H2 (builds 26300) does not work.
  - Note that 26H1 is only available on select ARM devices, not as an upgrade for existing PCs.
- .NET Framework 4.8.1. Windows 11 22H2 and later include it.
- WSL 0.48.2 (October 2021) or later.
- Administrator rights.
- A WSL 2 distro with an ext2, ext3, or ext4 filesystem.

## Usage

1. Save any work that is open in WSL. The run shuts down WSL, including every running distro. If Docker Desktop or Visual Studio Code are running, quit them first.
2. Start `WslDiskCompactor.exe`.
3. Select a distro from the list. Only WSL 2 distros are listed.
4. Select **Compact** and confirm. The app shows each step as it runs, with a log and progress.
5. When the run finishes, the app shows how large the VHDX was before and after, and how much space was reclaimed.

**Cancel** stops the run and returns WSL to its normal state. Logs are written to `%LOCALAPPDATA%\WslDiskCompactor\logs`, and the **Open log folder** link opens that folder.

## Limitations

- A distro with a sparse VHDX is rejected, since WSL already returns freed space for those and Windows cannot compact them. To compact one anyway, run `wsl --manage <name> --set-sparse false` first.
- A VHDX with NTFS compression or encryption turned on is rejected.

## Building From Source

Building needs Windows, the .NET SDK, WSL 2, and network access to `dl-cdn.alpinelinux.org`. The project targets .NET Framework 4.8.1 and has been built with SDK 10.0.

1. Run `helper-image\build-helper.ps1`. It imports a pinned Alpine minirootfs (the SHA-256 checksum is verified) as a throwaway WSL distro, installs the pinned packages listed in `helper-image\setup.sh`, and exports the result to `helper-image\out\wsl-compactor-helper-<arch>.tar.gz`. It does not need administrator rights. Use `-Proxy <url>` if the network requires a proxy. Run `build-helper.ps1` on both an x64 and an ARM64 system to get both.
2. Run `build.bat` for a Debug build or `build.bat /r` for a Release build. The result is `src\WslDiskCompactor\bin\<Configuration>\net481\WslDiskCompactor.exe`.
3. Run the tests with `dotnet test tests\WslDiskCompactor.Tests`.

The build fails if the x64 helper image is missing. If the ARM64 image is missing, then the build only warns, and the exe reports an error when it runs on ARM64.

`setup.sh` runs inside the build distro, so each architecture has to be built on a machine of that architecture. To include ARM64, run `build-helper.ps1` on an ARM64 machine and copy its `helper-image\out` folder to the build machine. Use `-WslVersion 1` on an ARM64 machine that cannot run WSL 2 (Ex: a VM without nested virtualization). The app imports the helper as WSL 2 either way.

The exe is self-contained: it embeds the WPF-UI assemblies and the helper images.

To publish a release, also run `helper-image\build-source-bundle.ps1` after both helper images are in `helper-image\out`. It reads the package list from the images, looks for the packages licensed under the GPL, LGPL, or MPL, downloads their source archives from `distfiles.alpinelinux.org` and their build recipes from `gitlab.alpinelinux.org`, checks the archives against the SHA-512 sums in the recipes, and writes `helper-image\out\oss-sources.tar.gz` with `THIRD-PARTY-NOTICES.txt` included inside. Publish that file next to the exe, because it holds the source code that those licenses require. It accepts `-Proxy <url>` too.

## How It Works

Windows can compact a VHDX, but it reclaims only the blocks that are entirely zero or that the guest has marked as unused. ext4 does not zero the blocks of deleted files, so unless something zeroes or discards them, they look used from the outside. Therefore, compacting alone reclaims little.

To solve this, the app zeroes the free space of the ext4 filesystem first and compacts the VHDX afterwards. The zeroing tool (`zerofree`) needs a filesystem that is not mounted read-write. As such, the app attaches the disk to a small helper distro as a raw block device.

`wsl --manage <distro> --compact` uses a slightly different algorithm. It marks the free blocks as unused with `e2fsck -E discard`, which UNMAPs the unused blocks, and then compacts the disk image. The zeroing technique reclaims a little more, most likely because UNMAP cannot release a free fragment smaller than a 1 MiB VHDX block, while zeroing can leave such a block entirely zero. In testing, it recovered 2 - 8 MiB after a `--compact` run immediately before it.

A run performs these steps in order:

1. Check the prerequisites. The app must be elevated, and the VHDX must exist and must not be sparse, compressed, or encrypted. WSL must be new enough to support `wsl --version`, and the app must contain a helper image for this machine.
2. Shut down WSL with `wsl --shutdown`. This stops every running distro.
3. Register the helper distro and start it. The helper is a small Alpine Linux root filesystem that is embedded in the app.
4. Attach the target VHDX with `wsl --mount --vhd --bare`. The disk appears in the helper distro as a block device, and WSL does not mount its filesystem.
5. Run `e2fsck -f -p` on the device. If it finds an error that it cannot fix, the run stops and the disk is not changed.
6. Run `zerofree` on the device to overwrite the free blocks with zeroes.
7. Run `e2fsck -f -n` as a read-only check. A failure here is reported as a warning.
8. Detach the disk, unregister the helper distro, and shut down WSL again.
9. Compact the detached VHDX with the Windows virtual disk API (`CompactVirtualDisk`). As such, Optimize-VHD and the Hyper-V PowerShell module are not needed.

Once step 1 passes, step 8 runs even if a later step fails or the run is cancelled. If step 8 cannot unregister the helper distro or shut down WSL, then the run ends before compaction and the app reports the error.

Each run is recorded in `%LOCALAPPDATA%\WslDiskCompactor\pending.json` until step 8 succeeds. If the app or the machine stops in the middle of a run, then the next launch finds the leftover record or helper distro and offers to clean up.

## Third-Party Software

[THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) lists the third-party software in the exe, with its copyright notices, license texts, and source locations.

The app embeds [WPF-UI](https://github.com/lepoco/wpfui), which is licensed under the MIT License.

The helper image is an Alpine Linux root filesystem with `busybox`, `e2fsprogs`, and `zerofree`. These packages are licensed under the GPL and other licenses. The notices file lists every package in the image with its license and says where the corresponding source code is available. The helper distro has automount and Windows interop turned off, and WSL does not generate network configuration for it.

## License

WSL Disk Compactor is licensed under the MIT License. See [LICENSE](LICENSE). Each source file carries an SPDX identifier. The third-party components above keep their own licenses.
