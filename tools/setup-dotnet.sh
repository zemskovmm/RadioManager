#!/bin/sh
set -eu
repo_root=$(CDPATH= cd -- "$(dirname -- "$0")/.." && pwd)
mkdir -p "$repo_root/.local"
curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$repo_root/.local/dotnet-install.sh"
bash "$repo_root/.local/dotnet-install.sh" --version 10.0.403 --install-dir "$repo_root/.local/dotnet" --no-path
"$repo_root/.local/dotnet/dotnet" --version
