using System.Text;

namespace Discovery.Core.Helpers;

/// <summary>
/// Gera o script shell público (install.sh) para instalação do agente Discovery RMM
/// em hosts Linux com systemd (Ubuntu, Debian, RHEL, Rocky, AlmaLinux, etc.).
/// - Detecta arquitetura (amd64/arm64) e distro (.deb/.rpm/.tar.gz/ELF)
/// - Suporta curl com fallback automático para wget
/// - Valida SHA-256 (64 hex obrigatório, fail-closed) antes de instalar
/// - Escapa JSON e grava /etc/discovery-rmm/enroll.json atomicamente (0600 root:root)
/// - Configura systemd Type=notify + WatchdogSec=60s + OnFailure rollback em [Unit]
/// </summary>
public static class AgentInstallScriptLinux
{
    public const string InstallScriptPath = "/api/v1/agent-install/install.sh";

    public static string Build(string serverBaseUrl)
    {
        var baseUrl = (serverBaseUrl ?? string.Empty).Trim().TrimEnd('/');
        if (string.IsNullOrWhiteSpace(baseUrl) ||
            (!baseUrl.StartsWith("https://", StringComparison.OrdinalIgnoreCase) &&
             !baseUrl.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) ||
            baseUrl.IndexOfAny(['"', '\'', '\\', '\r', '\n', ' ', '\t', '$', '`']) >= 0)
        {
            throw new InvalidOperationException("URL pública do servidor inválida para gerar install.sh.");
        }

        var sb = new StringBuilder();
        sb.Append("""
#!/usr/bin/env bash
set -euo pipefail

# Discovery RMM Agent - Linux Installer (Headless / systemd)
# Uso (como root, ou prefixe com sudo bash se usar usuário comum):
#   curl -fsSL <SERVER>/api/v1/agent-install/install.sh | bash -s -- --enrollment='<TOKEN>@<SERVER>'
#   curl -fsSL <SERVER>/api/v1/agent-install/install.sh | bash -s -- --token='<DEPLOY_TOKEN>'
#   curl -fsSL <SERVER>/api/v1/agent-install/install.sh | bash -s -- --auto-provisioning
#   curl -fsSL <SERVER>/api/v1/agent-install/install.sh | sudo bash -s -- --enrollment='<TOKEN>@<SERVER>' --with-desktop

SERVER_URL='__SERVER_URL__'
DEPLOY_TOKEN=""
ENROLLMENT=""
AUTO_PROVISIONING=0
WITH_DESKTOP=0
INSTALL_BIN="/usr/bin/discovery-agent"
DESKTOP_BIN="/usr/bin/discovery-agent-desktop"
CONFIG_DIR="/etc/discovery-rmm"
DATA_DIR="/var/lib/discovery-rmm"
SERVICE_FILE="/etc/systemd/system/discovery-agent.service"
ROLLBACK_FILE="/etc/systemd/system/discovery-agent-rollback.service"

while [[ $# -gt 0 ]]; do
  case "$1" in
    --token=*)
      DEPLOY_TOKEN="${1#*=}"
      ;;
    --token)
      shift
      DEPLOY_TOKEN="${1:-}"
      ;;
    --enrollment=*)
      ENROLLMENT="${1#*=}"
      ;;
    --enrollment)
      shift
      ENROLLMENT="${1:-}"
      ;;
    --server=*)
      SERVER_URL="${1#*=}"
      SERVER_URL="${SERVER_URL%/}"
      ;;
    --server)
      shift
      SERVER_URL="${1:-}"
      SERVER_URL="${SERVER_URL%/}"
      ;;
    --auto-provisioning)
      AUTO_PROVISIONING=1
      ;;
    --with-desktop)
      WITH_DESKTOP=1
      ;;
    *)
      echo "[discovery] Aviso: argumento ignorado: $1" >&2
      ;;
  esac
  shift || true
done

if [[ "${EUID:-$(id -u)}" -ne 0 ]]; then
  echo "[discovery] Erro: execute como root (ex.: bash como root ou sudo bash)." >&2
  exit 1
fi

if ! command -v systemctl >/dev/null 2>&1; then
  echo "[discovery] Erro: systemd (systemctl) nao encontrado neste host." >&2
  exit 1
fi

# Se --token recebeu formato token@servidor, normaliza para ENROLLMENT
if [[ -z "${ENROLLMENT}" && "${DEPLOY_TOKEN}" == *"@"* ]]; then
  ENROLLMENT="${DEPLOY_TOKEN}"
  DEPLOY_TOKEN=""
fi

# Se --enrollment trouxe @https://..., extrai SERVER_URL caso vazio
if [[ -n "${ENROLLMENT}" && "${ENROLLMENT}" == *"@"* ]]; then
  ENROLL_HOST="${ENROLLMENT#*@}"
  if [[ "${ENROLL_HOST}" == http://* || "${ENROLL_HOST}" == https://* ]]; then
    SERVER_URL="${ENROLL_HOST%/}"
  fi
fi

if [[ -z "${SERVER_URL}" || ! "${SERVER_URL}" =~ ^https?://[^[:space:]\"\'\\]+$ ]]; then
  echo "[discovery] Erro: URL do servidor invalida ou ausente (--server=https://...)." >&2
  exit 1
fi

RAW_ARCH="$(uname -m)"
case "${RAW_ARCH}" in
  x86_64|amd64) ARCH="amd64" ;;
  aarch64|arm64) ARCH="arm64" ;;
  *)
    echo "[discovery] Erro: arquitetura nao suportada: ${RAW_ARCH}" >&2
    exit 1
    ;;
esac

fetch_file() {
  local url="$1"
  local dest="$2"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL --retry 3 --retry-delay 2 -o "${dest}" "${url}"
  elif command -v wget >/dev/null 2>&1; then
    wget -q --tries=3 --waitretry=2 -O "${dest}" "${url}"
  else
    echo "[discovery] Erro: nem curl nem wget encontrados." >&2
    exit 1
  fi
}

fetch_text() {
  local url="$1"
  if command -v curl >/dev/null 2>&1; then
    curl -fsSL --retry 3 --retry-delay 2 "${url}"
  elif command -v wget >/dev/null 2>&1; then
    wget -qO- --tries=3 --waitretry=2 "${url}"
  else
    echo "[discovery] Erro: nem curl nem wget encontrados." >&2
    exit 1
  fi
}

json_escape() {
  local s="$1"
  s="${s//\\/\\\\}"
  s="${s//\"/\\\"}"
  s="${s//$'\t'/\\t}"
  s="${s//$'\r'/\\r}"
  s="${s//$'\n'/\\n}"
  s="${s//$'\b'/\\b}"
  s="${s//$'\f'/\\f}"
  printf '%s' "${s}" | tr -d '\000-\037'
}

TMP_DIR="$(mktemp -d /tmp/discovery-install.XXXXXX)"
chmod 0755 "${TMP_DIR}"
SECRET_TMP_DIR="${TMP_DIR}/private"
mkdir -p "${SECRET_TMP_DIR}"
chmod 0700 "${SECRET_TMP_DIR}"
cleanup() { rm -rf "${TMP_DIR}"; }
trap cleanup EXIT

DOWNLOAD_URL="${SERVER_URL}/api/v1/download/agent?platform=linux&architecture=${ARCH}"
SHA_URL="${SERVER_URL}/api/v1/download/agent/sha256?platform=linux&architecture=${ARCH}"
ARTIFACT_PATH="${TMP_DIR}/discovery-agent-artifact"

echo "[discovery] Detectado: arch=${ARCH}"
echo "[discovery] Baixando artefato de ${DOWNLOAD_URL} ..."
fetch_file "${DOWNLOAD_URL}" "${ARTIFACT_PATH}"

EXPECTED_SHA="$(fetch_text "${SHA_URL}" | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]')"
if [[ ! "${EXPECTED_SHA}" =~ ^[0-9a-f]{64}$ ]]; then
  echo "[discovery] Erro: SHA-256 esperado ausente ou invalido (fail-closed)." >&2
  exit 1
fi
ACTUAL_SHA="$(sha256sum "${ARTIFACT_PATH}" | awk '{print $1}' | tr '[:upper:]' '[:lower:]')"

if [[ "${EXPECTED_SHA}" != "${ACTUAL_SHA}" ]]; then
  echo "[discovery] Erro: SHA-256 divergente (esperado=${EXPECTED_SHA}, obtido=${ACTUAL_SHA})." >&2
  exit 1
fi
echo "[discovery] SHA-256 verificado: ${ACTUAL_SHA}"

mkdir -p "${CONFIG_DIR}" "${DATA_DIR}"
chmod 0700 "${CONFIG_DIR}" "${DATA_DIR}"
chown root:root "${CONFIG_DIR}" "${DATA_DIR}"

# Grava arquivo de enrollment ANTES de instalar .deb/.rpm ou iniciar o servico,
# garantindo que postinstall.sh (que reinicia o servico) ja encontre enroll.json.
if [[ -n "${ENROLLMENT}" || -n "${DEPLOY_TOKEN}" || "${AUTO_PROVISIONING}" -eq 1 ]]; then
  ENROLL_FILE="${CONFIG_DIR}/enroll.json"
  ENROLL_TMP="${SECRET_TMP_DIR}/enroll.json"
  ESC_SERVER="$(json_escape "${SERVER_URL}")"
  ESC_TOKEN="$(json_escape "${DEPLOY_TOKEN}")"
  ESC_ENROLL="$(json_escape "${ENROLLMENT}")"
  AUTO_BOOL="$([[ "${AUTO_PROVISIONING}" -eq 1 ]] && echo "true" || echo "false")"
  (
    umask 077
    printf '{\n  "serverUrl": "%s",\n  "deployToken": "%s",\n  "enrollment": "%s",\n  "autoProvisioning": %s\n}\n' \
      "${ESC_SERVER}" "${ESC_TOKEN}" "${ESC_ENROLL}" "${AUTO_BOOL}" > "${ENROLL_TMP}"
  )
  rm -f "${ENROLL_FILE}"
  install -m 0600 -o root -g root "${ENROLL_TMP}" "${ENROLL_FILE}"
fi

install_binary_direct() {
  install -m 0755 -o root -g root "$1" "${INSTALL_BIN}"
  if command -v restorecon >/dev/null 2>&1; then
    restorecon -F "${INSTALL_BIN}" >/dev/null 2>&1 || true
  fi
}

# Detecta se o artefato baixado eh .deb, .rpm, .tar.gz ou ELF direto (fail-closed)
FILE_HEADER="$(od -An -tx1 -N4 "${ARTIFACT_PATH}" | tr -d ' \n')"
if [[ "${FILE_HEADER}" == "213c6172" ]]; then
  mv "${ARTIFACT_PATH}" "${TMP_DIR}/discovery-agent.deb"
  chmod 0644 "${TMP_DIR}/discovery-agent.deb"
  DEBIAN_FRONTEND=noninteractive apt-get install -y "${TMP_DIR}/discovery-agent.deb"
elif [[ "${FILE_HEADER}" == "edabeedb" ]]; then
  mv "${ARTIFACT_PATH}" "${TMP_DIR}/discovery-agent.rpm"
  chmod 0644 "${TMP_DIR}/discovery-agent.rpm"
  if command -v dnf >/dev/null 2>&1; then
    dnf install -y "${TMP_DIR}/discovery-agent.rpm"
  else
    rpm -Uvh "${TMP_DIR}/discovery-agent.rpm"
  fi
elif [[ "${FILE_HEADER}" == 1f8b* ]]; then
  mkdir -p "${TMP_DIR}/extract"
  tar -xzf "${ARTIFACT_PATH}" -C "${TMP_DIR}/extract"
  BIN_FOUND="$(find "${TMP_DIR}/extract" -type f \( -name 'discovery-agent*' -o -name 'discovery-service*' \) | head -n1)"
  if [[ -z "${BIN_FOUND}" ]]; then
    echo "[discovery] Erro: binario nao encontrado no tarball." >&2
    exit 1
  fi
  BIN_HEADER="$(od -An -tx1 -N4 "${BIN_FOUND}" | tr -d ' \n')"
  if [[ "${BIN_HEADER}" != "7f454c46" ]]; then
    echo "[discovery] Erro: arquivo extraido do tarball nao eh um binario ELF valido (header=${BIN_HEADER})." >&2
    exit 1
  fi
  install_binary_direct "${BIN_FOUND}"
elif [[ "${FILE_HEADER}" == "7f454c46" ]]; then
  install_binary_direct "${ARTIFACT_PATH}"
else
  echo "[discovery] Erro: formato de artefato nao reconhecido (header=${FILE_HEADER}, esperado .deb/.rpm/.tar.gz/ELF)." >&2
  exit 1
fi

# Grava unit systemd caso o pacote nao tenha instalado
if [[ ! -f "${SERVICE_FILE}" ]]; then
  cat > "${SERVICE_FILE}" <<'UNIT'
[Unit]
Description=Discovery RMM Agent
After=network-online.target time-sync.target
Wants=network-online.target
StartLimitIntervalSec=300
StartLimitBurst=5
OnFailure=discovery-agent-rollback.service

[Service]
Type=notify
NotifyAccess=main
ExecStart=/usr/bin/discovery-agent --service
WorkingDirectory=/var/lib/discovery-rmm
ConfigurationDirectory=discovery-rmm
ConfigurationDirectoryMode=0700
StateDirectory=discovery-rmm
StateDirectoryMode=0700
RuntimeDirectory=discovery-rmm
RuntimeDirectoryMode=0700
Restart=always
RestartSec=5s
WatchdogSec=60s
TimeoutStartSec=30s
TimeoutStopSec=30s
KillMode=process
UMask=0077
NoNewPrivileges=no
PrivateTmp=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectKernelLogs=yes
ProtectClock=yes
ProtectControlGroups=no
LockPersonality=yes
RestrictRealtime=yes
RestrictSUIDSGID=no
SystemCallArchitectures=native
LimitNOFILE=65536
OOMScoreAdjust=-500
StandardOutput=journal
StandardError=journal
SyslogIdentifier=discovery-agent

[Install]
WantedBy=multi-user.target
UNIT
fi

if [[ ! -f "${ROLLBACK_FILE}" ]]; then
  cat > "${ROLLBACK_FILE}" <<'RBUNIT'
[Unit]
Description=Discovery RMM Agent Rollback

[Service]
Type=oneshot
ExecStart=/bin/sh -c 'if [ -f /usr/bin/discovery-agent.bak ]; then mv -f /usr/bin/discovery-agent.bak /usr/bin/discovery-agent && chmod 0755 /usr/bin/discovery-agent && (command -v restorecon >/dev/null 2>&1 && restorecon -F /usr/bin/discovery-agent || true) && systemctl restart discovery-agent; fi'
RBUNIT
fi

systemctl daemon-reload && systemctl enable discovery-agent && systemctl restart discovery-agent

install_desktop_ui() {
  local desktop_url="${SERVER_URL}/api/v1/download/agent?platform=linux&architecture=${ARCH}&artifact=desktop"
  local desktop_sha_url="${SERVER_URL}/api/v1/download/agent/sha256?platform=linux&architecture=${ARCH}&artifact=desktop"
  local desktop_tmp="${TMP_DIR}/discovery-agent-desktop-linux-${ARCH}"

  echo "[discovery] Baixando interface Desktop (Wails v3) de ${desktop_url} ..."
  if ! fetch_file "${desktop_url}" "${desktop_tmp}"; then
    echo "[discovery] Aviso: binario Desktop nao disponivel no servidor para linux/${ARCH}; mantendo apenas o servico headless." >&2
    return 0
  fi

  local d_expected_sha d_actual_sha d_header
  d_expected_sha="$(fetch_text "${desktop_sha_url}" 2>/dev/null | tr -d '[:space:]' | tr '[:upper:]' '[:lower:]' || true)"
  if [[ ! "${d_expected_sha}" =~ ^[0-9a-f]{64}$ ]]; then
    echo "[discovery] Erro: SHA-256 esperado do binario Desktop ausente ou invalido (fail-closed). O servico headless discovery-agent ja esta instalado e em execucao." >&2
    return 1
  fi
  d_actual_sha="$(sha256sum "${desktop_tmp}" | awk '{print $1}' | tr '[:upper:]' '[:lower:]')"
  if [[ "${d_expected_sha}" != "${d_actual_sha}" ]]; then
    echo "[discovery] Erro: SHA-256 divergente para binario Desktop (esperado=${d_expected_sha}, obtido=${d_actual_sha}). O servico headless discovery-agent ja esta instalado e em execucao." >&2
    return 1
  fi

  d_header="$(od -An -tx1 -N4 "${desktop_tmp}" | tr -d ' \n')"
  if [[ "${d_header}" != "7f454c46" ]]; then
    echo "[discovery] Erro: binario Desktop baixado nao eh um ELF valido (header=${d_header}). O servico headless discovery-agent ja esta instalado e em execucao." >&2
    return 1
  fi

  install -m 0755 -o root -g root "${desktop_tmp}" "${DESKTOP_BIN}"
  if command -v restorecon >/dev/null 2>&1; then
    restorecon -F "${DESKTOP_BIN}" >/dev/null 2>&1 || true
  fi

  local desktop_icon="applications-system"
  if [[ -f /usr/share/icons/hicolor/32x32/apps/discovery-agent.png ]]; then
    desktop_icon="discovery-agent"
  fi

  mkdir -p /etc/xdg/autostart /usr/share/applications
  cat > /etc/xdg/autostart/discovery-agent-desktop.desktop <<AUTOSTART
[Desktop Entry]
Type=Application
Name=DiscoveryRMM Agent
Exec=/usr/bin/discovery-agent-desktop --startup-minimized
Icon=${desktop_icon}
Terminal=false
NoDisplay=true
X-GNOME-Autostart-enabled=true
OnlyShowIn=GNOME;KDE;XFCE;LXQt;LXDE;MATE;Cinnamon;Unity;
AUTOSTART
  chmod 0644 /etc/xdg/autostart/discovery-agent-desktop.desktop

  cat > /usr/share/applications/discovery-agent.desktop <<APPENTRY
[Desktop Entry]
Type=Application
Name=DiscoveryRMM
Comment=Abrir o agente DiscoveryRMM
Exec=/usr/bin/discovery-agent-desktop --open
Icon=${desktop_icon}
Terminal=false
Categories=System;Utility;
APPENTRY
  chmod 0644 /usr/share/applications/discovery-agent.desktop

  if [[ "${desktop_icon}" == "discovery-agent" ]] && command -v gtk-update-icon-cache >/dev/null 2>&1; then
    gtk-update-icon-cache -f -t /usr/share/icons/hicolor >/dev/null 2>&1 || true
  fi
  if command -v update-desktop-database >/dev/null 2>&1; then
    update-desktop-database /usr/share/applications >/dev/null 2>&1 || true
  fi

  echo "[discovery] Interface Desktop instalada em ${DESKTOP_BIN} (SHA-256: ${d_actual_sha})."
}

if [[ "${WITH_DESKTOP}" -eq 1 ]]; then
  install_desktop_ui
elif [[ -d /usr/share/xsessions || -d /usr/share/wayland-sessions ]] || \
     systemctl list-unit-files --no-legend display-manager.service gdm.service gdm3.service lightdm.service sddm.service 2>/dev/null | grep -q .; then
  echo "[discovery] Nota: ambiente grafico detectado. Para instalar o tray icon e a UI Desktop, execute novamente com --with-desktop."
fi

echo "[discovery] Instalacao concluida. Status:"
systemctl --no-pager --full status discovery-agent || true
""");
        return sb.ToString().Replace("__SERVER_URL__", baseUrl, StringComparison.Ordinal).Replace("\r\n", "\n", StringComparison.Ordinal);
    }
}
