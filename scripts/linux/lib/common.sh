# Discovery RMM installer – common utilities
# This file is sourced by install_discovery_server.sh and other lib modules.

# ── Terminal UI & adaptive ANSI colors ─────────────────────────────────────
UI_RESET=""
UI_BOLD=""
UI_DIM=""
UI_RED=""
UI_GREEN=""
UI_YELLOW=""
UI_CYAN=""
UI_BLUE=""
UI_MAGENTA=""

init_ui_colors() {
  if [[ -t 1 && -z "${NO_COLOR:-}" && "${TERM:-dumb}" != "dumb" ]]; then
    UI_RESET=$'\033[0m'
    UI_BOLD=$'\033[1m'
    UI_DIM=$'\033[2m'
    UI_RED=$'\033[31m'
    UI_GREEN=$'\033[32m'
    UI_YELLOW=$'\033[33m'
    UI_BLUE=$'\033[34m'
    UI_MAGENTA=$'\033[35m'
    UI_CYAN=$'\033[36m'
  else
    UI_RESET=""
    UI_BOLD=""
    UI_DIM=""
    UI_RED=""
    UI_GREEN=""
    UI_YELLOW=""
    UI_BLUE=""
    UI_MAGENTA=""
    UI_CYAN=""
  fi
}

init_ui_colors

set_log_context() {
  local context="${1:-install}"
  LOG_CONTEXT="$context"
}

log() {
  printf '%s[%s]%s %s%s%s %s\n' \
    "$UI_DIM" "$(date +%H:%M:%S)" "$UI_RESET" \
    "$UI_CYAN" "${LOG_CONTEXT:-install}" "$UI_RESET" \
    "$*"
}

warn() {
  printf '%s[%s]%s %s %s[aviso]%s %s\n' \
    "$UI_DIM" "$(date +%H:%M:%S)" "$UI_RESET" \
    "${LOG_CONTEXT:-install}" \
    "$UI_YELLOW" "$UI_RESET" \
    "$*" >&2
}

fail() {
  printf '%s[%s]%s %s %s[erro]%s %s\n' \
    "$UI_DIM" "$(date +%H:%M:%S)" "$UI_RESET" \
    "${LOG_CONTEXT:-install}" \
    "$UI_RED" "$UI_RESET" \
    "$*" >&2
  exit 1
}

ui_ok() {
  printf '%s[OK]%s %s\n' "$UI_GREEN" "$UI_RESET" "$*"
}

ui_section() {
  printf '\n%s%s%s\n' "${UI_BOLD}${UI_CYAN}" "$*" "$UI_RESET"
}

ui_clear_screen() {
  local fd="${1:-1}"
  if [[ "${NON_INTERACTIVE:-0}" -eq 0 && -t "$fd" && "${TERM:-dumb}" != "dumb" && -z "${DISCOVERY_NO_CLEAR:-}" ]]; then
    if [[ "$fd" == "2" ]]; then
      printf '\033[2J\033[H' >&2
    else
      clear 2>/dev/null || printf '\033[2J\033[H'
    fi
  fi
}

ui_divider() {
  local fd="${1:-1}"
  local thin_line="----------------------------------------"
  if [[ -t "$fd" && "${LC_ALL:-${LANG:-}}" =~ [Uu][Tt][Ff]-?8 ]]; then
    thin_line="────────────────────────────────────────────────────────────"
  fi
  if [[ "$fd" == "2" ]]; then
    printf '%s%s%s\n' "$UI_DIM" "$thin_line" "$UI_RESET" >&2
  else
    printf '%s%s%s\n' "$UI_DIM" "$thin_line" "$UI_RESET"
  fi
}

trim_lower() {
  local val="${1:-}"
  val="${val#"${val%%[![:space:]]*}"}"
  val="${val%"${val##*[![:space:]]}"}"
  printf '%s' "${val,,}"
}

# Leitura segura que trata EOF (Ctrl+D / pipe fechado) retornando WIZARD_BACK_RC
# em vez de abortar silenciosamente sob set -e.
safe_read() {
  local __sr_silent=0
  if [[ "${1:-}" == "-s" ]]; then
    __sr_silent=1
    shift
  fi
  local __sr_prompt="${1:-}"
  local __sr_var_name="${2:-REPLY}"
  local __sr_input=""
  local __sr_rc=0
  if [[ "$__sr_silent" -eq 1 ]]; then
    read -r -s -p "$__sr_prompt" __sr_input || __sr_rc=$?
    echo >&2
  else
    read -r -p "$__sr_prompt" __sr_input || __sr_rc=$?
  fi
  if (( __sr_rc != 0 )); then
    return "${WIZARD_BACK_RC:-10}"
  fi
  printf -v "$__sr_var_name" '%s' "$__sr_input"
  return 0
}

require_cmd() {
  command -v "$1" >/dev/null 2>&1 || fail "Comando obrigatorio ausente: $1"
}

validate_host_os() {
  if [[ ! -f /etc/os-release ]]; then
    fail "Sistema operacional nao suportado: /etc/os-release nao encontrado."
  fi
  local os_id
  os_id="$(. /etc/os-release && printf '%s' "${ID:-}" | tr '[:upper:]' '[:lower:]')"
  case "$os_id" in
    ubuntu|debian) return 0 ;;
    *) fail "Sistema operacional nao suportado: ${os_id}. O instalador requer Ubuntu ou Debian." ;;
  esac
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
    amd64|x86_64)  printf 'linux-x64'   ;;
    arm64|aarch64) printf 'linux-arm64' ;;
    *)             return 1              ;;
  esac
}

validate_dotnet_runtime() {
  local runtime="$1"
  case "$runtime" in
    linux-x64|linux-arm64) return ;;
    *) fail "DISCOVERY_DOTNET_RUNTIME invalido: $runtime (use linux-x64 ou linux-arm64)" ;;
  esac
}

map_arch_to_dotnet_install_arch() {
  local arch_raw="${1:-}"
  local arch
  arch="$(printf '%s' "$arch_raw" | tr '[:upper:]' '[:lower:]')"

  case "$arch" in
    amd64|x86_64)  printf 'x64'   ;;
    arm64|aarch64) printf 'arm64' ;;
    armhf|armv7l)  printf 'arm'   ;;
    *)             return 1       ;;
  esac
}

# ── Wizard navigation helpers ──────────────────────────────────────────────
WIZARD_BACK_RC=10
WIZARD_REPROMPT=0
WIZARD_SHOW_BACK_HINT=0

is_wizard_back_input() {
  local raw="${1:-}"
  local normalized
  normalized="$(printf '%s' "$raw" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
  case "$normalized" in
    voltar|back|\<) return 0 ;;
    *) return 1 ;;
  esac
}

wizard_step_label() {
  local legacy_root_step="${1:-}"
  local step_label="${2:-$legacy_root_step}"
  printf '%s' "$step_label"
}

_render_wizard_header() {
  local fd="$1"
  local title="$2"
  local step_label="${3:-}"
  local heavy_line="========================================"
  local thin_line="----------------------------------------"
  if [[ -t "$fd" && "${LC_ALL:-${LANG:-}}" =~ [Uu][Tt][Ff]-?8 ]]; then
    heavy_line="════════════════════════════════════════════════════════════"
    thin_line="────────────────────────────────────────────────────────────"
  fi

  ui_clear_screen "$fd"
  {
    printf '%s%s%s\n' "$UI_CYAN" "$heavy_line" "$UI_RESET"
    if [[ -n "$step_label" ]]; then
      printf ' %sDiscovery RMM%s %s· Etapa %s%s\n' "$UI_BOLD" "$UI_RESET" "$UI_DIM" "$step_label" "$UI_RESET"
    else
      printf ' %sDiscovery RMM%s %s· Assistente%s\n' "$UI_BOLD" "$UI_RESET" "$UI_DIM" "$UI_RESET"
    fi
    printf '%s%s%s\n' "$UI_DIM" "$thin_line" "$UI_RESET"
    printf ' %s%s%s\n' "$UI_BOLD" "$title" "$UI_RESET"
    printf '%s%s%s\n' "$UI_DIM" "$thin_line" "$UI_RESET"
    if [[ "${NON_INTERACTIVE:-0}" -eq 0 && "${WIZARD_SHOW_BACK_HINT:-0}" -eq 1 ]]; then
      printf ' %sDica: digite '\''voltar'\'' (ou '\''<'\'') para retornar a etapa anterior.%s\n' "$UI_DIM" "$UI_RESET"
    fi
  } >&"$fd"
}

wizard_header() {
  _render_wizard_header 1 "$1" "${2:-}"
}

wizard_header_stderr() {
  _render_wizard_header 2 "$1" "${2:-}"
}

refresh_sudo_credentials() {
  if [[ "${EUID}" -eq 0 ]]; then
    return
  fi

  # Quando o instalador foi reexecutado como usuario instalador
  # (bootstrap_root_execution), a senha do sudo chega por SUDO_ASKPASS, porque
  # nao existe tty para o sudo pedir a senha.
  if [[ -n "${SUDO_ASKPASS:-}" ]]; then
    sudo -A -v >/dev/null 2>&1 || fail "sudo nao aceitou a senha do usuario instalador."
    return
  fi

  if sudo -n -v >/dev/null 2>&1; then
    return
  fi

  sudo -n true >/dev/null 2>&1 || fail "sudo sem credencial ativa. Execute: sudo -v"
}

start_sudo_keepalive() {
  if [[ "${EUID}" -eq 0 ]]; then
    return
  fi

  refresh_sudo_credentials
  (
    while true; do
      sleep 60
      if [[ -n "${SUDO_ASKPASS:-}" ]]; then
        sudo -A -v >/dev/null 2>&1 || exit 1
      else
        sudo -n -v >/dev/null 2>&1 || exit 1
      fi
    done
  ) &
  SUDO_KEEPALIVE_PID="$!"
}

cleanup_sudo_keepalive() {
  if [[ -n "${SUDO_KEEPALIVE_PID:-}" ]]; then
    kill "$SUDO_KEEPALIVE_PID" >/dev/null 2>&1 || true
  fi
}

cleanup_on_exit() {
  cleanup_git_askpass
  cleanup_sudo_keepalive
}

generate_random_password() {
  local length="${1:-24}"
  local generated

  # tr recebe SIGPIPE quando `head` fecha o pipe (exit 141). Salva e restaura o
  # estado real do pipefail em vez de forcar um estado global.
  local pipefail_was_on=0
  if [[ -o pipefail ]]; then pipefail_was_on=1; fi
  set +o pipefail
  generated="$(LC_ALL=C tr -dc 'A-Za-z0-9' </dev/urandom | head -c "$length")"
  if [[ "$pipefail_was_on" -eq 1 ]]; then
    set -o pipefail
  fi

  [[ -n "$generated" ]] || fail "Nao foi possivel gerar senha aleatoria."
  (( ${#generated} == length )) || fail "Senha aleatoria gerada com comprimento insuficiente: ${#generated} de ${length}."
  printf '%s' "$generated"
}

# Falha cedo (mensagem clara) se nao houver espaco em disco para builds.
check_disk_space() {
  local path="${1:-/opt}"
  local required_mb="${2:-2048}"
  local check_path="$path"
  local available_mb

  while [[ ! -d "$check_path" && "$check_path" != "/" ]]; do
    check_path="$(dirname "$check_path")"
  done

  if [[ ! -d "$check_path" ]]; then
    return 0
  fi

  available_mb="$(df -Pm "$check_path" 2>/dev/null | awk 'NR==2 {print $4}')"
  if [[ -z "$available_mb" ]]; then
    warn "Nao foi possivel verificar espaco em disco em $path ($check_path)."
    return 0
  fi

  if (( available_mb < required_mb )); then
    fail "Espaco insuficiente em $path ($check_path): ${available_mb}MB livres (minimo exigido: ${required_mb}MB)."
  fi
}

is_pkg_installed() {
  local pkg="${1:-}"
  [[ -n "$pkg" ]] || return 1
  local status
  status="$(dpkg-query -W -f='${Status}\n' "$pkg" 2>/dev/null || true)"
  [[ "$status" == "install ok installed" ]]
}

systemd_unit_exists() {
  local unit="${1:-}"
  [[ -n "$unit" ]] || return 1
  systemctl list-unit-files "$unit" --no-legend 2>/dev/null | grep -q .
}

# ── Installation detection ─────────────────────────────────────────────────

is_discovery_installed() {
  # `systemctl list-unit-files PATTERN` sai 0 mesmo sem nenhum match — comparar
  # o exit code e sempre-verdadeiro. Testar a existencia do unit file.
  if sudo test -f /etc/discovery-api/discovery.env 2>/dev/null \
     && sudo test -e /etc/systemd/system/discovery-api.service 2>/dev/null; then
    return 0
  fi
  return 1
}

is_valid_repo_url() {
  local url="$1"
  if [[ "$url" =~ ^(https?|ssh):// ]]; then
    return 0
  fi
  if [[ "$url" =~ ^git@[^:]+:.+\.git$ ]]; then
    return 0
  fi
  return 1
}

detect_internal_ipv4() {
  local ip_candidate=""

  if command -v ip >/dev/null 2>&1; then
    ip_candidate="$(ip -4 route get 1.1.1.1 2>/dev/null | awk '{for (i=1;i<=NF;i++) if ($i=="src") {print $(i+1); exit}}')"
  fi

  if [[ -z "$ip_candidate" ]] && command -v hostname >/dev/null 2>&1; then
    ip_candidate="$(hostname -I 2>/dev/null | awk '{for (i=1;i<=NF;i++) if ($i !~ /^127\./) {print $i; exit}}')"
  fi

  if [[ "$ip_candidate" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    printf '%s' "$ip_candidate"
  fi
}

build_certificate_san_entry() {
  local host="$1"
  [[ -n "$host" ]] || return 0
  if [[ "$host" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]; then
    printf 'IP:%s' "$host"
  else
    printf 'DNS:%s' "$host"
  fi
}

is_ipv4_address() {
  local value="$1"
  [[ "$value" =~ ^[0-9]+\.[0-9]+\.[0-9]+\.[0-9]+$ ]]
}

normalize_host_without_scheme() {
  local value="$1"
  value="${value#http://}"
  value="${value#https://}"
  value="${value%%/*}"
  printf '%s' "$value"
}

build_https_origin_from_host() {
  local host="$1"
  [[ -n "$host" ]] || return 0
  host="$(normalize_host_without_scheme "$host")"
  [[ -n "$host" ]] || return 0
  printf 'https://%s' "$host"
}

build_portal_access_url() {
  local host="$1"
  local origin
  origin="$(build_https_origin_from_host "$host")"
  [[ -n "$origin" ]] || return 0
  printf '%s/' "$origin"
}

build_nip_io_host_from_ipv4() {
  local ip="$1"
  [[ -n "$ip" ]] || return 0
  printf '%s.nip.io' "$(printf '%s' "$ip" | tr '.' '-')"
}

resolve_internal_portal_domain() {
  local internal_host="${INTERNAL_API_HOST:-}"
  internal_host="$(normalize_host_without_scheme "$internal_host")"
  [[ -n "$internal_host" ]] || return 0

  if is_ipv4_address "$internal_host"; then
    build_nip_io_host_from_ipv4 "$internal_host"
    return
  fi
  printf '%s' "$internal_host"
}

resolve_fido2_server_domain() {
  local explicit_domain="${DISCOVERY_FIDO2_SERVER_DOMAIN:-}"
  local access_mode="${ACCESS_MODE:-internal}"
  local resolved=""

  if [[ -n "$explicit_domain" ]]; then
    resolved="$(normalize_host_without_scheme "$explicit_domain")"
  elif [[ "$access_mode" == "external" || "$access_mode" == "hybrid" ]]; then
    resolved="$(normalize_host_without_scheme "${EXTERNAL_API_HOST:-}")"
  elif [[ "$access_mode" == "internal" ]]; then
    resolved="$(normalize_host_without_scheme "${INTERNAL_API_HOST:-}")"
  fi

  # C-fix (instalacao atras de tunel Cloudflare — 502 no 14/10): no UPDATE o shell
  # roda limpo e esta instalacao nao tem ACCESS_MODE/hosts nem dominio de
  # certificado persistidos. Sem este fallback a funcao devolvia "localhost", o
  # server_name do nginx renderizava apenas "localhost 127.0.0.1" e o catch-all
  # (server_name _; return 444) descartava TODO o trafego do dominio real — a
  # Cloudflare traduzia o EOF em 502. O dominio continua persistido no
  # discovery.env pelas chaves da propria API; mesmo criterio (descarta loopback)
  # usado em resolve_object_storage_default_endpoint.
  if [[ -z "$resolved" || "$resolved" == "localhost" || "$resolved" == 127.* \
        || "$resolved" == "0.0.0.0" || "$resolved" == "::1" || "$resolved" == "[::1]" ]]; then
    local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
    local candidate
    for candidate in \
      "$(sudo awk -F= -v k=Authentication__Fido2__ServerDomain '$1==k{sub("^[^=]*=","");print;exit}' "$env_file" 2>/dev/null || true)" \
      "$(sudo awk -F= -v k=AgentPackage__PublicApiServer '$1==k{sub("^[^=]*=","");print;exit}' "$env_file" 2>/dev/null || true)"; do
      candidate="$(normalize_host_without_scheme "$candidate")"
      if [[ -z "$candidate" || "$candidate" == "localhost" || "$candidate" == 127.* \
            || "$candidate" == "0.0.0.0" || "$candidate" == "::1" || "$candidate" == "[::1]" ]]; then
        continue
      fi
      resolved="$candidate"
      break
    done
  fi

  if [[ -z "$resolved" ]]; then
    resolved="localhost"
  fi

  if is_ipv4_address "$resolved"; then
    local nip_host
    nip_host="$(build_nip_io_host_from_ipv4 "$resolved")"
    warn "FIDO2 ServerDomain informado como IP ($resolved). Convertendo automaticamente para dominio compativel: $nip_host"
    resolved="$nip_host"
  fi

  printf '%s' "$resolved"
}

generate_random_admin_login() {
  local suffix
  suffix="$(generate_random_password 10 | tr '[:upper:]' '[:lower:]')"
  printf 'admin%s' "$suffix"
}

# ── context initialization ─────────────────────────────────────────────────

initialize_log_context_from_requested_mode() {
  local requested_mode="${INSTALL_MODE:-${DISCOVERY_INSTALL_MODE:-}}"
  requested_mode="$(printf '%s' "$requested_mode" | tr '[:upper:]' '[:lower:]')"

  if [[ "${MAINTENANCE_MODE:-0}" -eq 1 ]]; then
    set_log_context "maintenance"
    return
  fi

  if [[ "$UPDATE_STACK_ONLY" -eq 1 ]]; then
    set_log_context "update"
    return
  fi

  if [[ "$UPDATE_NATS_CONFIG_ONLY" -eq 1 ]]; then
    set_log_context "update-nats"
    return
  fi

  case "$requested_mode" in
    update|update-stack|rebuild|upgrade) set_log_context "update"       ;;
    nats|nats-only|update-nats)          set_log_context "update-nats"  ;;
    maintenance|advanced|manutencao)     set_log_context "maintenance"  ;;
    *)                                   set_log_context "install"      ;;
  esac
}

resolve_nats_conf_path() {
  local nats_conf
  nats_conf="$(systemctl cat nats-server 2>/dev/null | sed -n 's/.*-c \([^ ]*\).*/\1/p' | head -n 1)"
  printf '%s' "${nats_conf:-/etc/nats-server.conf}"
}

# ── Retencao de backups ─────────────────────────────────────────────────────
# Mantem apenas os <keep> arquivos mais recentes de cada familia de backup.
# Sem isso, cada update/execucao de script de correcao deixa mais um .bak no
# disco e o diretorio vira um deposito (era o caso do discovery.env e do
# nats-server.conf). Glob sem match e ignorado em silencio.
# Uso: prune_backups <keep> <glob...>
# Ex.: prune_backups 2 /etc/discovery-api/discovery.env.bak*
prune_backups() {
  local keep="$1"; shift
  [[ "$keep" =~ ^[0-9]+$ ]] || return 0
  (( $# > 0 )) || return 0

  local resolved=() f
  for f in "$@"; do
    if [[ -e "$f" ]] || sudo test -e "$f" 2>/dev/null; then
      resolved+=("$f")
    fi
  done
  (( ${#resolved[@]} > keep )) || return 0

  local sorted=()
  mapfile -t sorted < <(sudo ls -1dt "${resolved[@]}" 2>/dev/null || ls -1dt "${resolved[@]}" 2>/dev/null || true)
  local i=0
  for f in "${sorted[@]}"; do
    i=$((i + 1))
    (( i <= keep )) && continue
    sudo rm -f "$f" 2>/dev/null || rm -f "$f" 2>/dev/null || true
    log "Backup antigo removido: $f"
  done
}

# Atualiza/insere chaves KEY=VALUE em um arquivo .env de forma atomica e segura
# contra metacaracteres (&, \, |, /) que corromperiam sed.
# Uso: upsert_env_keys <env_file> KEY1=VAL1 [KEY2=VAL2 ...]
upsert_env_keys() {
  local env_file="$1"
  shift
  (( $# > 0 )) || return 0

  local old_umask
  old_umask="$(umask)"
  umask 077

  local pairs_file tmp_file
  pairs_file="$(mktemp)"
  tmp_file="$(mktemp)"
  umask "$old_umask"

  cleanup_upsert_tmp() {
    rm -f "${pairs_file:-}" "${tmp_file:-}" 2>/dev/null || true
  }
  trap cleanup_upsert_tmp RETURN

  local pair
  for pair in "$@"; do
    [[ "$pair" == *=* ]] || continue
    printf '%s\n' "$pair" >> "$pairs_file"
  done

  if [[ ! -s "$pairs_file" ]]; then
    return 0
  fi

  if sudo test -f "$env_file" 2>/dev/null; then
    if ! sudo awk -v pairs_path="$pairs_file" '
      BEGIN {
        order_count = 0
        while ((getline line < pairs_path) > 0) {
          eq = index(line, "=")
          if (eq <= 1) continue
          k = substr(line, 1, eq - 1)
          v = substr(line, eq + 1)
          if (!(k in updates)) {
            order[++order_count] = k
          }
          updates[k] = v
        }
        close(pairs_path)
      }
      {
        raw = $0
        sub(/\r$/, "", raw)
        eq = index(raw, "=")
        if (eq > 1 && raw !~ /^[[:space:]]*#/) {
          k = substr(raw, 1, eq - 1)
          if (k in updates) {
            if (!(k in written)) {
              print k "=" updates[k]
              written[k] = 1
            }
            next
          }
        }
        print raw
      }
      END {
        for (i = 1; i <= order_count; i++) {
          k = order[i]
          if (!(k in written)) {
            print k "=" updates[k]
          }
        }
      }
    ' "$env_file" > "$tmp_file"; then
      rm -f "$pairs_file" "$tmp_file" 2>/dev/null || true
      fail "Falha ao atualizar chaves em $env_file."
    fi
  else
    cp "$pairs_file" "$tmp_file"
  fi

  if [[ ! -s "$tmp_file" ]]; then
    rm -f "$pairs_file" "$tmp_file" 2>/dev/null || true
    fail "Arquivo resultante vazio ao atualizar $env_file."
  fi
  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
}

_format_service_badge() {
  local svc="$1"
  local state="unknown"
  state="$(systemctl is-active "$svc" 2>/dev/null || true)"
  case "$state" in
    active)
      printf '%s●%s %s' "$UI_GREEN" "$UI_RESET" "$svc"
      ;;
    activating|reloading)
      printf '%s◐%s %s' "$UI_YELLOW" "$UI_RESET" "$svc"
      ;;
    *)
      printf '%s○%s %s' "$UI_RED" "$UI_RESET" "$svc"
      ;;
  esac
}

# Exibe painel compacto com estado ao vivo do servidor quando ja instalado.
render_server_status_panel() {
  is_discovery_installed || return 0

  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  local branch="" tls_provider="" turnstile="" storage_mode=""
  if sudo test -f "$env_file" 2>/dev/null; then
    while IFS='=' read -r k v; do
      case "$k" in
        DISCOVERY_GIT_BRANCH) branch="$v" ;;
        TLS_CERT_PROVIDER) tls_provider="$v" ;;
        TURNSTILE_ENABLED) turnstile="$v" ;;
        DISCOVERY_OBJECT_STORAGE_MODE) storage_mode="$v" ;;
      esac
    done < <(sudo awk '
      /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
      {
        sub(/\r$/, "")
        eq = index($0, "=")
        if (eq <= 1) next
        k = substr($0, 1, eq - 1)
        if (k == "DISCOVERY_GIT_BRANCH" || k == "TLS_CERT_PROVIDER" || k == "TURNSTILE_ENABLED" || k == "DISCOVERY_OBJECT_STORAGE_MODE") {
          print k "=" substr($0, eq + 1)
        }
      }
    ' "$env_file" 2>/dev/null || true)
  fi

  local api_commit="" site_commit=""
  if [[ -d "${DISCOVERY_API_BASE:-/opt/discovery-api}/source/.git" ]]; then
    api_commit="$(git -C "${DISCOVERY_API_BASE:-/opt/discovery-api}/source" rev-parse --short HEAD 2>/dev/null || true)"
  fi
  if [[ -d "${DISCOVERY_SITE_BASE:-/opt/discovery-site}/source/.git" ]]; then
    site_commit="$(git -C "${DISCOVERY_SITE_BASE:-/opt/discovery-site}/source" rev-parse --short HEAD 2>/dev/null || true)"
  fi

  local svc_line=""
  local svc
  for svc in discovery-api nginx nats-server postgresql redis-server; do
    svc_line+="$(_format_service_badge "$svc")  "
  done
  if [[ "$storage_mode" == "rustfs" ]] || systemd_unit_exists rustfs.service; then
    svc_line+="$(_format_service_badge "rustfs")  "
  fi
  if systemd_unit_exists cloudflared.service; then
    svc_line+="$(_format_service_badge "cloudflared")  "
  fi

  local cert_info="n/d"
  local cert_file="/etc/discovery-api/certs/api-internal.crt"
  if sudo test -f "$cert_file" 2>/dev/null && command -v openssl >/dev/null 2>&1; then
    local end_date end_epoch now_epoch days_left
    end_date="$(sudo openssl x509 -in "$cert_file" -noout -enddate 2>/dev/null | cut -d= -f2 || true)"
    if [[ -n "$end_date" ]]; then
      end_epoch="$(date -d "$end_date" +%s 2>/dev/null || true)"
      now_epoch="$(date +%s)"
      if [[ -n "$end_epoch" ]]; then
        days_left=$(( (end_epoch - now_epoch) / 86400 ))
        if (( days_left < 0 )); then
          cert_info="${UI_RED}EXPIRADO (${days_left}d)${UI_RESET}"
        elif (( days_left < 30 )); then
          cert_info="${UI_YELLOW}${days_left}d restantes${UI_RESET}"
        else
          cert_info="${UI_GREEN}${days_left}d restantes${UI_RESET}"
        fi
      fi
    fi
  fi

  local disk_free="n/d"
  if [[ -d /opt ]]; then
    disk_free="$(df -hP /opt 2>/dev/null | awk 'NR==2 {print $4 " livre (" $5 " usado)"}' || true)"
  fi

  local turnstile_label="${UI_DIM}desativado${UI_RESET}"
  if [[ "$turnstile" == "1" || "$turnstile" == "true" ]]; then
    turnstile_label="${UI_GREEN}ativo${UI_RESET}"
  fi

  printf '%s Status do servidor:%s %s\n' "$UI_BOLD" "$UI_RESET" "$svc_line"
  printf ' %sBranch:%s %s | %sAPI:%s %s | %sSite:%s %s | %sDisco /opt:%s %s\n' \
    "$UI_DIM" "$UI_RESET" "${branch:-n/d}" \
    "$UI_DIM" "$UI_RESET" "${api_commit:-n/d}" \
    "$UI_DIM" "$UI_RESET" "${site_commit:-n/d}" \
    "$UI_DIM" "$UI_RESET" "${disk_free:-n/d}"
  printf ' %sTLS:%s %s (%s) | %sTurnstile:%s %s\n' \
    "$UI_DIM" "$UI_RESET" "${tls_provider:-n/d}" "$cert_info" \
    "$UI_DIM" "$UI_RESET" "$turnstile_label"
  ui_divider
}

# Carrega multiplas chaves de um arquivo KEY=VALUE em uma unica chamada awk,
# preenchendo apenas variaveis que estejam vazias/unset no ambiente atual.
load_env_keys_if_unset() {
  local env_file="$1"
  shift
  (( $# > 0 )) || return 0
  sudo test -f "$env_file" 2>/dev/null || return 0

  local -a pending_keys=()
  local k
  for k in "$@"; do
    [[ -n "$k" ]] || continue
    [[ -z "${!k:-}" ]] && pending_keys+=("$k")
  done
  (( ${#pending_keys[@]} > 0 )) || return 0

  local keys_csv
  keys_csv="$(IFS=,; printf '%s' "${pending_keys[*]}")"

  local line key val
  while IFS= read -r line; do
    [[ -n "$line" ]] || continue
    key="${line%%=*}"
    val="${line#*=}"
    if [[ -n "$key" && -z "${!key:-}" ]]; then
      printf -v "$key" '%s' "$val"
    fi
  done < <(sudo awk -v keys="$keys_csv" '
    BEGIN {
      n = split(keys, arr, ",")
      for (i = 1; i <= n; i++) want[arr[i]] = 1
    }
    /^[[:space:]]*#/ || /^[[:space:]]*$/ { next }
    {
      sub(/\r$/, "")
      eq = index($0, "=")
      if (eq <= 1) next
      k = substr($0, 1, eq - 1)
      if ((k in want) && !(k in seen)) {
        seen[k] = 1
        print k "=" substr($0, eq + 1)
      }
    }
  ' "$env_file" 2>/dev/null || true)
}
