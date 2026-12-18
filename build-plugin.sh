#!/usr/bin/env bash
# Builds the .NET Jellyfin plugin and produces the two distributable zips
# referenced by manifest.json. Requires the .NET 10 SDK.
set -euo pipefail

repo="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
project="$repo/Jellyfin.Plugin.ProfanityFilter/Jellyfin.Plugin.ProfanityFilter.csproj"
dist="$repo/dist"
mkdir -p "$dist"

dotnet_bin="${DOTNET_BIN:-dotnet}"
if ! command -v "$dotnet_bin" >/dev/null 2>&1 && [ -x "$HOME/.dotnet/dotnet" ]; then
    dotnet_bin="$HOME/.dotnet/dotnet"
fi

"$dotnet_bin" build "$project" -c Release

python3 - "$repo" <<'PY'
from pathlib import Path
import hashlib
import sys
import zipfile

base = Path(sys.argv[1])
for framework, abi in (("net10.0", "12.0.0.0"), ("net9.0", "10.11.0.0")):
    dll = base / "Jellyfin.Plugin.ProfanityFilter/bin/Release" / framework / "Jellyfin.Plugin.ProfanityFilter.dll"
    archive = base / "dist" / f"Jellyfin.Plugin.ProfanityFilter-{abi}.zip"
    with zipfile.ZipFile(archive, "w", zipfile.ZIP_DEFLATED) as zf:
        zf.write(dll, dll.name)
    print(f"{archive.name}: md5={hashlib.md5(archive.read_bytes()).hexdigest()}")
PY

echo "Update the checksum values in manifest.json if the DLLs changed."
