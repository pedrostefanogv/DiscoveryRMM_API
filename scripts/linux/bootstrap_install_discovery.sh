#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR=""
LOCAL_INSTALLER_PATH=""
if [[ -n "${BASH_SOURCE[0]:-}" ]]; then
  SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
  LOCAL_INSTALLER_PATH="$SCRIPT_DIR/install_discovery_server.sh"
fi

log() {
  printf '[bootstrap] %s\n' "$*"
}

warn() {
  printf '[bootstrap][aviso] %s\n' "$*" >&2
}

fail() {
  printf '[bootstrap][erro] %s\n' "$*" >&2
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
  local step_label="$2"

  echo >&2
  echo "========================================" >&2
  echo " Discovery RMM - Etapa $step_label" >&2
  echo "----------------------------------------" >&2
  echo " $title" >&2
  echo "----------------------------------------" >&2
}

choose_branch_interactive() {
  local current_mode="${1:-}"

  local detected_branch=""
  local detected_label=""
  local default_idx="2"

  if [[ "$current_mode" == "update" || "$current_mode" == "nats" ]]; then
    if command -v sudo >/dev/null 2>&1 && sudo test -f /etc/discovery-api/discovery.env 2>/dev/null; then
      detected_branch="$(sudo awk -F= '/^DISCOVERY_GIT_BRANCH=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
      if [[ -z "$detected_branch" ]]; then
        detected_branch="$(sudo awk -F= '/^DISCOVERY_RELEASE_CHANNEL=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
      fi
      if [[ -z "$detected_branch" ]]; then
        local api_source="/opt/discovery-api/source"
        if sudo test -d "$api_source/.git" 2>/dev/null; then
          detected_branch="$(sudo git -C "$api_source" rev-parse --abbrev-ref HEAD 2>/dev/null || true)"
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

  while true; do
    bootstrap_header "Canal/branch de instalacao" "2/2"
    echo "Selecione o canal/branch:" >&2
    echo " 1) lts     - suporte longo prazo" >&2
    echo " 2) release - canal estavel" >&2
    echo " 3) beta    - novidades em teste" >&2
    echo " 4) dev     - desenvolvimento" >&2
    echo " 5) custom  - informar branch manualmente" >&2
    echo "----------------------------------------" >&2
    if [[ -n "$detected_branch" ]]; then
      echo "Branch atual detectado: ${detected_label}" >&2
      echo "Pressione Enter para manter ou digite nova opcao para alterar." >&2
    else
      echo "Dica: digite o numero ou o nome (ex: release)." >&2
    fi
    echo "Dica: digite 'voltar' (ou '<') para retornar ao modo de operacao." >&2
    echo "Padrao: [${default_idx}] (pressione Enter)." >&2

    local selected_option
    read -r -p "Opcao [${default_idx}]: " selected_option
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
        local custom_branch
        if [[ -n "$detected_branch" && "$default_idx" == "5" ]]; then
          read -r -p "Informe a branch custom [${detected_branch}]: " custom_branch
          if is_bootstrap_back_input "$custom_branch"; then
            return "$BOOTSTRAP_BACK_RC"
          fi
          custom_branch="$(printf '%s' "${custom_branch:-$detected_branch}" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        else
          read -r -p "Informe a branch custom: " custom_branch
          if is_bootstrap_back_input "$custom_branch"; then
            return "$BOOTSTRAP_BACK_RC"
          fi
          custom_branch="$(printf '%s' "$custom_branch" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        fi
        [[ -n "$custom_branch" ]] || {
          echo "Branch custom nao informada. Tente novamente." >&2
          continue
        }
        if ! is_valid_branch_syntax "$custom_branch"; then
          echo "Branch invalida: '$custom_branch'. Use letras, digitos, '.', '_', '/' ou '-' (sem '..' e sem iniciar com '-')." >&2
          continue
        fi
        printf '%s' "$(normalize_branch "$custom_branch")"
        return 0
        ;;
      *)
        echo "Opcao invalida: $selected_option. Use 1-5, o nome da branch (lts/release/beta/dev) ou 'voltar'." >&2
        ;;
    esac
  done
}

choose_operation_mode_interactive() {
  local installed=0
  # `systemctl list-unit-files PATTERN` sai 0 mesmo sem match — testar o unit file.
  if command -v sudo >/dev/null 2>&1 && sudo test -f /etc/discovery-api/discovery.env 2>/dev/null \
     && sudo test -e /etc/systemd/system/discovery-api.service 2>/dev/null; then
    installed=1
  fi

  local default_option="1"
  [[ "$installed" -eq 1 ]] && default_option="3"

  while true; do
    bootstrap_header "Modo de Operacao" "1/2"
    echo "Escolha o que sera executado neste momento:" >&2
    if [[ "$installed" -eq 1 ]]; then
      echo "1) Instalacao completa (API + portal web + Postgres + NATS + servicos) [ja instalado]" >&2
    else
      echo "1) Instalacao completa (API + portal web + Postgres + NATS + servicos)" >&2
    fi
    echo "2) Atualizar somente configuracao do NATS (inclui issuer/auth_callout)" >&2
    echo "3) Atualizar instalacao existente (repositorios + rebuild API/portal + restart servicos)" >&2
    echo "4) Ver dados do servidor (instalacao atual, usuario, senha, chaves e afins)" >&2
    echo "5) Manutencao avancada (reset senha/MFA e recovery de usuario admin)" >&2
    echo "----------------------------------------" >&2

    local selected_option=""
    read -r -p "Opcao [${default_option}]: " selected_option || { echo >&2; exit 0; }
    selected_option="${selected_option:-$default_option}"
    selected_option="$(printf '%s' "$selected_option" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

    case "$(printf '%s' "$selected_option" | tr '[:upper:]' '[:lower:]')" in
      1|full|install|complete)
        if [[ "$installed" -eq 1 ]]; then
          echo "Sistema ja instalado. Use a opcao 3 para atualizar ou a opcao 1 apenas se quiser reinstalar do zero." >&2
          local confirm=""
          read -r -p "Digite 'full' para confirmar a reinstalacao completa (Enter cancela): " confirm || { echo "Reinstalacao cancelada. Voltando ao menu..." >&2; continue; }
          confirm="$(printf '%s' "${confirm:-}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
          case "$confirm" in
            full) printf 'full'; return ;;
            *) echo "Reinstalacao cancelada. Voltando ao menu..." >&2 ;;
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
        echo >&2
        echo "========== Dados locais (/etc/discovery-api) ==========" >&2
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
        echo "=======================================================" >&2
        echo "Pressione Enter para voltar ao menu..." >&2
        read -r _ || true
        ;;
      5|maintenance|advanced|manutencao)
        printf 'maintenance'
        return
        ;;
      *)
        echo "Opcao invalida: $selected_option. Use 1-5." >&2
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
