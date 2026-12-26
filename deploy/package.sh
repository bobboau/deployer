#!/usr/bin/env bash
# Builds the package that deploy/install.sh installs: the published server (which contains the client)
# for a Linux x64 machine that has the ASP.NET Core runtime, plus the install files.
# Usage: deploy/package.sh [output-folder]      (default: ./artifacts)
set -euo pipefail
cd "$(dirname "$0")/.."
out="$(mkdir -p "${1:-artifacts}" && cd "${1:-artifacts}" && pwd)"
version="$(git rev-parse --short HEAD 2>/dev/null || echo unknown)"
if [ -n "$(git status --porcelain 2>/dev/null)" ]; then version="$version-modified"; fi
work="$(mktemp -d)"; trap 'rm -rf "$work"' EXIT

dotnet publish src/Deployer.Server -c Release -r linux-x64 --self-contained false -o "$work/app" --nologo -v quiet
rm -f "$work/app/appsettings.Development.json"
echo "$version" > "$work/app/VERSION"
cp deploy/install.sh deploy/deployer.service deploy/apache-location.conf "$work/"
cp -r deploy/handoff "$work/handoff"

tar -C "$work" -czf "$out/deployer-package.tar.gz" app install.sh deployer.service apache-location.conf handoff
echo "$out/deployer-package.tar.gz  (version $version)"
