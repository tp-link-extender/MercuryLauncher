#!/usr/bin/env bash
# Build the Linux launcher with Microsoft's .NET SDK in a container, into ./out.
#
# The .NET SDK packaged by NixOS ties the launcher to files in /nix/store, so
# it won't run on other systems. This one runs anywhere.
set -euo pipefail

cd "$(dirname "$(realpath "$0")")"
mkdir -p out

# Built from a copy, so the container leaves bin and obj here alone. The build runs code from NuGet packages with network access, so an empty Deployer directory is mounted over the real one, which holds the setup signing key.
podman run --rm \
	-v "$PWD:/src:ro" \
	--mount type=tmpfs,destination=/src/Deployer,notmpcopyup \
	-v "$PWD/out:/out" \
	-v mercury-launcher-nuget:/root/.nuget/packages \
	mcr.microsoft.com/dotnet/sdk:10.0 sh -c '
		mkdir /build
		cd /src
		cp -r ./*.fs ./*.fsproj ./*.png /build
		if [ -d Assets ]; then cp -r Assets /build; fi
		cd /build
		dotnet publish --nologo -o /tmp/out -r linux-x64
		install -m 755 /tmp/out/MercuryLauncher /out/MercuryLauncher
	'

if readelf -l out/MercuryLauncher | grep -q /nix/store; then
	echo "error: out/MercuryLauncher depends on /nix/store" >&2
	exit 1
fi
echo "Built out/MercuryLauncher"
