#!/bin/sh
# Copyright (c) 2026 Intel Corporation
# SPDX-License-Identifier: MIT
# Runs as root inside the temporary build distro. $1 is the path to write THIRD-PARTY-NOTICES to.
# Pins come from the Alpine v3.25 branch. When a pin disappears from the mirror, bump it here.
set -eu

notices_out="${1:-}"

apk update
apk add --no-cache \
    busybox=1.38.0-r9 \
    e2fsprogs=1.47.4-r0 \
    e2fsprogs-extra=1.47.4-r0 \
    zerofree=1.1.1-r1

for tool in e2fsck dumpe2fs zerofree; do
    path="$(command -v "$tool")" || { echo "setup.sh: $tool is missing from the image" >&2; exit 1; }
    echo "setup.sh: $tool -> $path"
done

# Everything the helper needs is on its own disk. It must not touch the host or the network.
cat > /etc/wsl.conf <<'EOF'
[boot]
systemd=false

[automount]
enabled=false
mountFsTab=false

[interop]
enabled=false
appendWindowsPath=false

[network]
generateHosts=false
generateResolvConf=false

[user]
default=root
EOF

notices=/usr/share/doc/wsl-compactor-helper/THIRD-PARTY-NOTICES.txt
mkdir -p "$(dirname "$notices")"
{
    echo "The WSL Disk Compactor helper image is an Alpine Linux root filesystem."
    echo "Each package below is distributed under the license shown in parentheses."
    echo "The license texts, the copyright notices, and the locations of the"
    echo "corresponding source code are in THIRD-PARTY-NOTICES.txt."
    echo
    echo "package arch {origin} (license)"
    apk list -I | sed 's/ \[installed\]$//' | sort
} > "$notices"

if [ -n "$notices_out" ]; then
    cp "$notices" "$notices_out"
fi

rm -rf /var/cache/apk/* /root/.ash_history /etc/resolv.conf
