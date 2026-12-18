#!/usr/bin/env bash
# Runs once when the container is created (postCreateCommand in devcontainer.json).
# 1. Installs the .NET SDK that global.json pins. The image carries the newest 10.0 SDK, and global.json allows no
#    other ("rollForward": "disable"). The version is read from global.json, so it is written in one place only.
# 2. Builds the demo, which compiles the library from this repository.
set -euo pipefail

cd "$(dirname "$0")/.."

# The checkout is CRLF (.gitattributes), so the script reads a copy of global.json without carriage returns.
pinned_json="$(mktemp)"
trap 'rm -f "$pinned_json"' EXIT
tr -d '\r' < global.json > "$pinned_json"
sdk_version="$(sed -n 's/.*"version"[[:space:]]*:[[:space:]]*"\([^"]*\)".*/\1/p' "$pinned_json" | head -n 1)"

if dotnet --list-sdks | grep -q "^${sdk_version} "; then
  echo "The .NET SDK ${sdk_version} that global.json pins is already in the image."
else
  echo "Installing the .NET SDK ${sdk_version} that global.json pins..."
  dotnet_root="$(dirname "$(readlink -f "$(command -v dotnet)")")"
  installer="$(mktemp)"
  curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
  sudo bash "$installer" --jsonfile "$pinned_json" --install-dir "$dotnet_root" --skip-non-versioned-files
  rm -f "$installer"
fi

actual="$(dotnet --version)"
if [ "$actual" != "$sdk_version" ]; then
  echo "global.json asks for the .NET SDK ${sdk_version}, but dotnet runs ${actual}." >&2
  exit 1
fi

dotnet build demo/MentorAgentDemo
