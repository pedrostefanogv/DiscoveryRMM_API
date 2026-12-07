#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR=""
LOCAL_INSTALLER_PATH=""
if [[ -n "${BASH_SOURCE[0]:-}" ]]; then
  SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
  LOCAL_INSTALLER_PATH="$SCRIPT_DIR/install_discovery_server.sh"
fi

BS_RESET=""
BS_BOLD=""
BS_DIM=""
BS_RED=""
BS_GREEN=""
BS_YELLOW=""
BS_CYAN=""

init_bootstrap_ui_colors() {
  if [[ -t 2 && -z "${NO_COLOR:-}" && "${TERM:-dumb}" != "dumb" ]]; then
    BS_RESET=$'\033[0m'
    BS_BOLD=$'\033[1m'
    BS_DIM=$'\033[2m'
    BS_RED=$'\033[31m'
    BS_GREEN=$'\033[32m'
    BS_YELLOW=$'\033[33m'
    BS_CYAN=$'\033[36m'
  else
    BS_RESET=""
    BS_BOLD=""
    BS_DIM=""
    BS_RED=""
    BS_GREEN=""
    BS_YELLOW=""
    BS_CYAN=""
  fi
}

init_bootstrap_ui_colors

bootstrap_clear_screen() {
  if [[ "${non_interactive:-0}" -eq 0 && -t 2 && "${TERM:-dumb}" != "dumb" && -z "${DISCOVERY_NO_CLEAR:-}" ]]; then
    printf '\033[2J\033[H' >&2
  fi
}

bootstrap_divider() {
  local thin_line="----------------------------------------"
  if [[ -t 2 && "${LC_ALL:-${LANG:-}}" =~ [Uu][Tt][Ff]-?8 ]]; then
    thin_line="────────────────────────────────────────────────────────────"
  fi
  printf '%s%s%s\n' "$BS_DIM" "$thin_line" "$BS_RESET" >&2
}

log() {
  printf '%s[bootstrap]%s %s\n' "$BS_CYAN" "$BS_RESET" "$*"
}

warn() {
  printf '%s[bootstrap][aviso]%s %s\n' "$BS_YELLOW" "$BS_RESET" "$*" >&2
}

fail() {
  printf '%s[bootstrap][erro]%s %s\n' "$BS_RED" "$BS_RESET" "$*" >&2
  exit 1
}

require_cmd() {
  command -v "$1" >/dev/null 2>&1 || fail "Comando obrigatorio ausente: $1"
}

run_privileged() {
  if [[ "$EUID" -eq 0 ]]; then
    "$@"
    return
  fi

  if command -v sudo >/dev/null 2>&1; then
    sudo "$@"
    return
  fi

  return 1
}

ensure_bootstrap_command() {
  local command_name="$1"
  shift

  if command -v "$command_name" >/dev/null 2>&1; then
    return
  fi

  if ! command -v apt-get >/dev/null 2>&1; then
    fail "Comando obrigatorio ausente: $command_name. Instale os pacotes: $*"
  fi

  warn "Comando '$command_name' ausente; tentando instalar pacotes: $*"
  if ! run_privileged env DEBIAN_FRONTEND=noninteractive apt-get update -y; then
    fail "Nao foi possivel atualizar a lista de pacotes para instalar: $*"
  fi

  if ! run_privileged env DEBIAN_FRONTEND=noninteractive apt-get install -y "$@"; then
    fail "Nao foi possivel instalar os pacotes: $*"
  fi

  require_cmd "$command_name"
}

ensure_bootstrap_dependencies() {
  require_cmd bash
  ensure_bootstrap_command mktemp coreutils
  ensure_bootstrap_command git git ca-certificates
  if [[ -f /etc/os-release ]]; then
    local os_id
    os_id="$(. /etc/os-release && printf '%s' "${ID:-}" | tr '[:upper:]' '[:lower:]')"
    case "$os_id" in
      ubuntu|debian) ;;
      *) fail "Sistema operacional nao suportado: ${os_id}. O instalador requer Ubuntu ou Debian." ;;
    esac
  else
    fail "Sistema operacional nao suportado: /etc/os-release nao encontrado."
  fi
}

detect_system_architecture() {
  local arch=""

  if command -v dpkg >/dev/null 2>&1; then
    arch="$(dpkg --print-architecture 2>/dev/null || true)"
  fi

  if [[ -z "$arch" ]]; then
    arch="$(uname -m 2>/dev/null || true)"
  fi

  printf '%s' "$arch"
}

map_arch_to_dotnet_runtime() {
  local arch_raw="${1:-}"
  local arch
  arch="$(printf '%s' "$arch_raw" | tr '[:upper:]' '[:lower:]')"

  case "$arch" in
    amd64|x86_64)
      printf 'linux-x64'
      ;;
    arm64|aarch64)
      printf 'linux-arm64'
      ;;
    *)
      return 1
      ;;
  esac
}

BOOTSTRAP_BACK_RC=10

is_bootstrap_back_input() {
  local raw="${1:-}"
  local normalized
  normalized="$(printf '%s' "$raw" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
  case "$normalized" in
    voltar|back|\<) return 0 ;;
    *) return 1 ;;
  esac
}

is_valid_branch_syntax() {
  local raw="${1:-}"
  [[ "$raw" =~ ^[A-Za-z0-9][A-Za-z0-9._/-]*$ ]] || return 1
  [[ "$raw" != *..* ]] || return 1
  return 0
}

normalize_branch() {
  local raw="$1"
  local normalized
  normalized="$(printf '%s' "$raw" | tr '[:upper:]' '[:lower:]')"

  case "$normalized" in
    lts|release|beta|dev)
      printf '%s' "$normalized"
      return
      ;;
  esac

  # Sem '-' inicial (injecao de flag em `git clone -b`) e sem '..' (traversal).
  is_valid_branch_syntax "$raw" || fail "Branch invalida: $raw"
  printf '%s' "$raw"
}

is_maintenance_mode() {
  local mode_raw="${1:-}"
  local mode
  mode="$(printf '%s' "$mode_raw" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
  case "$mode" in
    maintenance|advanced|manutencao) return 0 ;;
    *) return 1 ;;
  esac
}

installer_supports_maintenance() {
  local installer_path="$1"
  [[ -f "$installer_path" ]] || return 1
  grep -Eq 'apply_maintenance_mode|--maintenance|maintenance|manutencao' "$installer_path"
}

exec_installer() {
  local installer_path="$1"
  shift

  log "Executando instalador"
  # `${VAR:-}` e obrigatorio: o fast-path de maintenance executa esta funcao
  # ANTES da deteccao de runtime (com set -u, referenciar var unset aborta).
  # Nao usa `exec` mesmo em --non-interactive para que o trap cleanup_bootstrap_workdir
  # sempre limpe /tmp/discovery-bootstrap.* ao finalizar.
  local rc=0
  env \
    DISCOVERY_FROM_BOOTSTRAP=1 \
    DISCOVERY_DOTNET_RUNTIME="${DISCOVERY_DOTNET_RUNTIME:-}" \
    DISCOVERY_GIT_BRANCH="$BOOTSTRAP_BRANCH" \
    DISCOVERY_RELEASE_CHANNEL="$BOOTSTRAP_BRANCH" \
    bash "$installer_path" "$@" || rc=$?
  return "$rc"
}

bootstrap_header() {
  local title="$1"
  local step_label="${2:-}"
  local heavy_line="========================================"
  local thin_line="----------------------------------------"
  if [[ -t 2 && "${LC_ALL:-${LANG:-}}" =~ [Uu][Tt][Ff]-?8 ]]; then
    heavy_line="════════════════════════════════════════════════════════════"
    thin_line="────────────────────────────────────────────────────────────"
  fi

  bootstrap_clear_screen
  printf '%s%s%s\n' "$BS_CYAN" "$heavy_line" "$BS_RESET" >&2
  if [[ -n "$step_label" ]]; then
    printf ' %sDiscovery RMM%s %s· Etapa %s%s\n' "$BS_BOLD" "$BS_RESET" "$BS_DIM" "$step_label" "$BS_RESET" >&2
  else
    printf ' %sDiscovery RMM%s %s· Assistente%s\n' "$BS_BOLD" "$BS_RESET" "$BS_DIM" "$BS_RESET" >&2
  fi
  printf '%s%s%s\n' "$BS_DIM" "$thin_line" "$BS_RESET" >&2
  printf ' %s%s%s\n' "$BS_BOLD" "$title" "$BS_RESET" >&2
  printf '%s%s%s\n' "$BS_DIM" "$thin_line" "$BS_RESET" >&2
}

_bootstrap_svc_badge() {
  local svc="$1"
  local state="unknown"
  state="$(systemctl is-active "$svc" 2>/dev/null || true)"
  case "$state" in
    active) printf '%s●%s %s' "$BS_GREEN" "$BS_RESET" "$svc" ;;
    activating|reloading) printf '%s◐%s %s' "$BS_YELLOW" "$BS_RESET" "$svc" ;;
    *) printf '%s○%s %s' "$BS_RED" "$BS_RESET" "$svc" ;;
  esac
}

bootstrap_render_status_panel() {
  local env_file="/etc/discovery-api/discovery.env"
  local branch="" storage_mode=""
  if run_privileged test -f "$env_file" 2>/dev/null; then
    while IFS='=' read -r k v; do
      case "$k" in
        DISCOVERY_GIT_BRANCH) branch="$v" ;;
        DISCOVERY_OBJECT_STORAGE_MODE) storage_mode="$v" ;;
      esac
    done < <(run_privileged awk '
      /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
      {
        sub(/\r$/, "")
        eq = index($0, "=")
        if (eq <= 1) next
        k = substr($0, 1, eq - 1)
        if (k == "DISCOVERY_GIT_BRANCH" || k == "DISCOVERY_OBJECT_STORAGE_MODE") {
          print k "=" substr($0, eq + 1)
        }
      }
    ' "$env_file" 2>/dev/null || true)
  fi

  local svc_line="" svc
  for svc in discovery-api nginx nats-server postgresql redis-server; do
    svc_line+="$(_bootstrap_svc_badge "$svc")  "
  done
  if [[ "$storage_mode" == "rustfs" ]] || systemctl list-unit-files rustfs.service --no-legend 2>/dev/null | grep -q .; then
    svc_line+="$(_bootstrap_svc_badge "rustfs")  "
  fi
  if systemctl list-unit-files cloudflared.service --no-legend 2>/dev/null | grep -q .; then
    svc_line+="$(_bootstrap_svc_badge "cloudflared")  "
  fi

  local disk_free="n/d"
  [[ -d /opt ]] && disk_free="$(df -hP /opt 2>/dev/null | awk 'NR==2 {print $4 " livre (" $5 " usado)"}' || true)"

  printf '%s Status do servidor:%s %s\n' "$BS_BOLD" "$BS_RESET" "$svc_line" >&2
  printf ' %sBranch:%s %s | %sDisco /opt:%s %s\n' "$BS_DIM" "$BS_RESET" "${branch:-n/d}" "$BS_DIM" "$BS_RESET" "${disk_free:-n/d}" >&2
  bootstrap_divider
}

choose_branch_interactive() {
  local current_mode="${1:-}"

  local detected_branch=""
  local detected_label=""
  local default_idx="2"

  if [[ "$current_mode" == "update" || "$current_mode" == "nats" ]]; then
    if run_privileged test -f /etc/discovery-api/discovery.env 2>/dev/null; then
      detected_branch="$(run_privileged awk -F= '/^DISCOVERY_GIT_BRANCH=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
      if [[ -z "$detected_branch" ]]; then
        detected_branch="$(run_privileged awk -F= '/^DISCOVERY_RELEASE_CHANNEL=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
      fi
      if [[ -z "$detected_branch" ]]; then
        local api_source="/opt/discovery-api/source"
        if run_privileged test -d "$api_source/.git" 2>/dev/null; then
          detected_branch="$(run_privileged git -C "$api_source" rev-parse --abbrev-ref HEAD 2>/dev/null || true)"
          [[ "$detected_branch" == "HEAD" ]] && detected_branch=""
        fi
      fi
    fi
    if [[ -n "$detected_branch" ]]; then
      detected_label="$detected_branch"
      case "$(printf '%s' "$detected_branch" | tr '[:upper:]' '[:lower:]')" in
        lts)     default_idx="1" ;;
        release) default_idx="2" ;;
        beta)    default_idx="3" ;;
        dev)     default_idx="4" ;;
        *)
          default_idx="5"
          detected_label="$detected_branch (custom)"
          ;;
      esac
    fi
  fi

  local menu_notice=""
  while true; do
    bootstrap_header "Canal/branch de instalacao" "2/2"
    echo "Selecione o canal/branch:" >&2
    printf '  %s1)%s lts     - suporte longo prazo\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s2)%s release - canal estavel\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s3)%s beta    - novidades em teste\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s4)%s dev     - desenvolvimento\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s5)%s custom  - informar branch manualmente\n' "$BS_BOLD" "$BS_RESET" >&2
    bootstrap_divider
    if [[ -n "$detected_branch" ]]; then
      printf ' %sBranch atual detectado:%s %s\n' "$BS_DIM" "$BS_RESET" "${detected_label}" >&2
      printf ' %sPressione Enter para manter ou digite nova opcao para alterar.%s\n' "$BS_DIM" "$BS_RESET" >&2
    else
      printf ' %sDica: digite o numero ou o nome (ex: release).%s\n' "$BS_DIM" "$BS_RESET" >&2
    fi
    printf ' %sDica: digite '\''voltar'\'' (ou '\''<'\'') para retornar ao modo de operacao. Padrao: [%s].%s\n' "$BS_DIM" "${default_idx}" "$BS_RESET" >&2
    if [[ -n "$menu_notice" ]]; then
      printf '\n%s%s%s\n' "$BS_YELLOW" "$menu_notice" "$BS_RESET" >&2
      menu_notice=""
    fi

    local selected_option=""
    read -r -p "Opcao [${default_idx}]: " selected_option || return "$BOOTSTRAP_BACK_RC"
    if is_bootstrap_back_input "$selected_option"; then
      return "$BOOTSTRAP_BACK_RC"
    fi
    selected_option="${selected_option:-$default_idx}"
    selected_option="$(printf '%s' "$selected_option" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

    case "$(printf '%s' "$selected_option" | tr '[:upper:]' '[:lower:]')" in
      1|lts)
        printf 'lts'
        return 0
        ;;
      2|release)
        printf 'release'
        return 0
        ;;
      3|beta)
        printf 'beta'
        return 0
        ;;
      4|dev)
        printf 'dev'
        return 0
        ;;
      5|custom)
        local custom_branch=""
        if [[ -n "$detected_branch" && "$default_idx" == "5" ]]; then
          read -r -p "Informe a branch custom [${detected_branch}]: " custom_branch || return "$BOOTSTRAP_BACK_RC"
          if is_bootstrap_back_input "$custom_branch"; then
            return "$BOOTSTRAP_BACK_RC"
          fi
          custom_branch="$(printf '%s' "${custom_branch:-$detected_branch}" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        else
          read -r -p "Informe a branch custom: " custom_branch || return "$BOOTSTRAP_BACK_RC"
          if is_bootstrap_back_input "$custom_branch"; then
            return "$BOOTSTRAP_BACK_RC"
          fi
          custom_branch="$(printf '%s' "$custom_branch" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        fi
        if [[ -z "$custom_branch" ]]; then
          menu_notice="Branch custom nao informada. Tente novamente."
          continue
        fi
        if ! is_valid_branch_syntax "$custom_branch"; then
          menu_notice="Branch invalida: '$custom_branch'. Use letras, digitos, '.', '_', '/' ou '-'."
          continue
        fi
        printf '%s' "$(normalize_branch "$custom_branch")"
        return 0
        ;;
      *)
        menu_notice="Opcao invalida: '$selected_option'. Use 1-5, o nome da branch ou 'voltar'."
        ;;
    esac
  done
}

choose_operation_mode_interactive() {
  local installed=0
  if run_privileged test -f /etc/discovery-api/discovery.env 2>/dev/null \
     && run_privileged test -e /etc/systemd/system/discovery-api.service 2>/dev/null; then
    installed=1
  fi

  local default_option="1"
  [[ "$installed" -eq 1 ]] && default_option="3"

  local menu_notice=""
  while true; do
    bootstrap_header "Modo de Operacao" "1/2"
    if [[ "$installed" -eq 1 ]]; then
      bootstrap_render_status_panel
    fi
    echo "Escolha o que sera executado neste momento:" >&2
    if [[ "$installed" -eq 1 ]]; then
      printf '  %s1)%s Instalacao completa (API + portal web + Postgres + NATS + servicos) %s[ja instalado]%s\n' "$BS_BOLD" "$BS_RESET" "$BS_YELLOW" "$BS_RESET" >&2
    else
      printf '  %s1)%s Instalacao completa (API + portal web + Postgres + NATS + servicos)\n' "$BS_BOLD" "$BS_RESET" >&2
    fi
    printf '  %s2)%s Atualizar somente configuracao do NATS (inclui issuer/auth_callout)\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s3)%s Atualizar instalacao existente (repositorios + rebuild API/portal + restart servicos)\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s4)%s Ver dados do servidor (instalacao atual, usuario, chaves e certificados)\n' "$BS_BOLD" "$BS_RESET" >&2
    printf '  %s5)%s Manutencao avancada (admin, MFA, TLS, limpeza, storage, Turnstile)\n' "$BS_BOLD" "$BS_RESET" >&2
    bootstrap_divider
    if [[ -n "$menu_notice" ]]; then
      printf '%s%s%s\n' "$BS_YELLOW" "$menu_notice" "$BS_RESET" >&2
      menu_notice=""
    fi

    local selected_option=""
    read -r -p "Opcao [${default_option}]: " selected_option || { echo >&2; exit 0; }
    selected_option="${selected_option:-$default_option}"
    selected_option="$(printf '%s' "$selected_option" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

    case "$(printf '%s' "$selected_option" | tr '[:upper:]' '[:lower:]')" in
      1|full|install|complete)
        if [[ "$installed" -eq 1 ]]; then
          printf '%sSistema ja instalado.%s Use a opcao 3 para atualizar ou a opcao 1 apenas se quiser reinstalar do zero.\n' "$BS_YELLOW" "$BS_RESET" >&2
          local confirm=""
          read -r -p "Digite 'full' para confirmar a reinstalacao completa (Enter cancela): " confirm || { menu_notice="Reinstalacao cancelada."; continue; }
          confirm="$(printf '%s' "${confirm:-}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
          case "$confirm" in
            full) printf 'full'; return ;;
            *) menu_notice="Reinstalacao cancelada." ;;
          esac
        else
          printf 'full'
          return
        fi
        ;;
      2|nats|nats-only|update-nats)
        printf 'nats'
        return
        ;;
      3|update|update-stack|rebuild|upgrade)
        printf 'update'
        return
        ;;
      4|info|server|dados)
        bootstrap_header "Dados locais (/etc/discovery-api)" "Info"
        if run_privileged test -f /etc/discovery-api/discovery.env 2>/dev/null; then
          run_privileged awk -F= '
            {
              v = toupper($1)
              if (NF > 1 && v ~ /PASSWORD|PASSWD|SEED|TOKEN|SECRET|EAB|HMAC|SIGNINGKEY|CONNECTIONSTRINGS|PRIVATEKEY|ACCESS_KEY|ACCESSKEY|PAT/) {
                print "  " $1 "=********"
              } else {
                print "  " $0
              }
            }' /etc/discovery-api/discovery.env >&2 || true
        else
          echo "  Arquivo /etc/discovery-api/discovery.env nao encontrado." >&2
        fi
        bootstrap_divider
        read -r -p "Pressione Enter para voltar ao menu..." _ || true
        ;;
      5|maintenance|advanced|manutencao)
        printf 'maintenance'
        return
        ;;
      *)
        menu_notice="Opcao invalida: '$selected_option'. Use 1-5."
        ;;
    esac
  done
}

BOOTSTRAP_REPO_URL="${DISCOVERY_BOOTSTRAP_REPO_URL:-https://github.com/pedrostefanogv/DiscoveryRMM_API.git}"
BOOTSTRAP_BRANCH="${DISCOVERY_BOOTSTRAP_BRANCH:-${DISCOVERY_RELEASE_CHANNEL:-${DISCOVERY_GIT_BRANCH:-release}}}"
BOOTSTRAP_WORKDIR=""
INSTALLER_RELATIVE_PATH="scripts/linux/install_discovery_server.sh"
BOOTSTRAP_INSTALL_MODE="${DISCOVERY_INSTALL_MODE:-${INSTALL_MODE:-}}"

INSTALLER_ARGS=()
while [[ $# -gt 0 ]]; do
  case "$1" in
    --mode)
      BOOTSTRAP_INSTALL_MODE="${2:-}"
      [[ -n "$BOOTSTRAP_INSTALL_MODE" ]] || fail "Parametro --mode exige valor (full|nats|update|maintenance)"
      shift 2
      ;;
    --branch|-b)
      BOOTSTRAP_BRANCH="${2:-}"
      [[ -n "$BOOTSTRAP_BRANCH" ]] || fail "Parametro --branch exige valor"
      INITIAL_BRANCH_EXPLICIT=1
      shift 2
      ;;
    --repo-url)
      BOOTSTRAP_REPO_URL="${2:-}"
      [[ -n "$BOOTSTRAP_REPO_URL" ]] || fail "Parametro --repo-url exige valor"
      shift 2
      ;;
    --workdir)
      BOOTSTRAP_WORKDIR="${2:-}"
      [[ -n "$BOOTSTRAP_WORKDIR" ]] || fail "Parametro --workdir exige valor"
      shift 2
      ;;
    --)
      shift
      while [[ $# -gt 0 ]]; do
        INSTALLER_ARGS+=("$1")
        shift
      done
      ;;
    *)
      INSTALLER_ARGS+=("$1")
      shift
      ;;
  esac
done

ensure_bootstrap_dependencies

non_interactive=0
for arg in "${INSTALLER_ARGS[@]}"; do
  if [[ "$arg" == "--non-interactive" ]]; then
    non_interactive=1
    break
  fi
done

BASE_INSTALLER_ARGS=("${INSTALLER_ARGS[@]}")
INITIAL_MODE_EXPLICIT=0
[[ -n "$BOOTSTRAP_INSTALL_MODE" ]] && INITIAL_MODE_EXPLICIT=1
INITIAL_BRANCH_EXPLICIT="${INITIAL_BRANCH_EXPLICIT:-0}"
if [[ -n "${DISCOVERY_BOOTSTRAP_BRANCH:-}" || -n "${DISCOVERY_RELEASE_CHANNEL:-}" || -n "${DISCOVERY_GIT_BRANCH:-}" ]]; then
  INITIAL_BRANCH_EXPLICIT=1
fi
INITIAL_BOOTSTRAP_WORKDIR="$BOOTSTRAP_WORKDIR"
BOOTSTRAP_WORKDIR_CREATED=0

if [[ -n "$INITIAL_BOOTSTRAP_WORKDIR" ]]; then
  case "$INITIAL_BOOTSTRAP_WORKDIR" in
    /|/bin|/boot|/dev|/etc|/home|/lib|/lib64|/opt|/proc|/root|/run|/sbin|/sys|/tmp|/usr|/var)
      fail "--workdir invalido (diretorio protegido do sistema): $INITIAL_BOOTSTRAP_WORKDIR"
      ;;
  esac
  if [[ -e "$INITIAL_BOOTSTRAP_WORKDIR" ]] && [[ -n "$(ls -A "$INITIAL_BOOTSTRAP_WORKDIR" 2>/dev/null || true)" ]]; then
    fail "--workdir '$INITIAL_BOOTSTRAP_WORKDIR' ja existe e nao esta vazio. Informe um diretorio vazio ou novo."
  fi
fi

# A branch existe no remoto? Distingue "branch inexistente" de "falha de
# rede ao clonar" — sem isso, um erro transitorio do GitHub derrubava o pedido
# para outra branch (ex.: dev -> release), executando um instalador COMPLETAMENTE
# diferente do solicitado.
branch_exists() {
  local branch="$1"
  git ls-remote --exit-code --heads "$BOOTSTRAP_REPO_URL" "$branch" >/dev/null 2>&1
}

# Clona a branch com algumas tentativas: o clone e a etapa mais sensivel a
# instabilidade de rede e nao deveria trocar de canal por causa disso.
clone_branch_with_retry() {
  local branch="$1"
  local attempt
  for attempt in 1 2 3; do
    if [[ "${BOOTSTRAP_WORKDIR_CREATED:-0}" -eq 1 ]]; then
      rm -rf "$BOOTSTRAP_WORKDIR"
    elif [[ -d "$BOOTSTRAP_WORKDIR" ]]; then
      find "$BOOTSTRAP_WORKDIR" -mindepth 1 -maxdepth 1 -exec rm -rf {} + 2>/dev/null || true
    fi
    mkdir -p "$BOOTSTRAP_WORKDIR"
    if git clone --depth 1 --branch "$branch" "$BOOTSTRAP_REPO_URL" "$BOOTSTRAP_WORKDIR" >/dev/null 2>&1; then
      return 0
    fi
    log "Falha ao clonar '$branch' (tentativa ${attempt}/3)"
    sleep "$attempt"
  done
  return 1
}

cleanup_bootstrap_workdir() {
  if [[ "${BOOTSTRAP_WORKDIR_CREATED:-0}" -eq 1 && -n "${BOOTSTRAP_WORKDIR:-}" && -d "$BOOTSTRAP_WORKDIR" ]]; then
    rm -rf "$BOOTSTRAP_WORKDIR"
  fi
}
trap cleanup_bootstrap_workdir EXIT INT TERM

while true; do
  INSTALLER_ARGS=("${BASE_INSTALLER_ARGS[@]}")
  BOOTSTRAP_WORKDIR="$INITIAL_BOOTSTRAP_WORKDIR"
  BOOTSTRAP_WORKDIR_CREATED=0

  if [[ "$non_interactive" -eq 0 ]]; then
    while true; do
      if [[ -z "$BOOTSTRAP_INSTALL_MODE" ]]; then
        BOOTSTRAP_INSTALL_MODE="$(choose_operation_mode_interactive)"
      fi
      if is_maintenance_mode "$BOOTSTRAP_INSTALL_MODE"; then
        if [[ "$INITIAL_BRANCH_EXPLICIT" -eq 0 ]]; then
          BOOTSTRAP_BRANCH="dev"
          log "Modo maintenance: usando branch 'dev' (unica com suporte a manutencao)"
        fi
        break
      fi
      if [[ "$INITIAL_BRANCH_EXPLICIT" -eq 1 ]]; then
        break
      fi
      branch_rc=0
      chosen_branch="$(choose_branch_interactive "$BOOTSTRAP_INSTALL_MODE")" || branch_rc=$?
      if [[ "$branch_rc" -eq "$BOOTSTRAP_BACK_RC" ]]; then
        if [[ "$INITIAL_MODE_EXPLICIT" -eq 0 ]]; then
          BOOTSTRAP_INSTALL_MODE=""
          continue
        fi
        echo "Modo de operacao fixado via --mode; nao e possivel voltar ao menu anterior." >&2
        continue
      fi
      if [[ "$branch_rc" -ne 0 ]]; then
        exit "$branch_rc"
      fi
      BOOTSTRAP_BRANCH="$chosen_branch"
      break
    done
  fi

  if is_maintenance_mode "$BOOTSTRAP_INSTALL_MODE" && [[ "$BOOTSTRAP_BRANCH" == "release" || "$BOOTSTRAP_BRANCH" == "lts" ]]; then
    warn "BOOTSTRAP_BRANCH='$BOOTSTRAP_BRANCH' nao possui manutencao; alterando para 'dev'"
    BOOTSTRAP_BRANCH="dev"
  fi

  if is_maintenance_mode "$BOOTSTRAP_INSTALL_MODE" && [[ -n "${LOCAL_INSTALLER_PATH:-}" && -f "$LOCAL_INSTALLER_PATH" ]]; then
    if installer_supports_maintenance "$LOCAL_INSTALLER_PATH"; then
      log "Modo maintenance: usando instalador local em $LOCAL_INSTALLER_PATH"
      inst_rc=0
      exec_installer "$LOCAL_INSTALLER_PATH" --mode "$BOOTSTRAP_INSTALL_MODE" "${INSTALLER_ARGS[@]}" || inst_rc=$?
      if [[ "$inst_rc" -eq "$BOOTSTRAP_BACK_RC" && "$non_interactive" -eq 0 ]]; then
        [[ "$INITIAL_MODE_EXPLICIT" -eq 0 ]] && BOOTSTRAP_INSTALL_MODE=""
        continue
      fi
      exit "$inst_rc"
    fi
    warn "Instalador local nao possui suporte ao modo maintenance; tentando clone remoto."
  fi

  if [[ -n "$BOOTSTRAP_INSTALL_MODE" ]]; then
    INSTALLER_ARGS=(--mode "$BOOTSTRAP_INSTALL_MODE" "${INSTALLER_ARGS[@]}")
  fi

  BOOTSTRAP_BRANCH="$(normalize_branch "$BOOTSTRAP_BRANCH")"

  if [[ -z "${DISCOVERY_DOTNET_RUNTIME:-}" ]]; then
    local_arch="$(detect_system_architecture)"
    if DISCOVERY_DOTNET_RUNTIME="$(map_arch_to_dotnet_runtime "$local_arch")"; then
      log "Runtime .NET detectado para o host: $DISCOVERY_DOTNET_RUNTIME ($local_arch)"
    else
      DISCOVERY_DOTNET_RUNTIME="linux-x64"
      warn "Arquitetura nao mapeada (${local_arch:-desconhecida}); usando runtime padrao linux-x64"
    fi
  fi

  if [[ -z "$BOOTSTRAP_WORKDIR" ]]; then
    BOOTSTRAP_WORKDIR="$(mktemp -d /tmp/discovery-bootstrap.XXXXXX)"
    BOOTSTRAP_WORKDIR_CREATED=1
  fi

  clone_candidates=("$BOOTSTRAP_BRANCH")
  case "$BOOTSTRAP_BRANCH" in
    lts|release|beta|dev)
      for candidate in release dev beta lts; do
        [[ "$candidate" == "$BOOTSTRAP_BRANCH" ]] && continue
        clone_candidates+=("$candidate")
      done
      ;;
  esac

  CLONED_BRANCH=""
  INSTALLER_PATH=""
  for candidate in "${clone_candidates[@]}"; do
    log "Tentando bootstrap do canal/branch '$candidate'"

    if ! branch_exists "$candidate"; then
      log "Canal/branch '$candidate' nao existe no repositorio"
      continue
    fi

    if ! clone_branch_with_retry "$candidate"; then
      warn "Falha ao clonar a branch '$candidate' apos 3 tentativas (rede/GitHub)."
      if [[ "$candidate" == "$BOOTSTRAP_BRANCH" ]]; then
        fail "Nao foi possivel clonar a branch solicitada '$BOOTSTRAP_BRANCH' (verifique rede/GitHub e tente novamente). O fallback para outra branch foi bloqueado para nao executar um instalador diferente."
      fi
      continue
    fi

    INSTALLER_PATH="$BOOTSTRAP_WORKDIR/$INSTALLER_RELATIVE_PATH"
    if [[ ! -f "$INSTALLER_PATH" ]]; then
      log "Instalador ausente em '$candidate' ($INSTALLER_RELATIVE_PATH)"
      continue
    fi

    CLONED_BRANCH="$candidate"
    break
  done

  [[ -n "$CLONED_BRANCH" ]] || fail "Nenhum canal/branch valido encontrado. Tentativas: ${clone_candidates[*]}"

  if [[ "$CLONED_BRANCH" != "$BOOTSTRAP_BRANCH" ]]; then
    # Em modo nao interativo, falha se a branch solicitada nao existir.
    if [[ "${non_interactive:-0}" -eq 1 ]]; then
      fail "Branch solicitada '$BOOTSTRAP_BRANCH' nao disponivel (fallback para '$CLONED_BRANCH' rejeitado em modo --non-interactive). Use a branch disponivel ou corrija o parametro."
    fi
    warn "Branch solicitada '$BOOTSTRAP_BRANCH' nao existe; fallback para '$CLONED_BRANCH'."
    echo "Branch '$BOOTSTRAP_BRANCH' nao existe. Usar '$CLONED_BRANCH'? (s/N): " >&2
    # SEM `local` aqui: este trecho roda no top-level do script e `local` fora de
    # funcao falha fatalmente com set -e ("local: can only be used in a function").
    confirm_fallback=""
    read -r confirm_fallback || confirm_fallback="n"
    confirm_fallback="$(printf '%s' "${confirm_fallback:-n}" | tr '[:upper:]' '[:lower:]')"
    case "$confirm_fallback" in
      s|sim|y|yes)
        log "Fallback confirmado: usando '$CLONED_BRANCH'."
        BOOTSTRAP_BRANCH="$CLONED_BRANCH"
        ;;
      *) fail "Instalacao cancelada pelo usuario. Branch '$BOOTSTRAP_BRANCH' nao disponivel." ;;
    esac
  fi

  if is_maintenance_mode "$BOOTSTRAP_INSTALL_MODE" && ! installer_supports_maintenance "$INSTALLER_PATH"; then
    fail "A branch '$CLONED_BRANCH' nao possui suporte ao modo maintenance. Informe --branch dev/beta (com suporte) ou execute scripts/linux/install_discovery_server.sh --mode maintenance em um checkout atualizado."
  fi

  # Quando executado como root, o instalador reexecuta como usuario instalador
  # (bootstrap_root_execution). O checkout temporario (mktemp -d) nasce 0700 do
  # root; sem liberar a leitura, o usuario instalador nao consegue carregar o
  # instalador nem os libs.
  if [[ "$EUID" -eq 0 && "${BOOTSTRAP_WORKDIR_CREATED:-0}" -eq 1 && -n "$BOOTSTRAP_WORKDIR" && -d "$BOOTSTRAP_WORKDIR" ]]; then
    chmod a+rx "$BOOTSTRAP_WORKDIR" 2>/dev/null || true
    chmod -R a+rX "$BOOTSTRAP_WORKDIR" 2>/dev/null || true
  fi

  inst_rc=0
  exec_installer "$INSTALLER_PATH" "${INSTALLER_ARGS[@]}" || inst_rc=$?
  if [[ "$inst_rc" -eq "$BOOTSTRAP_BACK_RC" && "$non_interactive" -eq 0 ]]; then
    cleanup_bootstrap_workdir
    [[ "$INITIAL_MODE_EXPLICIT" -eq 0 ]] && BOOTSTRAP_INSTALL_MODE=""
    continue
  fi
  exit "$inst_rc"
done
