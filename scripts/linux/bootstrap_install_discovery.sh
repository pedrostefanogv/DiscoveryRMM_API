#!/usr/bin/env bash
set -euo pipefail

LEGACY_NAME="bootstrap_install_discovery.sh"
NEW_REPO="https://github.com/pedrostefanogv/DiscoveryRMM_Installer"
INSTALL_CMD='bash -c "$(curl -fsSL https://raw.githubusercontent.com/pedrostefanogv/DiscoveryRMM_Installer/main/install.sh)"'
UPDATE_CMD="${INSTALL_CMD} -- --mode update"

# Colors only when stderr is a TTY, NO_COLOR is unset, and TERM is not dumb.
if [[ -t 2 && -z "${NO_COLOR:-}" && "${TERM:-}" != "dumb" ]]; then
  C_RESET=$'\033[0m'
  C_BOLD=$'\033[1m'
  C_DIM=$'\033[2m'
  C_AMBER=$'\033[1;33m'
  C_AMBER_DIM=$'\033[33m'
  C_CYAN=$'\033[1;36m'
  C_GREEN=$'\033[1;32m'
  C_BLUE=$'\033[4;34m'
  C_WHITE=$'\033[1;37m'
else
  C_RESET=''
  C_BOLD=''
  C_DIM=''
  C_AMBER=''
  C_AMBER_DIM=''
  C_CYAN=''
  C_GREEN=''
  C_BLUE=''
  C_WHITE=''
fi

# UTF-8 box-drawing with clean ASCII fallback for non-UTF-8 locales.
LOCALE_CHECK="${LC_ALL:-${LC_CTYPE:-${LANG:-}}}"
if [[ "$LOCALE_CHECK" =~ [Uu][Tt][Ff]-?8 ]]; then
  TL='╭' TR='╮' BL='╰' BR='╯' H='─' V='│'
  BAR='▎'
  ARROW='➜'
  DOT='•'
  HEADER_TITLE='⚠  AVISO: O INSTALADOR MUDOU DE REPOSITÓRIO'
  TXT_REPO='repositório público'
  TXT_NEW_REPO='Novo repositório'
  TXT_INSTALL='Nova instalação'
  TXT_UPDATE='Atualizar instalação existente'
else
  TL='+' TR='+' BL='+' BR='+' H='-' V='|'
  BAR='|'
  ARROW='>'
  DOT='-'
  HEADER_TITLE='!  AVISO: O INSTALADOR MUDOU DE REPOSITORIO'
  TXT_REPO='repositorio publico'
  TXT_NEW_REPO='Novo repositorio'
  TXT_INSTALL='Nova instalacao'
  TXT_UPDATE='Atualizar instalacao existente'
fi

RULE="$(printf '%0.s'"$H" $(seq 1 64))"

{
  printf '\n'
  printf '%s%s%s%s%s\n' "$C_AMBER_DIM" "$TL" "$RULE" "$TR" "$C_RESET"
  printf '%s%s%s  %s%s%s                   %s%s%s\n' \
    "$C_AMBER_DIM" "$V" "$C_RESET" "$C_AMBER" "$HEADER_TITLE" "$C_RESET" "$C_AMBER_DIM" "$V" "$C_RESET"
  printf '%s%s%s%s%s\n' "$C_AMBER_DIM" "$BL" "$RULE" "$BR" "$C_RESET"
  printf '\n'

  printf '  O script %s%s%s foi descontinuado.\n' "$C_BOLD" "$LEGACY_NAME" "$C_RESET"
  printf '  O instalador Linux saiu do %sDiscoveryRMM_API%s e agora vive\n' "$C_BOLD" "$C_RESET"
  printf '  em um %s dedicado.\n' "$TXT_REPO"
  printf '\n'

  printf '  %s%s %s:%s\n' "$C_CYAN" "$ARROW" "$TXT_NEW_REPO" "$C_RESET"
  printf '    %s%s%s\n' "$C_BLUE" "$NEW_REPO" "$C_RESET"
  printf '\n'

  printf '  %s%s %s:%s\n' "$C_WHITE" "$DOT" "$TXT_INSTALL" "$C_RESET"
  printf '  %s%s%s %s%s%s\n' "$C_GREEN" "$BAR" "$C_RESET" "$C_GREEN" "$INSTALL_CMD" "$C_RESET"
  printf '\n'

  printf '  %s%s %s:%s\n' "$C_WHITE" "$DOT" "$TXT_UPDATE" "$C_RESET"
  printf '  %s%s%s %s%s%s\n' "$C_CYAN" "$BAR" "$C_RESET" "$C_CYAN" "$UPDATE_CMD" "$C_RESET"
  printf '\n'

  printf '  %sDica: escolha um canal com %s-- --branch dev%s%s ou %sDISCOVERY_RELEASE_CHANNEL=dev%s%s.%s\n' \
    "$C_DIM" "$C_BOLD" "$C_RESET" "$C_DIM" "$C_BOLD" "$C_RESET" "$C_DIM" "$C_RESET"
  printf '\n'
} >&2

exit 1
