#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "${SCRIPT_DIR}/.." && pwd)"
PLUGIN_DIR="/var/lib/jellyfin/plugins/ViceBladeSync_1.0.0.0"

echo "==> Building Jellyfin.Plugin.ViceBladeSync (Release, net10.0)..."
cd "${REPO_ROOT}"
dotnet build Jellyfin.Plugin.ViceBladeSync/Jellyfin.Plugin.ViceBladeSync.csproj -c Release

DLL_PATH="${REPO_ROOT}/Jellyfin.Plugin.ViceBladeSync/bin/Release/net10.0/Jellyfin.Plugin.ViceBladeSync.dll"
if [[ ! -f "${DLL_PATH}" ]]; then
    echo "ERROR: Built DLL not found at ${DLL_PATH}" >&2
    exit 1
fi

echo "==> Installing plugin into ${PLUGIN_DIR} (atomic inode swap)..."
sudo mkdir -p "${PLUGIN_DIR}"
# Jellyfin writes into the plugins root (.jellyfin-plugin); a root-owned dir makes it crash on startup.
sudo chown jellyfin:jellyfin "$(dirname "${PLUGIN_DIR}")"
sudo cp -f "${DLL_PATH}" "${PLUGIN_DIR}/Jellyfin.Plugin.ViceBladeSync.dll.new"
sudo chown jellyfin:jellyfin "${PLUGIN_DIR}/Jellyfin.Plugin.ViceBladeSync.dll.new"
sudo chmod 644 "${PLUGIN_DIR}/Jellyfin.Plugin.ViceBladeSync.dll.new"
sudo mv -f "${PLUGIN_DIR}/Jellyfin.Plugin.ViceBladeSync.dll.new" "${PLUGIN_DIR}/Jellyfin.Plugin.ViceBladeSync.dll"

sudo tee "${PLUGIN_DIR}/meta.json" >/dev/null <<'EOF'
{
  "category": "General",
  "changelog": "Initial release of ViceBladeSync 1.0.0.0",
  "description": "Server-side playback synchronizer across Android TV, Web, Desktop, Android Mobile, and iOS via ISessionManager orchestration.",
  "guid": "b8c4e36f-7f9a-4d3e-9a2d-61b8d2f40e91",
  "name": "ViceBladeSync",
  "overview": "Synchronize media playback across mixed Jellyfin clients without requiring client-side SyncPlay UI.",
  "owner": "mcollard0",
  "targetAbi": "12.0.0.0",
  "timestamp": "2026-12-27T17:20:00.0000000Z",
  "version": "1.0.0.0",
  "status": "Active",
  "autoUpdate": false,
  "imagePath": "",
  "assemblies": []
}
EOF

sudo chown -R jellyfin:jellyfin "${PLUGIN_DIR}"
sudo chmod 755 "${PLUGIN_DIR}"
sudo chmod 644 "${PLUGIN_DIR}/Jellyfin.Plugin.ViceBladeSync.dll" "${PLUGIN_DIR}/meta.json"

echo "==> Restarting jellyfin.service..."
sudo systemctl restart jellyfin.service
sleep 6
sudo systemctl is-active jellyfin.service
echo "==> ViceBladeSync installed and jellyfin.service restarted!"
