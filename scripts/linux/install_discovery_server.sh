#!/usr/bin/env bash
set -euo pipefail

cat >&2 <<'EOF'
[DEPRECATED] The Discovery RMM server installer has moved to a dedicated repository:
  https://github.com/pedrostefanogv/DiscoveryRMM_Installer

Please use the new canonical install command:
  bash -c "$(curl -fsSL https://raw.githubusercontent.com/pedrostefanogv/DiscoveryRMM_Installer/main/install.sh)"

To update an existing installation:
  bash -c "$(curl -fsSL https://raw.githubusercontent.com/pedrostefanogv/DiscoveryRMM_Installer/main/install.sh)" -- --mode update
EOF

exit 1
