# Discovery RMM installer – operation modes (update-stack, update-nats, maintenance)
# Requires: common.sh, install.sh, services.sh, deploy.sh, prompts.sh, normalize.sh, certs.sh

# ── Update: shared defaults loader ────────────────────────────────────────

load_update_defaults() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  if sudo test -f "$env_file"; then
    local env_branch env_clean env_refresh_infra env_keep_releases env_rebuild_timeout
    env_branch="$(sudo awk -F= '/^DISCOVERY_GIT_BRANCH=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    env_clean="$(sudo awk -F= '/^DISCOVERY_CLEAN_BUILD=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    env_refresh_infra="$(sudo awk -F= '/^DISCOVERY_REFRESH_INFRA_CONFIG=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    env_keep_releases="$(sudo awk -F= '/^DISCOVERY_KEEP_RELEASES=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    env_rebuild_timeout="$(sudo awk -F= '/^DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"

    if [[ -z "${DISCOVERY_GIT_BRANCH:-}" && -z "${DISCOVERY_RELEASE_CHANNEL:-}" && -n "$env_branch" ]]; then DISCOVERY_GIT_BRANCH="$env_branch"; fi
    if [[ -z "${DISCOVERY_CLEAN_BUILD:-}" && -n "$env_clean" ]]; then DISCOVERY_CLEAN_BUILD="$env_clean"; fi
    if [[ -z "${DISCOVERY_REFRESH_INFRA_CONFIG:-}" && -n "$env_refresh_infra" ]]; then DISCOVERY_REFRESH_INFRA_CONFIG="$env_refresh_infra"; fi
    if [[ -z "${DISCOVERY_KEEP_RELEASES:-}" && -n "$env_keep_releases" ]]; then DISCOVERY_KEEP_RELEASES="$env_keep_releases"; fi
    if [[ -z "${DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS:-}" && -n "$env_rebuild_timeout" ]]; then DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS="$env_rebuild_timeout"; fi
  fi

  DISCOVERY_GIT_REPO="${DISCOVERY_GIT_REPO:-https://github.com/pedrostefanogv/DiscoveryRMM_API}"
  DISCOVERY_AGENT_GIT_REPO="${DISCOVERY_AGENT_GIT_REPO:-https://github.com/pedrostefanogv/DiscoveryRMM_Agent}"
  DISCOVERY_SITE_GIT_REPO="${DISCOVERY_SITE_GIT_REPO:-https://github.com/pedrostefanogv/DiscoveryRMM_Site}"
  DISCOVERY_GIT_BRANCH="${DISCOVERY_GIT_BRANCH:-${DISCOVERY_RELEASE_CHANNEL:-release}}"
  log "Canal/branch selecionado para update: ${DISCOVERY_GIT_BRANCH}"

  DISCOVERY_API_BASE="${DISCOVERY_API_BASE:-/opt/discovery-api}"
  DISCOVERY_SITE_BASE="${DISCOVERY_SITE_BASE:-/opt/discovery-site}"
  DISCOVERY_AGENT_SRC="${DISCOVERY_AGENT_SRC:-/opt/discovery-agent-src}"
  DISCOVERY_AGENT_ARTIFACTS="${DISCOVERY_AGENT_ARTIFACTS:-/opt/discovery-agent-artifacts}"
  DISCOVERY_OPS_DIR="${DISCOVERY_OPS_DIR:-/opt/discovery-ops}"

  local detected_arch; local detected_dotnet_runtime
  detected_arch="$(detect_system_architecture)"
  if detected_dotnet_runtime="$(map_arch_to_dotnet_runtime "$detected_arch")"; then :; else
    detected_dotnet_runtime="linux-x64"
    warn "Arquitetura nao mapeada (${detected_arch:-desconhecida}); usando runtime padrao linux-x64"
  fi

  if [[ -z "${DISCOVERY_DOTNET_RUNTIME:-}" ]]; then DISCOVERY_DOTNET_RUNTIME="$detected_dotnet_runtime"; fi
  validate_dotnet_runtime "$DISCOVERY_DOTNET_RUNTIME"

  DISCOVERY_SITE_API_URL="${DISCOVERY_SITE_API_URL:-}"
  case "${DISCOVERY_CLEAN_BUILD:-1}" in 0|1) ;; *) DISCOVERY_CLEAN_BUILD="1" ;; esac
  export DISCOVERY_CLEAN_BUILD
  load_existing_site_realtime_defaults
  normalize_site_realtime_settings
  update_site_realtime_environment_file
  load_existing_turnstile_defaults
  normalize_turnstile_settings

  DISCOVERY_API_RELEASES="${DISCOVERY_API_BASE}/releases"
  DISCOVERY_API_SHARED="${DISCOVERY_API_BASE}/shared"
  DISCOVERY_API_SOURCE="${DISCOVERY_API_BASE}/source"
  DISCOVERY_API_CURRENT="${DISCOVERY_API_BASE}/current"
  DISCOVERY_SITE_RELEASES="${DISCOVERY_SITE_BASE}/releases"
  DISCOVERY_SITE_SOURCE="${DISCOVERY_SITE_BASE}/source"
  DISCOVERY_SITE_CURRENT="${DISCOVERY_SITE_BASE}/current"

  ensure_dotnet_sdk
  ensure_nodejs
  ensure_service_user
  ensure_service_user_home
  ensure_winget_clone_dir
  create_directories

  # Update e sempre manual: garante que nenhuma automatizacao antiga remain.
  remove_selfupdate_automation

  # Builds (.NET/npm/Go) precisam de disco; falha cedo com mensagem clara.
  check_disk_space "${DISCOVERY_API_BASE:-/opt}" 2048
  check_disk_space "${DISCOVERY_SITE_BASE:-/opt}" 1024
  # NOTA: o CLI do Wails NAO e instalado aqui (pre-clone) para evitar resolver
  # o go.mod antigo do agent. Ele e instalado/revalidado APOS o clone do agent,
  # em update_agent() e update_all_components(), onde o go.mod ja reflete a
  # branch atual do servidor (upgrade/downgrade v2<->v3 corretos).

  trap cleanup_on_exit EXIT
  setup_git_askpass
}

# ── Update: individual component updaters ──────────────────────────────────

update_api() {
  clone_or_update_repo "$DISCOVERY_GIT_REPO" "$DISCOVERY_API_SOURCE"
  publish_api
  update_remote_access_environment_file || warn "Falha ao atualizar variaveis RemoteAccess (nao-bloqueante)"
  update_turnstile_environment_file || warn "Falha ao atualizar variaveis do Cloudflare Turnstile (nao-bloqueante)"
  sanitize_nats_callout_subject_in_env || warn "Falha ao sanitizar Nats__AuthCallout__Subject no discovery.env (nao-bloqueante)"
  # Gera o par VAPID na primeira vez (o install escreve o env, o update nao).
  ensure_vapid_environment_file || warn "Falha ao garantir o par VAPID (nao-bloqueante)"
  # M-fix (413 homologacao): o nginx config e REGENERADO por padrao no update —
  # o template do repo evolui (client_max_body_size, upstream keepalive, TLS) e
  # o config implantado ficava para tras (builds antigos sem 413 fix). O config
  # anterior e preservado em .bak pelo write_site_proxy_config. Opt-out:
  # DISCOVERY_REFRESH_INFRA_CONFIG=0 (mantem o config existente intocado).
  if [[ "${DISCOVERY_REFRESH_INFRA_CONFIG:-1}" != "0" ]]; then
    log "Atualizando infraestrutura auxiliar (Nginx) a partir do template do repo (config anterior salvo em .bak)"
    write_site_proxy_config || warn "Falha ao escrever config do Nginx (nao-bloqueante)"
  fi

  # Storage de objetos: persiste as variaveis (so se mudaram) e garante
  # servico/bucket/config. NAO instala e NAO atualiza o RustFS (ver
  # setup_object_storage_rustfs), e no modo skip/external nao altera nada.
  # Roda ANTES do restart para que qualquer alteracao do env seja aplicada
  # pelo proprio restart; o banco/bucket sao idempotentes.
  update_object_storage_environment_file || warn "Falha ao atualizar variaveis de storage (nao-bloqueante)"
  ensure_object_storage || warn "Falha ao garantir o object storage (nao-bloqueante)"

  if sudo systemctl list-unit-files --no-legend discovery-api.service 2>/dev/null | grep -q .; then
    # Health check pos-restart com rollback automatico para a release anterior.
    if ! restart_api_with_rollback; then
      fail "Update da API nao ficou saudavel apos o restart (rollback aplicado quando possivel)."
    fi
  else
    warn "Servico discovery-api nao encontrado; pulando restart"
  fi
}

update_site() {
  clone_or_update_repo "$DISCOVERY_SITE_GIT_REPO" "$DISCOVERY_SITE_SOURCE"
  publish_site
  if sudo systemctl list-unit-files --no-legend nginx.service 2>/dev/null | grep -q .; then
    if sudo nginx -t >/dev/null 2>&1; then
      sudo systemctl reload nginx || sudo systemctl restart nginx || warn "Falha ao recarregar nginx"
    else
      warn "Configuracao do nginx invalida; reload pulado (verifique: sudo nginx -t)."
    fi
  fi
}

update_agent() {
  clone_or_update_repo "$DISCOVERY_AGENT_GIT_REPO" "$DISCOVERY_AGENT_SRC"
  log "Repositorio do agent atualizado em $DISCOVERY_AGENT_SRC"
  # Revalida o CLI do Wails a partir do go.mod atualizado do agent (v2<->v3 e
  # upgrade/downgrade de versao beta).
  ensure_wails_toolchain
  # Nao-bloqueante: falha ao disparar o rebuild do agent nao deve abortar o update.
  _trigger_agent_rebuild_via_api || warn "Falha ao disparar rebuild do agent (nao-bloqueante)"
}

# ── Trigger agent rebuild via the HTTP rebuild endpoint ─────────────────

# Dispara o rebuild do agente pela API (assincrono) e ACOMPANHA o status.
#
# Historico (incidente 2026-11-27): o endpoint era sincrono e este script usava
# --max-time 300 + 5 retentativas. Quando o build passava de 300s (disco saturado
# pela manutencao git do clone do winget), o cancelamento do request matava a
# arvore do build no servidor e a retentativa recomecava do zero — o update ficava
# "agarrado" por ~25min e terminava sem publicar o build. Agora:
#   - o POST responde 202 na hora (o build roda em background na API);
#   - disparo concorrente adere ao build em andamento (nao reinicia);
#   - o script consulta GET .../status ate concluir (timeout configuravel);
#   - se estourar o tempo de espera, NAO reinicia nem mata nada: apenas avisa,
#     porque o build continua no servidor.
# Overrides: DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS (default 1800),
#            DISCOVERY_AGENT_REBUILD_POLL_SECONDS (default 15).
_trigger_agent_rebuild_via_api() {
  local api_url="http://127.0.0.1:8080"
  local rebuild_endpoint="${api_url}/api/v1/agent-updates/build/rebuild"
  local status_endpoint="${rebuild_endpoint}/status"
  local poll_interval="${DISCOVERY_AGENT_REBUILD_POLL_SECONDS:-15}"
  local max_wait="${DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS:-1800}"

  if sudo systemctl is-active --quiet discovery-api.service 2>/dev/null; then :; else
    warn "Servico discovery-api nao esta rodando; impossivel disparar rebuild do agent"
    return 1
  fi

  # Wait for the API to actually answer requests before triggering the rebuild.
  # systemd considers the service "started" as soon as the process is spawned,
  # but the listener can take 30s+ to come up (DB, Quartz, NATS init). The
  # anonymous /health endpoint is a cheap readiness probe.
  log "Aguardando API responder (readiness)..."
  local readiness_ok=0
  for _ in $(seq 1 60); do
    if curl -sf -o /dev/null --max-time 5 --connect-timeout 2 "${api_url}/health" 2>/dev/null; then
      readiness_ok=1
      break
    fi
    sleep 2
  done
  if [[ "$readiness_ok" -ne 1 ]]; then
    warn "API nao ficou pronta em 120s; rebuild do agent nao disparado"
    return 1
  fi

  log "Disparando rebuild do agent via API (assincrono, sem restart)..."
  local response http_code body
  if ! response="$(curl -s -w '\n%{http_code}' -X POST "$rebuild_endpoint" \
      -H "Content-Type: application/json" \
      --max-time 60 \
      --connect-timeout 5 \
      2>&1)"; then
    warn "Falha ao conectar na API em ${api_url} para disparar o rebuild do agent"
    return 1
  fi

  http_code="$(printf '%s' "$response" | tail -n 1)"
  body="$(printf '%s' "$response" | sed '$d')"

  case "$http_code" in
    200|202) : ;;
    403)
      warn "Rebuild do agent rejeitado (HTTP 403) — endpoint so aceita localhost. Resposta: ${body}"
      return 1
      ;;
    *)
      warn "Rebuild do agent falhou ao iniciar (HTTP ${http_code}). Resposta: ${body}"
      return 1
      ;;
  esac

  local run_id already_running
  run_id="$(printf '%s' "$body" | grep -o '"runId":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
  already_running="$(printf '%s' "$body" | grep -o '"alreadyRunning":[a-z]*' | head -1 | cut -d: -f2 || true)"

  if [[ "$already_running" == "true" ]]; then
    log "Ja existe rebuild do agent em andamento (runId=${run_id:-?}); acompanhando sem reiniciar"
  else
    log "Rebuild do agent iniciado em background (runId=${run_id:-?})"
  fi

  log "Aguardando conclusao do rebuild do agent (timeout ${max_wait}s, consulta a cada ${poll_interval}s)..."
  local waited=0 state="" last_state="" status_body="" status_run_id=""
  while [[ "$waited" -lt "$max_wait" ]]; do
    sleep "$poll_interval"
    waited=$((waited + poll_interval))

    status_body="$(curl -s --max-time 15 --connect-timeout 5 "$status_endpoint" 2>/dev/null || true)"
    state="$(printf '%s' "$status_body" | grep -o '"state":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
    status_run_id="$(printf '%s' "$status_body" | grep -o '"runId":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"

    # Se a API reiniciou durante a espera, o run que estavamos acompanhando sumiu.
    if [[ -n "$run_id" && -n "$status_run_id" && "$status_run_id" != "$run_id" ]]; then
      warn "O rebuild acompanhado (${run_id}) nao esta mais ativo (a API reiniciou?). Estado atual: ${state:-?}"
      return 0
    fi

    case "$state" in
      Running)
        if [[ "$state" != "$last_state" ]]; then
          log "Rebuild do agent em andamento (${waited}s)..."
        fi
        ;;
      Succeeded)
        local build_id build_version build_file build_platform build_arch
        build_id="$(printf '%s' "$status_body" | grep -o '"buildId":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
        build_version="$(printf '%s' "$status_body" | grep -o '"version":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
        build_file="$(printf '%s' "$status_body" | grep -o '"fileName":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
        build_platform="$(printf '%s' "$status_body" | grep -o '"platform":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
        build_arch="$(printf '%s' "$status_body" | grep -o '"architecture":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
        log "Agent rebuild concluido com sucesso (sem downtime da API) em ${waited}s"
        log "Build publicado: version=${build_version:-?}, platform=${build_platform:-?}/${build_arch:-?}, file=${build_file:-?}, id=${build_id:-?}"
        return 0
        ;;
      Failed)
        local build_error
        build_error="$(printf '%s' "$status_body" | grep -o '"error":"[^"]*"' | head -1 | cut -d'"' -f4 || true)"
        warn "Rebuild do agent falhou: ${build_error:-erro desconhecido}"
        return 1
        ;;
      *)
        # Estado ainda indisponivel (API reiniciando?) — segue tentando.
        ;;
    esac

    last_state="$state"
  done

  warn "Rebuild do agent ainda em andamento apos ${max_wait}s; o build continua no servidor e NAO sera reiniciado. Status: ${status_endpoint}"
  return 0
}

update_all_components() {
  clone_or_update_repo "$DISCOVERY_GIT_REPO" "$DISCOVERY_API_SOURCE"
  clone_or_update_repo "$DISCOVERY_SITE_GIT_REPO" "$DISCOVERY_SITE_SOURCE"

  local agent_commit_before="" agent_commit_after=""
  if sudo test -d "$DISCOVERY_AGENT_SRC/.git"; then
    agent_commit_before="$(sudo -u discovery-api git -C "$DISCOVERY_AGENT_SRC" rev-parse --short=8 HEAD 2>/dev/null || true)"
  fi
  clone_or_update_repo "$DISCOVERY_AGENT_GIT_REPO" "$DISCOVERY_AGENT_SRC"
  if sudo test -d "$DISCOVERY_AGENT_SRC/.git"; then
    agent_commit_after="$(sudo -u discovery-api git -C "$DISCOVERY_AGENT_SRC" rev-parse --short=8 HEAD 2>/dev/null || true)"
  fi

  # Revalida o CLI do Wails a partir do go.mod atualizado do agent antes do rebuild.
  ensure_wails_toolchain
  publish_api
  update_remote_access_environment_file || warn "Falha ao atualizar variaveis RemoteAccess (nao-bloqueante)"
  update_turnstile_environment_file || warn "Falha ao atualizar variaveis do Cloudflare Turnstile (nao-bloqueante)"
  sanitize_nats_callout_subject_in_env || warn "Falha ao sanitizar Nats__AuthCallout__Subject no discovery.env (nao-bloqueante)"
  # Gera o par VAPID na primeira vez (o install escreve o env, o update nao).
  ensure_vapid_environment_file || warn "Falha ao garantir o par VAPID (nao-bloqueante)"
  publish_site
  # M-fix: nginx regenerado por padrao (mesmo contrato do update_api; opt-out =0).
  if [[ "${DISCOVERY_REFRESH_INFRA_CONFIG:-1}" != "0" ]]; then
    log "Atualizando infraestrutura auxiliar (Nginx) a partir do template do repo (config anterior salvo em .bak)"
    write_site_proxy_config || warn "Falha ao escrever config do Nginx (nao-bloqueante)"
  fi
  # Storage de objetos (mesma garantia do update_api): persiste as variaveis e
  # confere servico/bucket/configuracao — sem instalar/atualizar nada.
  update_object_storage_environment_file || warn "Falha ao atualizar variaveis de storage (nao-bloqueante)"
  ensure_object_storage || warn "Falha ao garantir o object storage (nao-bloqueante)"
  log "Reiniciando servicos..."
  if sudo systemctl list-unit-files --no-legend discovery-api.service 2>/dev/null | grep -q .; then
    # Health check pos-restart com rollback automatico para a release anterior.
    if ! restart_api_with_rollback; then
      fail "Update nao ficou saudavel apos o restart (rollback aplicado quando possivel)."
    fi
  else
    warn "Servico discovery-api nao encontrado; pulando restart"
  fi
  if sudo systemctl list-unit-files --no-legend nginx.service 2>/dev/null | grep -q .; then
    if sudo nginx -t >/dev/null 2>&1; then
      sudo systemctl reload nginx || sudo systemctl restart nginx || warn "Falha ao recarregar nginx"
    else
      warn "Configuracao do nginx invalida; reload pulado (verifique: sudo nginx -t)."
    fi
  fi
  if [[ -n "$agent_commit_before" && "$agent_commit_before" == "$agent_commit_after" && "${DISCOVERY_FORCE_AGENT_REBUILD:-0}" != "1" ]]; then
    log "Repositorio do agent sem alteracoes (commit ${agent_commit_after}); pulando rebuild forcado (use DISCOVERY_FORCE_AGENT_REBUILD=1 para forcar)."
  else
    _trigger_agent_rebuild_via_api || warn "Falha ao disparar rebuild do agent (nao-bloqueante)"
  fi
}

# ── Update: scope selector ────────────────────────────────────────────────

prompt_update_scope() {
  if [[ "${NON_INTERACTIVE:-0}" -eq 1 ]]; then
    printf 'all'
    return 0
  fi

  while true; do
    echo >&2
    echo "----------------------------------------" >&2
    echo " Escopo do update" >&2
    echo "----------------------------------------" >&2
    echo "Escolha quais componentes atualizar:" >&2
    echo "1) Tudo (API + portal web + agent)" >&2
    echo "2) Somente API (backend .NET)" >&2
    echo "3) Somente portal web (frontend)" >&2
    echo "4) Somente agent (repositorio do instalador Windows + rebuild via API sem downtime)" >&2
    echo "0) Voltar ao menu anterior" >&2
    echo "Dica: digite '0', 'voltar' (ou '<') para retornar ao menu anterior." >&2
    echo "----------------------------------------" >&2

    local selected_option
    read -r -p "Opcao [1]: " selected_option
    if is_wizard_back_input "$selected_option"; then
      return "${WIZARD_BACK_RC:-10}"
    fi
    selected_option="${selected_option:-1}"
    selected_option="$(printf '%s' "$selected_option" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

    case "$selected_option" in
      1|all|tudo)         printf 'all';   return 0 ;;
      2|api|backend)      printf 'api';   return 0 ;;
      3|site|portal|web)  printf 'site';  return 0 ;;
      4|agent)            printf 'agent'; return 0 ;;
      0)                  return "${WIZARD_BACK_RC:-10}" ;;
      *) echo "Opcao invalida: $selected_option. Use 1-4 ou 0/voltar." >&2 ;;
    esac
  done
}

# ── Update: main entry point ──────────────────────────────────────────────

apply_stack_update_only() {
  set_log_context "update"
  log "Modo de update da stack"

  local update_scope="" scope_rc=0
  update_scope="$(prompt_update_scope)" || scope_rc=$?
  if (( scope_rc == ${WIZARD_BACK_RC:-10} )); then
    return "${WIZARD_BACK_RC:-10}"
  elif (( scope_rc != 0 )); then
    return "$scope_rc"
  fi

  # JetStream antes de tudo: o reparo de permissões é estado de filesystem e
  # precisa valer mesmo se o upgrade do SO reiniciar a máquina no meio do update.
  ensure_nats_jetstream_store_access --warn-only || true

  # Atualiza o SO (apt-get update + upgrade) ANTES de qualquer build.
  apply_system_updates

  load_update_defaults

  # Revalida o store e sobe o NATS se estiver caído ANTES de atualizar/reiniciar
  # os componentes. Sem isso a API não conecta no NATS, o health-check falha e o
  # update aborta sem rollback (ocorrido no .82 em 14/10).
  ensure_nats_jetstream_store_access --warn-only || true
  ensure_nats_service_running || true

  case "$update_scope" in
    all)
      log "Atualizando todos os componentes (API + portal + agent)"
      update_all_components ;;
    api)
      log "Atualizando somente a API (backend .NET)"
      update_api ;;
    site)
      log "Atualizando somente o portal web (frontend)"
      update_site ;;
    agent)
      log "Atualizando somente o repositorio do agent (rebuild via API, sem downtime)"
      update_agent ;;
    *) fail "Escopo de update invalido: $update_scope" ;;
  esac

  # JetStream: o update NAO passa por setup_nats, entao o store_dir precisa ser
  # revalidado/reparado aqui — foi assim que o .82 ficou com o JetStream
  # inoperante (permission denied em /opt/discovery-ops) sem nenhum erro.
  ensure_nats_jetstream_store_access --warn-only || true

  log "Update da stack concluido (escopo: ${update_scope})"
}

apply_nats_reconfiguration_only() {
  set_log_context "update-nats"
  log "Modo de atualizacao NATS: reconfigurando NATS e variaveis da API"

  DISCOVERY_OPS_DIR="${DISCOVERY_OPS_DIR:-/opt/discovery-ops}"

  local nats_step=1 rc=0
  local prev_back_hint="${WIZARD_SHOW_BACK_HINT:-0}"
  WIZARD_SHOW_BACK_HINT=1
  WIZARD_REPROMPT=0
  while (( nats_step <= 2 )); do
    rc=0
    case "$nats_step" in
      1) prompt_nats_configuration || rc=$? ;;
      2) prompt_remote_session_duration || rc=$? ;;
    esac
    if (( rc == ${WIZARD_BACK_RC:-10} )); then
      if (( nats_step > 1 )); then
        nats_step=$((nats_step - 1))
        WIZARD_REPROMPT=1
      else
        WIZARD_SHOW_BACK_HINT="$prev_back_hint"
        WIZARD_REPROMPT=0
        return "${WIZARD_BACK_RC:-10}"
      fi
      continue
    elif (( rc != 0 )); then
      WIZARD_SHOW_BACK_HINT="$prev_back_hint"
      WIZARD_REPROMPT=0
      return "$rc"
    fi
    WIZARD_REPROMPT=0
    nats_step=$((nats_step + 1))
  done
  WIZARD_SHOW_BACK_HINT="$prev_back_hint"
  WIZARD_REPROMPT=0

  validate_security_inputs
  normalize_nats_settings
  normalize_site_realtime_settings
  load_existing_nats_defaults
  generate_nats_account_keys

  setup_nats
  update_nats_environment_file
  update_site_realtime_environment_file

  if sudo systemctl list-unit-files discovery-api.service >/dev/null 2>&1; then
    log "Reiniciando discovery-api para aplicar novas configuracoes NATS"
    sudo systemctl restart discovery-api
    wait_for_discovery_api_ready
  fi

  ensure_nats_fanout_stream

  log "Atualizacao de configuracao NATS concluida"
}

load_existing_maintenance_defaults() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"

  # Manutencao roda fora do fluxo de instalacao/update: garantir paths padrao
  # (com set -u, `$DISCOVERY_OPS_DIR/...` sem default abortaria o modo).
  DISCOVERY_OPS_DIR="${DISCOVERY_OPS_DIR:-/opt/discovery-ops}"

  if sudo test -f "$env_file"; then
    local env_api_base env_api_current
    env_api_base="$(sudo awk -F= '/^DISCOVERY_API_BASE=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    env_api_current="$(sudo awk -F= '/^DISCOVERY_API_CURRENT=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"

    if [[ -z "${DISCOVERY_API_BASE:-}" && -n "$env_api_base" ]]; then DISCOVERY_API_BASE="$env_api_base"; fi
    if [[ -z "${DISCOVERY_API_CURRENT:-}" && -n "$env_api_current" ]]; then DISCOVERY_API_CURRENT="$env_api_current"; fi
  fi

  DISCOVERY_API_BASE="${DISCOVERY_API_BASE:-/opt/discovery-api}"
  DISCOVERY_API_CURRENT="${DISCOVERY_API_CURRENT:-${DISCOVERY_API_BASE}/current}"
}

prompt_maintenance_login() {
  local prompt_text="${1:-Login alvo [admin]: }"
  local default_login="${2:-admin}"
  local input

  read -r -p "$prompt_text" input
  if is_wizard_back_input "$input"; then
    return "${WIZARD_BACK_RC:-10}"
  fi
  input="$(printf '%s' "$input" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
  if [[ -z "$input" ]]; then input="$default_login"; fi
  printf '%s' "$input"
}

prompt_maintenance_password_optional() {
  local password_input
  read -r -s -p "Nova senha (Enter = gerar automaticamente): " password_input
  echo >&2
  if is_wizard_back_input "$password_input"; then
    return "${WIZARD_BACK_RC:-10}"
  fi
  printf '%s' "$password_input"
}

run_recover_admin_maintenance() {
  local target_login="$1"
  local target_password="${2:-}"
  local reset_mfa="${3:-1}"
  local create_if_missing="${4:-1}"
  local reactivate_user="${5:-1}"
  local api_env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  local api_current="${DISCOVERY_API_CURRENT:-/opt/discovery-api/current}"

  [[ -n "$target_login" ]] || fail "Login alvo nao informado para recover-admin."
  if ! sudo -u discovery-api test -x "$api_current/Discovery.Api"; then
    fail "Binario da API nao encontrado em $api_current/Discovery.Api"
  fi
  if ! sudo -u discovery-api test -r "$api_env_file"; then
    fail "Arquivo de ambiente da API nao encontrado ou sem leitura para discovery-api: $api_env_file"
  fi

  local output
  output="$(sudo -u discovery-api env \
    DISCOVERY_API_MAINTENANCE_ENV_FILE="$api_env_file" \
    DISCOVERY_API_MAINTENANCE_CURRENT="$api_current" \
    DISCOVERY_API_BOOTSTRAP_LOGIN="$target_login" \
    DISCOVERY_API_BOOTSTRAP_PASSWORD="$target_password" \
    DISCOVERY_API_RECOVER_RESET_MFA="$reset_mfa" \
    DISCOVERY_API_RECOVER_CREATE_IF_MISSING="$create_if_missing" \
    DISCOVERY_API_RECOVER_REACTIVATE="$reactivate_user" \
    bash -lc '
      set -euo pipefail
      while IFS= read -r line || [[ -n "$line" ]]; do
        line="${line%$'"'"'\r'"'"'}"
        case "$line" in ""|\#*) continue ;; esac
        export "$line"
      done < "$DISCOVERY_API_MAINTENANCE_ENV_FILE"

      cd "$DISCOVERY_API_MAINTENANCE_CURRENT"
      export Logging__LogLevel__Default=Warning
      export Logging__LogLevel__Microsoft=Warning
      export Logging__LogLevel__Microsoft__EntityFrameworkCore=Warning
      export Logging__LogLevel__FluentMigrator=Warning

      recover_args=("$DISCOVERY_API_MAINTENANCE_CURRENT/Discovery.Api" --recover-admin --login "$DISCOVERY_API_BOOTSTRAP_LOGIN")
      if [[ "$DISCOVERY_API_RECOVER_RESET_MFA" == "1" ]]; then recover_args+=(--reset-mfa); else recover_args+=(--keep-mfa); fi
      if [[ "$DISCOVERY_API_RECOVER_CREATE_IF_MISSING" == "1" ]]; then recover_args+=(--create-if-missing); else recover_args+=(--no-create-if-missing); fi
      if [[ "$DISCOVERY_API_RECOVER_REACTIVATE" == "1" ]]; then recover_args+=(--reactivate); else recover_args+=(--no-reactivate); fi

      if [[ -n "${DISCOVERY_API_BOOTSTRAP_PASSWORD:-}" ]]; then
        printf "%s\n" "$DISCOVERY_API_BOOTSTRAP_PASSWORD" | "${recover_args[@]}" --password-stdin
      else
        "${recover_args[@]}"
      fi
    ' 2>&1)" || {
    local exit_code=$?
    fail "recover-admin falhou com codigo ${exit_code}:\n${output}"
  }

  printf '%s\n' "$output"
}

run_reset_mfa_only() {
  local target_login="$1"
  local api_env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  local api_current="${DISCOVERY_API_CURRENT:-/opt/discovery-api/current}"

  [[ -n "$target_login" ]] || fail "Login alvo nao informado para reset MFA."
  if ! sudo -u discovery-api test -x "$api_current/Discovery.Api"; then
    fail "Binario da API nao encontrado em $api_current/Discovery.Api"
  fi
  if ! sudo -u discovery-api test -r "$api_env_file"; then
    fail "Arquivo de ambiente da API nao encontrado ou sem leitura para discovery-api: $api_env_file"
  fi

  local confirm
  read -r -p "Confirmar reset SOMENTE do MFA de '$target_login'? A senha NAO sera alterada. (S/n): " confirm
  confirm="$(printf '%s' "${confirm:-s}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
  case "$confirm" in
    s|sim|y|yes|1) ;;
    *) echo "Reset de MFA cancelado."; return 0 ;;
  esac

  log "Executando reset MFA-only para '$target_login' (senha inalterada)..."

  local output
  output="$(sudo -u discovery-api env \
    DISCOVERY_API_MAINTENANCE_ENV_FILE="$api_env_file" \
    DISCOVERY_API_MAINTENANCE_CURRENT="$api_current" \
    DISCOVERY_API_BOOTSTRAP_LOGIN="$target_login" \
    bash -lc '
      set -euo pipefail
      while IFS= read -r line || [[ -n "$line" ]]; do
        line="${line%$'"'"'\r'"'"'}"
        case "$line" in ""|\#*) continue ;; esac
        export "$line"
      done < "$DISCOVERY_API_MAINTENANCE_ENV_FILE"
      cd "$DISCOVERY_API_MAINTENANCE_CURRENT"
      export Logging__LogLevel__Default=Warning
      export Logging__LogLevel__Microsoft=Warning
      export Logging__LogLevel__Microsoft__EntityFrameworkCore=Warning
      export Logging__LogLevel__FluentMigrator=Warning
      "$DISCOVERY_API_MAINTENANCE_CURRENT/Discovery.Api" --recover-admin --login "$DISCOVERY_API_BOOTSTRAP_LOGIN" --reset-mfa-only
    ' 2>&1)" || {
    local exit_code=$?
    echo
    echo "Output do recover-admin:"
    printf '%s\n' "$output"
    echo
    if (( exit_code == 1 )); then
      log "O usuario '$target_login' nao foi encontrado (nem por login, nem por email)."
      log "Dica: confirme se '$target_login' e o login OU o email correto da conta."
      log "Para criar um usuario, use as opcoes 1, 2 ou 4 do menu."
    fi
    return "$exit_code"
  }

  printf '%s\n' "$output"
}

print_recover_admin_help() {
  local api_env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  local api_current="${DISCOVERY_API_CURRENT:-/opt/discovery-api/current}"

  if ! sudo -u discovery-api test -x "$api_current/Discovery.Api"; then
    fail "Binario da API nao encontrado em $api_current/Discovery.Api"
  fi
  if ! sudo -u discovery-api test -r "$api_env_file"; then
    fail "Arquivo de ambiente da API nao encontrado ou sem leitura para discovery-api: $api_env_file"
  fi

  sudo -u discovery-api env \
    DISCOVERY_API_MAINTENANCE_ENV_FILE="$api_env_file" \
    DISCOVERY_API_MAINTENANCE_CURRENT="$api_current" \
    bash -lc '
      set -euo pipefail
      while IFS= read -r line || [[ -n "$line" ]]; do
        line="${line%$'"'"'\r'"'"'}"
        case "$line" in ""|\#*) continue ;; esac
        export "$line"
      done < "$DISCOVERY_API_MAINTENANCE_ENV_FILE"
      cd "$DISCOVERY_API_MAINTENANCE_CURRENT"
      "$DISCOVERY_API_MAINTENANCE_CURRENT/Discovery.Api" --recover-admin-help
    '
}

pause_maintenance_menu() {
  echo
  echo "Pressione Enter para voltar ao menu de manutencao..."
  read -r _
}

apply_maintenance_mode() {
  set_log_context "maintenance"
  load_existing_maintenance_defaults

  local api_env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  if ! sudo test -f "$api_env_file"; then
    fail "Arquivo de ambiente da API nao encontrado: $api_env_file. Execute a instalacao completa antes do modo de manutencao."
  fi

  if [[ "${NON_INTERACTIVE:-0}" -eq 1 ]]; then
    fail "Modo de manutencao exige terminal interativo. Remova --non-interactive para usar esse menu."
  fi

  while true; do
    wizard_header "Manutencao avancada" "$(wizard_step_label "3/8" "2/7")"
    echo "Escolha a acao administrativa desejada:"
    echo "1) Resetar senha + MFA de um usuario (reativa e cria se ausente)"
    echo "2) Resetar senha mantendo MFA (reativa e cria se ausente)"
    echo "3) Resetar SOMENTE o MFA (senha inalterada, usuario deve existir)"
    echo "4) Recriar/garantir admin padrao (login admin, senha automatica, reset MFA)"
    echo "5) Ver ajuda completa do recover-admin"
    echo "6) Trocar provedor de certificado TLS (self-signed/ZeroSSL/Let's Encrypt)"
    echo "7) Limpeza de dados (builds antigos, temp, journal, cache)"
    echo "8) Regravar/atualizar a configuracao do object storage (forcado)"
    echo "9) Configuracoes avancadas de build e update (build incremental, updates do SO, branch, retencao)"
    echo "10) Configurar Cloudflare Turnstile (CAPTCHA no login: ativar/desativar e chaves)"
    echo "0) Voltar / Sair"
    echo "Dica: digite 'voltar' (ou '<') para retornar ao menu anterior."
    echo "----------------------------------------"

    local selected_option
    read -r -p "Opcao [1]: " selected_option
    if is_wizard_back_input "$selected_option"; then
      return "${WIZARD_BACK_RC:-10}"
    fi
    selected_option="${selected_option:-1}"
    selected_option="$(printf '%s' "$selected_option" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

    local m_rc=0
    case "$selected_option" in
      1)
        local target_login="" target_password=""
        m_rc=0; target_login="$(prompt_maintenance_login "Login ou email alvo [admin]: " "admin")" || m_rc=$?
        (( m_rc == ${WIZARD_BACK_RC:-10} )) && continue
        m_rc=0; target_password="$(prompt_maintenance_password_optional)" || m_rc=$?
        (( m_rc == ${WIZARD_BACK_RC:-10} )) && continue
        log "Executando recover-admin para '$target_login' com reset de MFA"
        run_recover_admin_maintenance "$target_login" "$target_password" "1" "1" "1"
        pause_maintenance_menu ;;
      2)
        local keep_login="" keep_password=""
        m_rc=0; keep_login="$(prompt_maintenance_login "Login ou email alvo [admin]: " "admin")" || m_rc=$?
        (( m_rc == ${WIZARD_BACK_RC:-10} )) && continue
        m_rc=0; keep_password="$(prompt_maintenance_password_optional)" || m_rc=$?
        (( m_rc == ${WIZARD_BACK_RC:-10} )) && continue
        log "Executando recover-admin para '$keep_login' mantendo MFA atual"
        run_recover_admin_maintenance "$keep_login" "$keep_password" "0" "1" "1"
        pause_maintenance_menu ;;
      3)
        local mfa_login=""
        m_rc=0; mfa_login="$(prompt_maintenance_login "Login ou email alvo [admin]: " "admin")" || m_rc=$?
        (( m_rc == ${WIZARD_BACK_RC:-10} )) && continue
        run_reset_mfa_only "$mfa_login" || true
        pause_maintenance_menu ;;
      4)
        log "Executando recover-admin para login admin (cria se ausente)"
        run_recover_admin_maintenance "admin" "" "1" "1" "1"
        pause_maintenance_menu ;;
      5)
        print_recover_admin_help
        pause_maintenance_menu ;;
      6)
        switch_tls_provider
        pause_maintenance_menu ;;
      7)
        data_cleanup_menu ;;
      8)
        force_refresh_object_storage
        pause_maintenance_menu ;;
      9)
        configure_update_build_settings ;;
      10)
        configure_turnstile_settings ;;
      0|sair|exit|q|quit)
        log "Saindo do modo de manutencao"
        return 0 ;;
      *)
        echo "Opcao invalida: $selected_option" >&2 ;;
    esac
  done
}

# ── Regravar configuracao do object storage (menu de manutencao, opcao 8) ──
#
# O update normal e idempotente: quando o bloco do discovery.env, a configuracao
# no banco e o bucket do RustFS ja estao iguais, NADA e regravado (evita inflar
# Version/UpdatedBy/audit a cada update). Esta opcao existe para quando o
# operador precisa forcar: mudou algo pelo console, quer reassinar a credencial
# do env na configuracao do banco, ou deseja apenas reexecutar/retestar o
# storage. Usa DISCOVERY_OBJECT_STORAGE_FORCE=1 internamente (local, some ao
# retornar) e pede confirmacao antes de alterar.
force_refresh_object_storage() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  sudo test -f "$env_file" || fail "Arquivo de ambiente da API nao encontrado: $env_file"

  echo
  echo "Regravacao FORCADA do object storage:"
  echo "- bloco de variaveis em $env_file"
  echo "- configuracao no banco (--force; o segredo do env substitui o gravado)"
  echo "- bucket no RustFS local (quando o modo persistido for rustfs)"
  local confirm
  read -r -p "Confirmar regravacao forcada? (s/N): " confirm
  confirm="$(printf '%s' "${confirm:-n}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
  case "$confirm" in
    s|sim|y|yes|1) ;;
    *) log "Regravacao do object storage cancelada."; return ;;
  esac

  # local: visivel para as funcoes chamadas (escopo dinamico do bash) e removido
  # ao retornar, para nao deixar o menu inteiro em modo forcado.
  local DISCOVERY_OBJECT_STORAGE_FORCE=1

  load_existing_object_storage_defaults
  normalize_object_storage_settings

  local before_hash after_hash
  before_hash="$(sudo sha256sum "$env_file" 2>/dev/null | awk '{print $1}' || true)"

  update_object_storage_environment_file || warn "Falha ao regravar as variaveis de storage (nao-bloqueante)"
  after_hash="$(sudo sha256sum "$env_file" 2>/dev/null | awk '{print $1}' || true)"

  case "$DISCOVERY_OBJECT_STORAGE_MODE" in
    rustfs)
      create_rustfs_bucket "$DISCOVERY_OBJECT_STORAGE_BUCKET" || warn "Falha ao garantir o bucket no RustFS (nao-bloqueante)" ;;
    external)
      log "Storage externo: nada a criar nesta maquina." ;;
    *)
      log "Storage nao configurado (skip); nada a regravar no banco."
      return ;;
  esac

  if declare -F configure_object_storage_in_database >/dev/null 2>&1; then
    configure_object_storage_in_database || warn "Falha ao regravar a configuracao do storage no banco (nao-bloqueante)"
  fi

  if [[ "$before_hash" != "$after_hash" ]]; then
    echo
    warn "As variaveis do object storage mudaram em $env_file; a API precisa reiniciar para aplicar."
    local restart
    read -r -p "Reiniciar discovery-api agora? (s/N): " restart
    restart="$(printf '%s' "${restart:-n}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
    case "$restart" in
      s|sim|y|yes|1)
        sudo systemctl restart discovery-api && log "discovery-api reiniciada." || warn "Falha ao reiniciar discovery-api." ;;
      *)
        log "Restart nao executado. Quando puder, rode: sudo systemctl restart discovery-api" ;;
    esac
  else
    log "Nenhuma alteracao nas variaveis do env; restart da API nao e necessario."
  fi
}

# ── Troca de provedor de certificado TLS ───────────────────────────────────

# Troca o provedor de certificado TLS (self-signed / zerossl-acme / letsencrypt-acme)
# em uma instalacao existente. Emite o novo certificado, atualiza o discovery.env
# e ajusta os timers de renovacao.
switch_tls_provider() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  sudo test -f "$env_file" || fail "Arquivo de ambiente da API nao encontrado: $env_file"

  # Carrega defaults existentes para preservar credenciais.
  load_existing_tls_defaults

  local current_provider="${TLS_CERT_PROVIDER:-self-signed}"
  echo
  echo "Provedor de certificado TLS atual: $current_provider"
  echo "1) self-signed  - certificado local gerado pelo instalador"
  echo "2) zerossl-acme - ZeroSSL via ACME com validacao DNS"
  echo "3) letsencrypt-acme - Let's Encrypt via ACME com validacao DNS"
  echo "0) Cancelar"
  echo "----------------------------------------"

  local new_provider
  read -r -p "Novo provedor [0]: " new_provider
  if is_wizard_back_input "$new_provider"; then
    log "Troca de TLS cancelada."
    return 0
  fi
  new_provider="${new_provider:-0}"
  new_provider="$(printf '%s' "$new_provider" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

  case "$new_provider" in
    1|self-signed) new_provider="self-signed" ;;
    2|zerossl|zerossl-acme) new_provider="zerossl-acme" ;;
    3|letsencrypt|lets-encrypt|letsencrypt-acme) new_provider="letsencrypt-acme" ;;
    0|cancelar|sair|exit|q|quit) log "Troca de TLS cancelada."; return 0 ;;
    *) echo "Opcao invalida: $new_provider" >&2; return 0 ;;
  esac

  if [[ "$new_provider" == "$current_provider" ]]; then
    log "O provedor ja e $new_provider; nada a fazer."
    return 0
  fi

  # Coleta configuracao do novo provider (se ACME).
  local tls_rc=0
  if [[ "$new_provider" == "zerossl-acme" ]]; then
    prompt_zerossl_acme_configuration || tls_rc=$?
  elif [[ "$new_provider" == "letsencrypt-acme" ]]; then
    prompt_letsencrypt_acme_configuration || tls_rc=$?
  fi
  if (( tls_rc == ${WIZARD_BACK_RC:-10} )); then
    log "Troca de TLS cancelada."
    return 0
  elif (( tls_rc != 0 )); then
    return "$tls_rc"
  fi

  TLS_CERT_PROVIDER="$new_provider"
  normalize_tls_certificate_provider

  # Persiste as credenciais do novo provedor ANTES de emitir: o template ACME
  # le os valores do discovery.env (nunca via argv — segredo em /proc).
  local tmp_file; tmp_file="$(mktemp)"
  sudo cat "$env_file" > "$tmp_file"

  _set_env_key() {
    local key="$1" value="$2"
    if grep -q "^${key}=" "$tmp_file" 2>/dev/null; then
      sed -i "s|^${key}=.*|${key}=${value}|" "$tmp_file"
    else
      printf '%s=%s\n' "$key" "$value" >> "$tmp_file"
    fi
  }

  _set_env_key "TLS_CERT_PROVIDER" "$TLS_CERT_PROVIDER"
  _set_env_key "ZEROSSL_CERT_DOMAIN" "${ZEROSSL_CERT_DOMAIN:-}"
  _set_env_key "ZEROSSL_CERT_ALT_DOMAINS" "${ZEROSSL_CERT_ALT_DOMAINS:-}"
  _set_env_key "ZEROSSL_ACME_EMAIL" "${ZEROSSL_ACME_EMAIL:-}"
  _set_env_key "ZEROSSL_ACME_EAB_KID" "${ZEROSSL_ACME_EAB_KID:-}"
  _set_env_key "ZEROSSL_ACME_EAB_HMAC_KEY" "${ZEROSSL_ACME_EAB_HMAC_KEY:-}"
  _set_env_key "ZEROSSL_DNS_RESOLVERS" "${ZEROSSL_DNS_RESOLVERS:-1.1.1.1,8.8.8.8}"
  _set_env_key "ZEROSSL_DNS_PROPAGATION_TIMEOUT_SECONDS" "${ZEROSSL_DNS_PROPAGATION_TIMEOUT_SECONDS:-600}"
  _set_env_key "ZEROSSL_DNS_POLL_INTERVAL_SECONDS" "${ZEROSSL_DNS_POLL_INTERVAL_SECONDS:-15}"
  _set_env_key "ZEROSSL_RENEW_DAYS_BEFORE_EXPIRY" "${ZEROSSL_RENEW_DAYS_BEFORE_EXPIRY:-30}"
  _set_env_key "ZEROSSL_AUTO_RENEW_ENABLED" "${ZEROSSL_AUTO_RENEW_ENABLED:-1}"
  _set_env_key "ZEROSSL_DNS_AUTOMATION_HOOK" "${ZEROSSL_DNS_AUTOMATION_HOOK:-}"
  _set_env_key "LETSENCRYPT_CERT_DOMAIN" "${LETSENCRYPT_CERT_DOMAIN:-}"
  _set_env_key "LETSENCRYPT_CERT_ALT_DOMAINS" "${LETSENCRYPT_CERT_ALT_DOMAINS:-}"
  _set_env_key "LETSENCRYPT_ACME_EMAIL" "${LETSENCRYPT_ACME_EMAIL:-}"
  _set_env_key "LETSENCRYPT_DNS_RESOLVERS" "${LETSENCRYPT_DNS_RESOLVERS:-1.1.1.1,8.8.8.8}"
  _set_env_key "LETSENCRYPT_DNS_PROPAGATION_TIMEOUT_SECONDS" "${LETSENCRYPT_DNS_PROPAGATION_TIMEOUT_SECONDS:-600}"
  _set_env_key "LETSENCRYPT_DNS_POLL_INTERVAL_SECONDS" "${LETSENCRYPT_DNS_POLL_INTERVAL_SECONDS:-15}"
  _set_env_key "LETSENCRYPT_RENEW_DAYS_BEFORE_EXPIRY" "${LETSENCRYPT_RENEW_DAYS_BEFORE_EXPIRY:-30}"
  _set_env_key "LETSENCRYPT_AUTO_RENEW_ENABLED" "${LETSENCRYPT_AUTO_RENEW_ENABLED:-1}"
  _set_env_key "LETSENCRYPT_DNS_AUTOMATION_HOOK" "${LETSENCRYPT_DNS_AUTOMATION_HOOK:-}"

  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"

  # Emite o novo certificado (le os valores recem-persistidos do discovery.env).
  log "Trocando provedor TLS para $TLS_CERT_PROVIDER"
  setup_proxy_certificate

  # Ajusta os timers de renovacao (desativa o antigo, ativa o novo).
  sudo systemctl disable --now discovery-zerossl-renew.timer >/dev/null 2>&1 || true
  sudo systemctl disable --now discovery-letsencrypt-renew.timer >/dev/null 2>&1 || true
  setup_zerossl_renewal_timer
  setup_letsencrypt_renewal_timer

  log "Provedor TLS alterado para $TLS_CERT_PROVIDER com sucesso."
}

# ── Limpeza de dados (M-fix: menu de manutenção, opção 7) ──────────────────

data_cleanup_menu() {
  wizard_header "Limpeza de dados" "Manutenção"
  echo "Selecione o que deseja limpar (0 para sair, T para todos de uma vez):"
  echo "1) Builds antigos do agente (agent-update-builds)"
  echo "2) Journal do systemd (logs do systemd-journald)"
  echo "3) Cache do Go build (GOCACHE)"
  echo "4) Temp files (/tmp e staging)"
  echo "T) TODOS os itens de uma vez"
  echo "0) Voltar"
  echo "----------------------------------------"

  local selected_option
  read -r -p "Opcao [0]: " selected_option
  if is_wizard_back_input "$selected_option"; then
    return 0
  fi
  selected_option="${selected_option:-0}"

  case "$selected_option" in
    1)
      cleanup_agent_builds
      pause_maintenance_menu ;;
    2)
      cleanup_journal
      pause_maintenance_menu ;;
    3)
      cleanup_go_cache
      pause_maintenance_menu ;;
    4)
      cleanup_temp_files
      pause_maintenance_menu ;;
    T|t)
      echo "--- Executando limpeza completa ---"
      cleanup_agent_builds
      cleanup_journal
      cleanup_go_cache
      cleanup_temp_files
      echo "--- Limpeza completa concluída ---"
      pause_maintenance_menu ;;
    0)
      return 0 ;;
    *)
      echo "Opção inválida." >&2 ;;
  esac
}

cleanup_agent_builds() {
  local builds_dir="${DISCOVERY_API_SHARED:-/opt/discovery-api/shared}/agent-update-builds"
  if ! sudo test -d "$builds_dir"; then
    echo "[cleanup] diretório não existe: $builds_dir"
    return
  fi
  local before after
  before=$(sudo du -sh "$builds_dir" 2>/dev/null | cut -f1)
  echo "[cleanup] builds antigos — antes: $before"
  # Remove TODOS os builds EXCETO a versão ativa (a mais recente).
  local active_version
  active_version=$(sudo ls "$builds_dir/agent-updates/current/" 2>/dev/null | sort -V | tail -1)
  if [[ -n "$active_version" ]]; then
    echo "[cleanup] versão ativa: $active_version (preservada)"
    local ver_dir ver_name size
    while IFS= read -r ver_dir; do
      [[ -n "$ver_dir" ]] || continue
      ver_name=$(basename "$ver_dir")
      if [[ "$ver_name" != "$active_version" ]]; then
        size=$(sudo du -sh "$ver_dir" 2>/dev/null | cut -f1)
        echo "[cleanup] removendo build antigo: $ver_name ($size)"
        sudo rm -rf "$ver_dir"
      fi
    done < <(sudo find "$builds_dir/agent-updates/current" -mindepth 1 -maxdepth 1 -type d 2>/dev/null || true)
  fi
  # Remove diretórios vazios.
  sudo find "$builds_dir" -type d -empty -delete 2>/dev/null || true
  after=$(sudo du -sh "$builds_dir" 2>/dev/null | cut -f1)
  echo "[cleanup] builds antigos — depois: $after"
}

cleanup_journal() {
  local before
  before=$(sudo journalctl --disk-usage 2>/dev/null | grep -oP "[\d.]+[GKM]" | head -1 || echo "?")
  echo "[cleanup] journal — antes: $before"
  # Reduz o journal para 200 MB máximo e 2 semanas de retenção.
  sudo journalctl --vacuum-size=200M --vacuum-time=14d 2>/dev/null || true
  local after
  after=$(sudo journalctl --disk-usage 2>/dev/null | grep -oP "[\d.]+[GKM]" | head -1 || echo "?")
  echo "[cleanup] journal — depois: $after"
}

cleanup_go_cache() {
  local gocache
  gocache=$(go env GOCACHE 2>/dev/null || echo "")
  if [[ -z "$gocache" || ! -d "$gocache" ]]; then
    echo "[cleanup] Go cache não encontrado (go não instalado ou GOCACHE vazio)"
    return
  fi
  local before
  before=$(du -sh "$gocache" 2>/dev/null | cut -f1)
  echo "[cleanup] Go cache — antes: $before"
  go clean -cache 2>/dev/null || true
  echo "[cleanup] Go cache limpo"
}

cleanup_temp_files() {
  echo "[cleanup] limpando temp files..."
  # Staging de instaladores P2P (agent-side, já limpos pelo agente)
  sudo rm -rf /tmp/Discovery 2>/dev/null || true
  sudo rm -rf "${DISCOVERY_API_BASE:-/opt/discovery-api}/shared/tmp" 2>/dev/null || true
  # Temp do sistema (arquivos com mais de 7 dias)
  sudo find /tmp -maxdepth 1 -type f -mtime +7 -delete 2>/dev/null || true
  echo "[cleanup] temp files limpos"
}

# ── Configuracoes avancadas de build e update (menu de manutencao, opcao 9) ──

configure_update_build_settings() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  sudo test -f "$env_file" || fail "Arquivo de ambiente da API nao encontrado: $env_file"

  _read_env_or_default() {
    local key="$1" fallback="$2" val=""
    val="$(sudo awk -F= -v k="$key" '$1 == k { sub("^[^=]*=",""); print; exit }' "$env_file" 2>/dev/null || true)"
    printf '%s' "${val:-$fallback}"
  }

  _persist_env_updates() {
    local tmp_file; tmp_file="$(mktemp)"
    sudo cat "$env_file" > "$tmp_file"
    while (( $# >= 2 )); do
      local k="$1" v="$2"
      shift 2
      if grep -q "^${k}=" "$tmp_file" 2>/dev/null; then
        sed -i "s|^${k}=.*|${k}=${v}|" "$tmp_file"
      else
        printf '%s=%s\n' "$k" "$v" >> "$tmp_file"
      fi
    done
    sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
    rm -f "$tmp_file"
  }

  local clean_build_initial
  clean_build_initial="$(_read_env_or_default "DISCOVERY_CLEAN_BUILD" "1")"
  local clean_build_changed=0

  while true; do
    local cur_clean cur_os_updates cur_branch cur_nginx cur_keep cur_timeout
    cur_clean="$(_read_env_or_default "DISCOVERY_CLEAN_BUILD" "1")"
    cur_os_updates="$(_read_env_or_default "DISCOVERY_APPLY_SYSTEM_UPDATES" "1")"
    cur_branch="$(_read_env_or_default "DISCOVERY_GIT_BRANCH" "release")"
    cur_nginx="$(_read_env_or_default "DISCOVERY_REFRESH_INFRA_CONFIG" "1")"
    cur_keep="$(_read_env_or_default "DISCOVERY_KEEP_RELEASES" "5")"
    cur_timeout="$(_read_env_or_default "DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS" "1800")"

    local clean_label="Limpo (1)"
    [[ "$cur_clean" == "0" ]] && clean_label="Incremental (0)"
    local os_label="Ativo (1)"
    [[ "$cur_os_updates" == "0" ]] && os_label="Desativado (0)"
    local nginx_label="Sim (1)"
    [[ "$cur_nginx" == "0" ]] && nginx_label="Nao (0)"

    wizard_header "Configuracoes avancadas de build e update" "Manutencao"
    echo "Arquivo: $env_file"
    echo "1) Modo de build (API/portal/Go): $clean_label"
    echo "2) Updates automaticos do SO (apt): $os_label"
    echo "3) Canal/branch de update: $cur_branch"
    echo "4) Regenerar config do Nginx no update: $nginx_label"
    echo "5) Releases antigas mantidas para rollback: $cur_keep"
    echo "6) Timeout de espera do rebuild do agente (s): $cur_timeout"
    echo "0) Voltar"
    echo "----------------------------------------"

    local opt
    read -r -p "Opcao [0]: " opt
    if is_wizard_back_input "$opt"; then
      break
    fi
    opt="${opt:-0}"

    case "$opt" in
      1)
        local new_clean="0"
        [[ "$cur_clean" == "0" ]] && new_clean="1"
        _persist_env_updates "DISCOVERY_CLEAN_BUILD" "$new_clean"
        DISCOVERY_CLEAN_BUILD="$new_clean"
        clean_build_changed=1
        if [[ "$new_clean" == "0" ]]; then
          log "Modo de build alterado para Incremental (DISCOVERY_CLEAN_BUILD=0)."
        else
          log "Modo de build alterado para Limpo (DISCOVERY_CLEAN_BUILD=1)."
        fi
        ;;
      2)
        local new_os="0"
        [[ "$cur_os_updates" == "0" ]] && new_os="1"
        _persist_env_updates "DISCOVERY_APPLY_SYSTEM_UPDATES" "$new_os"
        DISCOVERY_APPLY_SYSTEM_UPDATES="$new_os"
        log "Updates automaticos do SO alterado para: $new_os"
        ;;
      3)
        local new_branch
        read -r -p "Nova branch/canal [$cur_branch]: " new_branch
        new_branch="$(printf '%s' "${new_branch:-$cur_branch}" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        if [[ "$new_branch" =~ ^[A-Za-z0-9._/-]+$ ]]; then
          _persist_env_updates "DISCOVERY_GIT_BRANCH" "$new_branch"
          DISCOVERY_GIT_BRANCH="$new_branch"
          log "Branch de update alterada para: $new_branch"
        else
          warn "Branch invalida: '$new_branch'. Use apenas letras, numeros, '.', '_', '/' ou '-'."
        fi
        ;;
      4)
        local new_nginx="0"
        [[ "$cur_nginx" == "0" ]] && new_nginx="1"
        _persist_env_updates "DISCOVERY_REFRESH_INFRA_CONFIG" "$new_nginx"
        DISCOVERY_REFRESH_INFRA_CONFIG="$new_nginx"
        log "Regenerar Nginx no update alterado para: $new_nginx"
        ;;
      5)
        local new_keep
        read -r -p "Quantidade de releases para manter (>= 2) [$cur_keep]: " new_keep
        new_keep="${new_keep:-$cur_keep}"
        if [[ "$new_keep" =~ ^[0-9]+$ ]] && (( new_keep >= 2 )); then
          _persist_env_updates "DISCOVERY_KEEP_RELEASES" "$new_keep"
          DISCOVERY_KEEP_RELEASES="$new_keep"
          log "Retencao de releases alterada para: $new_keep"
        else
          warn "Valor invalido: '$new_keep'. Informe um inteiro >= 2."
        fi
        ;;
      6)
        local new_timeout
        read -r -p "Timeout do rebuild do agente em segundos (>= 120) [$cur_timeout]: " new_timeout
        new_timeout="${new_timeout:-$cur_timeout}"
        if [[ "$new_timeout" =~ ^[0-9]+$ ]] && (( new_timeout >= 120 )); then
          _persist_env_updates "DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS" "$new_timeout"
          DISCOVERY_AGENT_REBUILD_TIMEOUT_SECONDS="$new_timeout"
          log "Timeout de rebuild do agente alterado para: ${new_timeout}s"
        else
          warn "Valor invalido: '$new_timeout'. Informe um inteiro >= 120."
        fi
        ;;
      0)
        break
        ;;
      *)
        echo "Opcao invalida: $opt" >&2
        ;;
    esac
  done

  local clean_build_final
  clean_build_final="$(_read_env_or_default "DISCOVERY_CLEAN_BUILD" "1")"
  if [[ "$clean_build_changed" -eq 1 && "$clean_build_final" != "$clean_build_initial" ]]; then
    echo
    warn "DISCOVERY_CLEAN_BUILD foi alterado; o cache Go do rebuild do agente na API le essa variavel no startup."
    local restart_choice
    read -r -p "Reiniciar discovery-api agora para aplicar na API? (s/N): " restart_choice
    restart_choice="$(printf '%s' "${restart_choice:-n}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
    case "$restart_choice" in
      s|sim|y|yes|1)
        sudo systemctl restart discovery-api && log "discovery-api reiniciada." || warn "Falha ao reiniciar discovery-api." ;;
      *)
        log "Restart nao executado. Quando puder, rode: sudo systemctl restart discovery-api" ;;
    esac
  fi
}

# ── Cloudflare Turnstile (menu de manutencao, opcao 10) ────────────────────

configure_turnstile_settings() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  sudo test -f "$env_file" || fail "Arquivo de ambiente da API nao encontrado: $env_file"

  local changed=0

  while true; do
    TURNSTILE_ENABLED=""
    TURNSTILE_SITE_KEY=""
    TURNSTILE_SECRET_KEY=""
    TURNSTILE_ALLOWED_HOSTNAMES=""
    load_existing_turnstile_defaults
    TURNSTILE_ENABLED="${TURNSTILE_ENABLED:-0}"
    case "$(printf '%s' "$TURNSTILE_ENABLED" | tr '[:upper:]' '[:lower:]')" in
      1|true|yes|y|sim|s) TURNSTILE_ENABLED="1" ;;
      *) TURNSTILE_ENABLED="0" ;;
    esac

    local status_label="Desativado"
    [[ "$TURNSTILE_ENABLED" == "1" ]] && status_label="Ativo"
    local site_key_label="${TURNSTILE_SITE_KEY:-<nao definida>}"
    local secret_label="ausente"
    [[ -n "${TURNSTILE_SECRET_KEY:-}" ]] && secret_label="configurada (nao exibida)"
    local hostnames_label="${TURNSTILE_ALLOWED_HOSTNAMES:-<automatico>}"

    wizard_header "Cloudflare Turnstile (CAPTCHA no login)" "Manutencao"
    echo "Arquivo: $env_file"
    echo "1) Status: $status_label (ativar / desativar)"
    echo "2) Site Key: $site_key_label"
    echo "3) Secret Key: $secret_label"
    echo "4) Hostnames permitidos: $hostnames_label"
    echo "5) Ver orientacoes de configuracao na Cloudflare"
    echo "0) Voltar"
    echo "----------------------------------------"

    local opt=""
    read -r -p "Opcao [0]: " opt
    if is_wizard_back_input "$opt"; then
      break
    fi
    opt="${opt:-0}"

    case "$opt" in
      1)
        if [[ "$TURNSTILE_ENABLED" == "1" ]]; then
          TURNSTILE_ENABLED="0"
          update_turnstile_environment_file 1
          changed=1
          log "Cloudflare Turnstile desativado no $env_file."
        else
          if [[ -z "${TURNSTILE_SITE_KEY:-}" ]]; then
            local new_site_key=""
            read -r -p "Cloudflare Turnstile Site Key: " new_site_key
            new_site_key="$(printf '%s' "$new_site_key" | tr -d '[:space:]')"
            if [[ -z "$new_site_key" ]]; then
              warn "Site Key obrigatoria para ativar o Turnstile."
              continue
            fi
            TURNSTILE_SITE_KEY="$new_site_key"
          fi
          if [[ -z "${TURNSTILE_SECRET_KEY:-}" ]]; then
            local new_secret_key=""
            read -r -s -p "Cloudflare Turnstile Secret Key: " new_secret_key
            printf '\n'
            new_secret_key="$(printf '%s' "$new_secret_key" | tr -d '[:space:]')"
            if [[ -z "$new_secret_key" ]]; then
              warn "Secret Key obrigatoria para ativar o Turnstile."
              continue
            fi
            TURNSTILE_SECRET_KEY="$new_secret_key"
          fi
          TURNSTILE_ENABLED="1"
          update_turnstile_environment_file 1
          changed=1
          log "Cloudflare Turnstile ativado no $env_file."
        fi
        ;;
      2)
        local input_site_key=""
        read -r -p "Nova Site Key [${TURNSTILE_SITE_KEY:-vazio}]: " input_site_key
        input_site_key="$(printf '%s' "$input_site_key" | tr -d '[:space:]')"
        if [[ -n "$input_site_key" ]]; then
          TURNSTILE_SITE_KEY="$input_site_key"
          update_turnstile_environment_file 1
          changed=1
          log "Site Key do Turnstile atualizada."
        else
          log "Site Key mantida sem alteracao."
        fi
        ;;
      3)
        local input_secret_key=""
        read -r -s -p "Nova Secret Key (Enter para manter atual): " input_secret_key
        printf '\n'
        input_secret_key="$(printf '%s' "$input_secret_key" | tr -d '[:space:]')"
        if [[ -n "$input_secret_key" ]]; then
          TURNSTILE_SECRET_KEY="$input_secret_key"
          update_turnstile_environment_file 1
          changed=1
          log "Secret Key do Turnstile atualizada."
        else
          log "Secret Key mantida sem alteracao."
        fi
        ;;
      4)
        echo "Informe os hostnames separados por virgula ou digite 'auto' para derivar automaticamente."
        local input_hosts=""
        read -r -p "Hostnames permitidos [${TURNSTILE_ALLOWED_HOSTNAMES:-auto}]: " input_hosts
        input_hosts="$(printf '%s' "$input_hosts" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
        if [[ "$input_hosts" == "auto" ]]; then
          TURNSTILE_ALLOWED_HOSTNAMES=""
          update_turnstile_environment_file 1
          changed=1
          log "Hostnames permitidos redefinidos para modo automatico."
        elif [[ -n "$input_hosts" ]]; then
          TURNSTILE_ALLOWED_HOSTNAMES="$input_hosts"
          update_turnstile_environment_file 1
          changed=1
          log "Hostnames permitidos do Turnstile atualizados."
        fi
        ;;
      5)
        echo
        print_turnstile_setup_guidance
        pause_maintenance_menu
        ;;
      0)
        break
        ;;
      *)
        echo "Opcao invalida: $opt" >&2
        ;;
    esac
  done

  if [[ "$changed" -eq 1 ]]; then
    echo
    log "Configuracao do Turnstile salva em $env_file (preservada em futuros --mode update)."
    local apply_now=""
    read -r -p "Aplicar agora (regenerar config do Nginx e reiniciar discovery-api)? (S/n): " apply_now
    apply_now="$(printf '%s' "${apply_now:-s}" | tr '[:upper:]' '[:lower:]' | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
    case "$apply_now" in
      s|sim|y|yes|1)
        DISCOVERY_SITE_BASE="${DISCOVERY_SITE_BASE:-/opt/discovery-site}"
        DISCOVERY_SITE_CURRENT="${DISCOVERY_SITE_CURRENT:-${DISCOVERY_SITE_BASE}/current}"
        load_existing_tls_defaults
        write_site_proxy_config || warn "Falha ao atualizar config do Nginx (nao-bloqueante)"
        if sudo systemctl list-unit-files --no-legend discovery-api.service 2>/dev/null | grep -q .; then
          sudo systemctl restart discovery-api && log "discovery-api reiniciada com Turnstile atualizado." || warn "Falha ao reiniciar discovery-api."
        fi
        ;;
      *)
        log "Aplicacao imediata adiada. Execute '--mode update' ou reinicie discovery-api e nginx."
        ;;
    esac
  fi
}