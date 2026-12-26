# Discovery RMM installer – deployment (publish, environment file, systemd, Nginx)
# Requires: common.sh (log, warn, fail, build_https_origin_from_host, build_portal_access_url, normalize_host_without_scheme, resolve_fido2_server_domain, build_nip_io_host_from_ipv4, is_ipv4_address)

# Remove releases antigas mantendo apenas as N mais recentes (DISCOVERY_KEEP_RELEASES).
# Usa chown para corrigir ownership de releases criadas como root antes de remover.
cleanup_old_releases() {
  local releases_dir="$1"
  local keep="${DISCOVERY_KEEP_RELEASES:-5}"

  mapfile -t release_dirs < <(sudo -u discovery-api ls -1dt "$releases_dir"/* 2>/dev/null || true)
  if (( ${#release_dirs[@]} <= keep )); then
    return
  fi

  # Nunca apagar a release apontada pelo symlink `current` (alvo de rollback).
  local current_link current_target=""
  current_link="$(dirname "$releases_dir")/current"
  if sudo -u discovery-api test -L "$current_link" 2>/dev/null; then
    current_target="$(sudo -u discovery-api readlink -f "$current_link" 2>/dev/null || true)"
  fi

  log "Removendo $(( ${#release_dirs[@]} - keep )) release(s) antiga(s) em $releases_dir"
  for old_release in "${release_dirs[@]:$keep}"; do
    if [[ -n "$current_target" && "$(sudo -u discovery-api readlink -f "$old_release" 2>/dev/null || true)" == "$current_target" ]]; then
      warn "Pulando release atual em uso (rollback): $(basename "$old_release")"
      continue
    fi
    # Corrige ownership caso a release tenha sido criada como root (deploy manual)
    sudo chown -R discovery-api:discovery-api "$old_release" 2>/dev/null || true
    if sudo -u discovery-api rm -rf "$old_release" 2>/dev/null; then
      log "Release antiga removida: $(basename "$old_release")"
    else
      warn "Nao foi possivel remover release antiga: $(basename "$old_release")"
    fi
  done
}

ensure_discovery_tree_writable() {
  local tree_dir="$1"
  local label="$2"

  if ! sudo test -d "$tree_dir"; then
    fail "Diretorio esperado nao encontrado para ${label}: $tree_dir"
  fi

  local mismatch_path
  mismatch_path="$(sudo find "$tree_dir" -not -user discovery-api -print -quit 2>/dev/null || true)"
  if [[ -n "$mismatch_path" ]]; then
    warn "Ownership inconsistente em ${label} detectado ($mismatch_path). Corrigindo para discovery-api."
    sudo chown -R discovery-api:discovery-api "$tree_dir"
  fi

  if ! sudo -u discovery-api test -w "$tree_dir"; then
    fail "Usuario discovery-api sem permissao de escrita em ${label}: $tree_dir"
  fi
}

# Sufixo auditavel do release_id: deixa explicito no nome da release qual modo
# de build foi usado ("clean" = DISCOVERY_CLEAN_BUILD=1, "incremental" = 0).
# Antes o sufixo era "-initial" fixo e nao distinguia os modos no diagnostico.
# Deve ser chamado ANTES de qualquer log/acao que crie diretorios.
release_build_suffix() {
  if [[ "${DISCOVERY_CLEAN_BUILD:-1}" == "1" ]]; then
    printf '%s' "clean"
  else
    printf '%s' "incremental"
  fi
}

ensure_discovery_api_working_directory() {
  if ! sudo -u discovery-api test -x . 2>/dev/null; then
    cd /
  fi
}

publish_api() {
  log "Publicando Discovery.Api"
  local release_id; release_id="$(date +%Y%m%d%H%M%S)-$(release_build_suffix)"
  local release_dir="$DISCOVERY_API_RELEASES/$release_id"

  ensure_discovery_api_working_directory
  ensure_discovery_tree_writable "$DISCOVERY_API_SOURCE" "source da API"
  DISCOVERY_API_PREVIOUS_RELEASE=""
  if sudo -u discovery-api test -L "${DISCOVERY_API_CURRENT:-}" 2>/dev/null; then
    DISCOVERY_API_PREVIOUS_RELEASE="$(sudo -u discovery-api readlink -f "$DISCOVERY_API_CURRENT" 2>/dev/null || true)"
  fi
  sudo -u discovery-api mkdir -p "$release_dir"
  if [[ "${DISCOVERY_CLEAN_BUILD:-1}" == "1" ]]; then
    log "Limpando cache de build da API (obj/ bin/)"
    sudo -u discovery-api find "$DISCOVERY_API_SOURCE" -maxdepth 4 \( -name obj -o -name bin \) -type d -exec rm -rf {} +
  fi
  if ! sudo -u discovery-api env DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1 \
    dotnet publish "$DISCOVERY_API_SOURCE/src/Discovery.Api/Discovery.Api.csproj" \
    -c Release -r "$DISCOVERY_DOTNET_RUNTIME" --self-contained false --nologo -o "$release_dir" /p:UseAppHost=true; then
    sudo -u discovery-api rm -rf "$release_dir" 2>/dev/null || true
    fail "Falha no dotnet publish da release $release_id"
  fi

  # O appsettings*.json pubicado e removido de proposito (config vem do
  # discovery.env). Consequencia: o publisher do generate_discovery_env precisa
  # emitir as chaves operacionais de logging/HostOptions, senao o EF loga todo
  # SQL em Information e BackgroundServiceExceptionBehavior volta ao default
  # (StopHost). Ver o heredoc de generate_discovery_env.
  sudo -u discovery-api rm -f "$release_dir"/appsettings*.json || true
  # Valida o binario ANTES de trocar o symlink: falha de publish parcial nao
  # pode deixar `current` apontando para uma release quebrada.
  if ! sudo -u discovery-api test -x "$release_dir/Discovery.Api"; then
    sudo -u discovery-api rm -rf "$release_dir" 2>/dev/null || true
    fail "Binario Discovery.Api nao gerado na release $release_id"
  fi
  sudo -u discovery-api ln -s "$release_dir" "${DISCOVERY_API_CURRENT}.tmp.$$"
  sudo -u discovery-api mv -Tf "${DISCOVERY_API_CURRENT}.tmp.$$" "$DISCOVERY_API_CURRENT"

  cleanup_old_releases "$DISCOVERY_API_RELEASES"
}

apply_site_release_permissions() {
  local release_dir="$1"
  sudo find "$release_dir" -type d -exec chmod 755 {} +
  sudo find "$release_dir" -type f -exec chmod 644 {} +
}

# Cache npm persistente do usuario de servico.
# ATENCAO: `sudo -H` resolve HOME pelo /etc/passwd (HOME=/opt/discovery-api, NAO
# /var/lib/discovery-api, que e o HOME apenas do unit systemd). Usamos um caminho
# FIXO e explicito para nao depender de resolver HOME, e reaproveitamos o cache
# ja existente e populado (~116M) em /opt/discovery-api/.npm. Criar um cache novo
# (ex.: /var/lib/discovery-api/.npm) descartaria esse cache quente e forcaria um
# download completo — pior que hoje. Alternavel por DISCOVERY_NPM_CACHE.
ensure_service_npm_cache() {
  local cache_dir="${DISCOVERY_NPM_CACHE:-/opt/discovery-api/.npm}"
  if [[ ! -d "$cache_dir" ]]; then
    sudo mkdir -p "$cache_dir" 2>/dev/null || true
    sudo chown discovery-api:discovery-api "$cache_dir" 2>/dev/null || true
    sudo chmod 775 "$cache_dir" 2>/dev/null || true
  fi
  if ! sudo -u discovery-api test -w "$cache_dir" 2>/dev/null; then
    warn "Cache npm $cache_dir nao e gravavel por discovery-api; usando o cache padrao do npm."
    printf '%s' ""
    return 0
  fi
  printf '%s' "$cache_dir"
}

# Decide entre `npm ci` (limpo, reinstala do zero) e `npm install` (incremental,
# reaproveita node_modules). Retorna 0 => npm ci; 1 => npm install incremental.
# Regras:
#   - DISCOVERY_CLEAN_BUILD=1 -> sempre npm ci (comportamento limpo preservado);
#   - sem node_modules        -> npm ci (instalacao do zero e o caso correto);
#   - sem .package-lock.json  -> npm ci (node_modules nao foi criado por npm
#     moderno; o `npm install` incremental nao e confiavel nesse estado);
#   - package-lock.json mais novo que node_modules/.package-lock.json -> npm ci
#     (as dependencias mudaram desde a ultima instalacao);
#   - caso contrario          -> npm install incremental.
site_needs_npm_ci() {
  local site_source="$1"
  if [[ "${DISCOVERY_CLEAN_BUILD:-1}" == "1" ]]; then
    return 0
  fi
  if ! sudo -u discovery-api test -d "$site_source/node_modules" 2>/dev/null; then
    return 0
  fi
  # node_modules de outra ARQUITETURA/plataforma: o Vite 8 usa o binario nativo
  # @rolldown/binding-linux-<arch> (e o tailwind oxide). Um node_modules populado
  # em x86_64 e reaproveitado num host arm64 mantem o binding ERRADO e o build
  # quebra com "Cannot find module @rolldown/binding-linux-arm64-gnu" — erro que
  # nao aponta para o cache. Marcamos a arquitetura no node_modules na 1a
  # instalacao e forcamos npm ci quando ela muda.
  local arch_marker="$site_source/node_modules/.discovery-arch"
  local host_arch; host_arch="$(uname -m)"
  if ! sudo -u discovery-api test -f "$arch_marker" 2>/dev/null; then
    return 0
  fi
  local built_arch
  built_arch="$(sudo -u discovery-api cat "$arch_marker" 2>/dev/null || true)"
  if [[ "$built_arch" != "$host_arch" ]]; then
    warn "node_modules do portal foi instalado para '${built_arch:-desconhecida}' e o host e '$host_arch'; reinstalando do zero."
    return 0
  fi
  if ! sudo -u discovery-api test -f "$site_source/node_modules/.package-lock.json" 2>/dev/null; then
    return 0
  fi
  if ! sudo -u discovery-api test -f "$site_source/package-lock.json" 2>/dev/null; then
    return 0
  fi
  # OWNERSHIP: o .package-lock.json pertence ao discovery-api; um `test -nt`
  # rodando como o usuario instalador falharia com EACCES. Por isso o teste de
  # mtime roda como o proprio usuario de servico.
  local lock_file="$site_source/package-lock.json"
  local installed_lock="$site_source/node_modules/.package-lock.json"
  if ! sudo -u discovery-api test -r "$lock_file" -a -r "$installed_lock" 2>/dev/null; then
    # Nao foi possivel LER os locks (ex.: dono incorreto apos deploy manual como
    # root). Nesse estado o incremental nao e confiavel: cai para o npm ci.
    warn "Nao foi possivel ler os lockfiles do portal web; usando 'npm ci' por seguranca."
    return 0
  fi
  if sudo -u discovery-api test "$lock_file" -nt "$installed_lock" 2>/dev/null; then
    return 0
  fi
  return 1
}

# Instala as dependencias do portal web reaproveitando node_modules quando o
# build e incremental. Hoje o `npm ci` e INCONDICIONAL: ele sempre apaga
# node_modules (203M / ~27.890 arquivos) e reinstala do zero, o que anulava
# completamente a guarda de DISCOVERY_CLEAN_BUILD logo acima.
install_site_dependencies() {
  local site_source="$1"
  local npm_cache; npm_cache="$(ensure_service_npm_cache)"
  local -a npm_env=(sudo -u discovery-api -H env)
  if [[ -n "$npm_cache" ]]; then
    npm_env+=( "npm_config_cache=$npm_cache" )
  fi

  if site_needs_npm_ci "$site_source"; then
    log "Instalando dependencias do portal web com 'npm ci' (reinstalacao completa)"
    "${npm_env[@]}" npm --prefix "$site_source" ci --no-audit --no-fund
  else
    log "Instalando dependencias do portal web de forma incremental ('npm install --prefer-offline')"
    "${npm_env[@]}" npm --prefix "$site_source" install --prefer-offline --no-audit --no-fund
  fi

  # Marca a arquitetura deste node_modules: o Vite 8 carrega um binario nativo
  # por plataforma (@rolldown/binding-linux-<arch>), entao reaproveitar um
  # node_modules de outra arquitetura quebra o build. Ver site_needs_npm_ci.
  if sudo -u discovery-api test -d "$site_source/node_modules" 2>/dev/null; then
    printf "%s\n" "$(uname -m)" | sudo -u discovery-api tee "$site_source/node_modules/.discovery-arch" >/dev/null 2>&1 || true
  fi
}

publish_site() {
  log "Publicando portal web Discovery"
  local release_id; release_id="$(date +%Y%m%d%H%M%S)-$(release_build_suffix)"
  local release_dir="$DISCOVERY_SITE_RELEASES/$release_id"

  ensure_discovery_api_working_directory
  ensure_discovery_tree_writable "$DISCOVERY_SITE_SOURCE" "source do portal web"
  sudo -u discovery-api mkdir -p "$release_dir"
  if [[ "${DISCOVERY_CLEAN_BUILD:-1}" == "1" ]]; then
    log "Limpando cache de build do portal web (node_modules/.cache e dist/)"
    sudo -u discovery-api rm -rf "$DISCOVERY_SITE_SOURCE/node_modules/.cache" "$DISCOVERY_SITE_SOURCE/dist"
  fi
  install_site_dependencies "$DISCOVERY_SITE_SOURCE"
  if ! sudo -u discovery-api -H env \
    VITE_API_URL="$DISCOVERY_SITE_API_URL" \
    VITE_REALTIME_PROVIDER="$DISCOVERY_SITE_REALTIME_PROVIDER" \
    VITE_NATS_ENABLED="$DISCOVERY_SITE_NATS_ENABLED" \
    VITE_NATS_URL="$DISCOVERY_SITE_NATS_URL" \
    VITE_NATS_AUTH_MODE="$DISCOVERY_SITE_NATS_AUTH_MODE" \
    VITE_AGENT_OFFLINE_FALLBACK_MS="${DISCOVERY_SITE_AGENT_OFFLINE_FALLBACK_MS:-60000}" \
    VITE_TURNSTILE_ENABLED="$( [[ "${TURNSTILE_ENABLED:-0}" == "1" ]] && echo true || echo false )" \
    VITE_TURNSTILE_SITE_KEY="${TURNSTILE_SITE_KEY:-}" \
    npm --prefix "$DISCOVERY_SITE_SOURCE" run build; then
    sudo -u discovery-api rm -rf "$release_dir" 2>/dev/null || true
    fail "Falha no build do portal web (release $release_id)"
  fi

  if ! sudo -u discovery-api test -f "$DISCOVERY_SITE_SOURCE/dist/index.html"; then
    sudo -u discovery-api rm -rf "$release_dir" 2>/dev/null || true
    fail "Build do portal web nao gerou dist/index.html"
  fi

  sudo -u discovery-api cp -a "$DISCOVERY_SITE_SOURCE/dist/." "$release_dir/"
  apply_site_release_permissions "$release_dir"
  sudo -u discovery-api ln -s "$release_dir" "${DISCOVERY_SITE_CURRENT}.tmp.$$"
  sudo -u discovery-api mv -Tf "${DISCOVERY_SITE_CURRENT}.tmp.$$" "$DISCOVERY_SITE_CURRENT"

  cleanup_old_releases "$DISCOVERY_SITE_RELEASES"
}

# ── Environment file ───────────────────────────────────────────────────────

# Resolve a duracao maxima de uma sessao remota em minutos, na ordem:
# 1) REMOTE_SESSION_MAX_DURATION_MINUTES explicito;
# 2) REMOTE_SESSION_MAX_DURATION_HOURS (prompt do instalador);
# 3) valor existente no discovery.env (update preserva o que ja foi definido);
# 4) padrao 1 hora.
resolve_remote_session_max_minutes() {
  if [[ -n "${REMOTE_SESSION_MAX_DURATION_MINUTES:-}" ]]; then
    printf '%s' "$REMOTE_SESSION_MAX_DURATION_MINUTES"; return
  fi
  if [[ -n "${REMOTE_SESSION_MAX_DURATION_HOURS:-}" ]]; then
    printf '%s' "$(( REMOTE_SESSION_MAX_DURATION_HOURS * 60 ))"; return
  fi

  local env_file="/etc/discovery-api/discovery.env"
  local existing=""
  if sudo test -f "$env_file" 2>/dev/null; then
    existing="$(sudo awk -F= '/^RemoteDebug__MaxSessionDurationMinutes=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  fi
  if [[ "$existing" =~ ^[0-9]+$ ]] && (( existing > 0 )); then
    printf '%s' "$existing"; return
  fi
  printf '%s' "$(( ${REMOTE_SESSION_MAX_DURATION_HOURS:-1} * 60 ))"
}

# ── Stream de fan-out: lado da API ─────────────────────────────────────────
# O instalador configura o stream via CLI `nats` (NATS_JS_FANOUT_STREAM_*),
# mas a API tambem recria/atualiza o MESMO stream no startup a partir de
# Nats:FanoutStream:* (NatsFanoutStreamOptions). Sem emitir esse lado, o valor
# do discovery.env era ignorado no startup e o bootstrap reaplicava o padrao.
# Por isso o env expõe os dois lados derivados da MESMA fonte.
build_fanout_subject_lines() {
  local subjects="${NATS_JS_FANOUT_STREAM_SUBJECTS:-tenant.*.site.*.agents.command,tenant.*.agents.command}"
  local out="" subject i=0
  IFS=',' read -r -a subject_parts <<< "$subjects"
  for subject in "${subject_parts[@]}"; do
    subject="${subject//[[:space:]]/}"
    [[ -n "$subject" ]] || continue
    out+="Nats__FanoutStream__Subjects__${i}=${subject}"$'\n'
    i=$((i + 1))
  done
  printf '%s' "$out"
}

# ── Web Push (VAPID) ───────────────────────────────────────────────────────
# O par VAPID identifica o servidor perante os provedores de push e NAO pode ser
# regenerado a cada update: trocar as chaves invalida todas as inscricoes de
# navegador existentes. Por isso a resolucao preserva o que ja existe.

# Gera um par VAPID P-256 com openssl (dependencia ja garantida pelo instalador).
# Saida: "<publica> <privada>" em base64url sem padding (formato do VAPID).
# Retorna 1 (sem escrever nada) se o formato nao for o esperado — o chamador
# segue com Web Push inativo em vez de gravar uma chave invalida.
generate_vapid_keys() {
  local tmp_dir key_pem text pub_b64 priv_b64 priv_hex_der priv_hex_text
  tmp_dir="$(mktemp -d)"
  key_pem="$tmp_dir/vapid.pem"

  if ! openssl ecparam -name prime256v1 -genkey -noout -out "$key_pem" >/dev/null 2>&1; then
    rm -rf "$tmp_dir"
    return 1
  fi

  # Publica: ultimos 65 bytes do SubjectPublicKeyInfo = ponto nao comprimido.
  if ! openssl ec -in "$key_pem" -pubout -outform DER > "$tmp_dir/pub.der" 2>/dev/null; then
    rm -rf "$tmp_dir"
    return 1
  fi

  # Privada (SEC1): 5 bytes de cabecalho + 32 bytes do escalar D.
  if ! openssl ec -in "$key_pem" -outform DER > "$tmp_dir/priv.der" 2>/dev/null; then
    rm -rf "$tmp_dir"
    return 1
  fi

  if ! text="$(openssl ec -in "$key_pem" -text -noout 2>/dev/null)"; then
    rm -rf "$tmp_dir"
    return 1
  fi

  pub_b64=""
  priv_b64=""
  priv_hex_der=""
  priv_hex_text=""

  # Cada passo e guardado explicitamente: o contrato "retorna 1 em falha" nao
  # pode depender da supressao de errexit dentro de `if ! f="$(...)"`, que
  # varia conforme o contexto em que a funcao e chamada.
  if ! pub_b64="$(tail -c 65 "$tmp_dir/pub.der" | openssl base64 -A | tr '+/' '-_' | tr -d '=')"; then
    rm -rf "$tmp_dir"
    return 1
  fi

  if ! priv_b64="$(dd if="$tmp_dir/priv.der" bs=1 skip=7 count=32 2>/dev/null | openssl base64 -A | tr '+/' '-_' | tr -d '=')"; then
    rm -rf "$tmp_dir"
    return 1
  fi

  # Confere a extracao por offset contra o texto do openssl: se divergir, o
  # layout do DER mudou e e melhor nao gravar chave nenhuma.
  if ! priv_hex_der="$(dd if="$tmp_dir/priv.der" bs=1 skip=7 count=32 2>/dev/null | od -An -v -tx1 | tr -d ' \n')"; then
    rm -rf "$tmp_dir"
    return 1
  fi

  if ! priv_hex_text="$(printf '%s\n' "$text" | awk '/^priv:/{f=1;next} /^pub:/{f=0} f' | tr -cd '0-9a-fA-F' | tr 'A-F' 'a-f')"; then
    rm -rf "$tmp_dir"
    return 1
  fi

  rm -rf "$tmp_dir"

  if [[ -z "$priv_hex_text" || "$priv_hex_der" != "$priv_hex_text" ]]; then
    warn "Nao foi possivel validar o par VAPID gerado (layout do openssl inesperado)."
    return 1
  fi

  if [[ ${#pub_b64} -ne 87 || ${#priv_b64} -ne 43 ]]; then
    warn "Par VAPID gerado fora do formato base64url esperado."
    return 1
  fi

  printf '%s %s' "$pub_b64" "$priv_b64"
}

# Valida o formato de uma chave VAPID em base64url: a publica tem 87 chars
# (65 bytes) e a privada 43 (32 bytes), apenas [A-Za-z0-9_-].
is_vapid_key() {
  local value="${1:-}"
  local expected="${2:-0}"

  [[ "$expected" =~ ^[0-9]+$ ]] || return 1
  [[ ${#value} -eq $expected ]] || return 1
  [[ "$value" =~ ^[A-Za-z0-9_-]+$ ]]
}

# Resolve o que sera gravado no discovery.env, nesta prioridade:
#   1) ambiente do instalador (--config/export): PUSH_VAPID_PUBLIC_KEY, _PRIVATE_KEY, _SUBJECT;
#   2) valor ja gravado em discovery.env (update PRESERVA);
#   3) par novo (primeira instalacao).
# Le o arquivo ANTES do tee truncar, pelo mesmo motivo do DISCOVERY_APPLY_SYSTEM_UPDATES.
resolve_vapid_push_config() {
  local fallback_domain="${1:-}"
  local env_file="/etc/discovery-api/discovery.env"
  local existing_public="" existing_private="" existing_subject=""

  if sudo test -f "$env_file" 2>/dev/null; then
    existing_public="$(sudo awk -F= '/^Push__VapidPublicKey=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    existing_private="$(sudo awk -F= '/^Push__VapidPrivateKey=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    existing_subject="$(sudo awk -F= '/^Push__VapidSubject=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  fi

  # Base64url nao contem espaco: limpar evita que um CR ou espaco colado
  # (discovery-install.env editado no Windows) corrompa o discovery.env.
  local env_public env_private
  env_public="$(printf '%s' "${PUSH_VAPID_PUBLIC_KEY:-}" | tr -d '[:space:]')"
  env_private="$(printf '%s' "${PUSH_VAPID_PRIVATE_KEY:-}" | tr -d '[:space:]')"
  existing_public="$(printf '%s' "$existing_public" | tr -d '[:space:]')"
  existing_private="$(printf '%s' "$existing_private" | tr -d '[:space:]')"

  PUSH_VAPID_SUBJECT="$(printf '%s' "${PUSH_VAPID_SUBJECT:-$existing_subject}" | tr -d '\r\n')"
  if [[ -z "$PUSH_VAPID_SUBJECT" ]]; then
    [[ -n "$fallback_domain" ]] || fallback_domain="localhost"
    PUSH_VAPID_SUBJECT="mailto:suporte@$fallback_domain"
  fi

  # O par e UMA unidade: juntar metade do ambiente com metade do arquivo
  # geraria uma chave inconsistente — o provedor recusaria o envio e o console
  # apareceria como "Ativo" sem entregar nada.
  local pair_public="" pair_private="" pair_source=""
  if [[ -n "$env_public" || -n "$env_private" ]]; then
    if is_vapid_key "$env_public" 87 && is_vapid_key "$env_private" 43; then
      pair_public="$env_public"
      pair_private="$env_private"
      pair_source="ambiente do instalador"
    elif [[ -n "$env_public" && -n "$env_private" ]]; then
      warn "PUSH_VAPID_PUBLIC_KEY/PRIVATE_KEY fora do formato base64url esperado; override ignorado."
    else
      warn "PUSH_VAPID_PUBLIC_KEY e PUSH_VAPID_PRIVATE_KEY devem ser definidas JUNTAS; override parcial ignorado."
    fi
  fi

  if [[ -z "$pair_public" && -n "$existing_public" && -n "$existing_private" ]]; then
    if is_vapid_key "$existing_public" 87 && is_vapid_key "$existing_private" 43; then
      pair_public="$existing_public"
      pair_private="$existing_private"
      pair_source="discovery.env"
    else
      warn "Par VAPID gravado em discovery.env esta invalido; sera regenerado."
    fi
  fi

  if [[ -n "$pair_public" && -n "$pair_private" ]]; then
    PUSH_VAPID_PUBLIC_KEY="$pair_public"
    PUSH_VAPID_PRIVATE_KEY="$pair_private"
    log "Web Push: par VAPID preservado ($pair_source) — inscricoes de navegador mantidas."
    return 0
  fi

  local generated=""
  if ! generated="$(generate_vapid_keys)"; then
    warn "Web Push ficara inativo: nao foi possivel gerar o par VAPID automaticamente."
    warn "Defina PUSH_VAPID_PUBLIC_KEY/PUSH_VAPID_PRIVATE_KEY no discovery-install.env e rode o update."
    PUSH_VAPID_PUBLIC_KEY=""
    PUSH_VAPID_PRIVATE_KEY=""
    return 0
  fi

  PUSH_VAPID_PUBLIC_KEY="${generated%% *}"
  PUSH_VAPID_PRIVATE_KEY="${generated##* }"
  log "Web Push: novo par VAPID gerado e gravado no discovery.env."
  warn "Guarde copia de /etc/discovery-api/discovery.env: perder o par VAPID obriga os usuarios a reativar as notificacoes."
}

write_environment_file() {
  log "Escrevendo arquivo de ambiente da API"

  local remote_session_max_minutes
  remote_session_max_minutes="$(resolve_remote_session_max_minutes)"

  # Preserva a configuracao TLS existente (provider, credenciais ZeroSSL/Let's Encrypt)
  # para que o deploy nao resete o certificado para self-signed.
  load_existing_tls_defaults

  # C-fix (502 via Cloudflare em 14/10): o UPDATE roda em shell limpo e nao tem
  # ACCESS_MODE/hosts/dominio. Sem reler o que ja esta no discovery.env, estas
  # chaves eram regravadas vazias e o server_name do nginx caia em
  # "localhost 127.0.0.1" -> catch-all return 444 -> Cloudflare 502.
  _existing_env_value() {
    sudo awk -F= -v k="$1" '$1==k{sub("^[^=]*=","");print;exit}' \
      /etc/discovery-api/discovery.env 2>/dev/null || true
  }
  ACCESS_MODE="${ACCESS_MODE:-$(_existing_env_value ACCESS_MODE)}"
  DISCOVERY_FIDO2_SERVER_DOMAIN="${DISCOVERY_FIDO2_SERVER_DOMAIN:-$(_existing_env_value DISCOVERY_FIDO2_SERVER_DOMAIN)}"
  INTERNAL_API_HOST="${INTERNAL_API_HOST:-$(_existing_env_value INTERNAL_API_HOST)}"
  EXTERNAL_API_HOST="${EXTERNAL_API_HOST:-$(_existing_env_value EXTERNAL_API_HOST)}"

  local public_host
  if [[ "$ACCESS_MODE" == "external" ]]; then public_host="$EXTERNAL_API_HOST"
  elif [[ "$ACCESS_MODE" == "hybrid" ]]; then public_host="$EXTERNAL_API_HOST"
  else public_host="$INTERNAL_API_HOST"; fi

  # C-fix: instalacoes antigas nao persistiram os hosts, entao num update o
  # public_host acima ficava vazio e a gravacao apagava
  # AgentPackage__PublicApiServer (quebra o download/update do agent). Recupera
  # do que ja esta no discovery.env.
  if [[ -z "$public_host" ]]; then
    public_host="$(_existing_env_value AgentPackage__PublicApiServer)"
    [[ -z "$public_host" ]] && public_host="$(_existing_env_value Authentication__Fido2__ServerDomain)"
  fi

  local fido2_server_domain; fido2_server_domain="$(resolve_fido2_server_domain)"
  local fido2_server_name="${DISCOVERY_FIDO2_SERVER_NAME:-Discovery RMM}"

  # Nunca persistir "localhost" como DISCOVERY_FIDO2_SERVER_DOMAIN: ele vira valor
  # explicito no proximo update e travaria o server_name no catch-all (444/502).
  local env_fido2_domain="$fido2_server_domain"
  if [[ -z "$env_fido2_domain" || "$env_fido2_domain" == "localhost" ]]; then
    env_fido2_domain="${DISCOVERY_FIDO2_SERVER_DOMAIN:-}"
    [[ "$env_fido2_domain" == "localhost" ]] && env_fido2_domain=""
  fi
  local nats_server_external_host
  nats_server_external_host="$(normalize_host_without_scheme "${NATS_SERVER_HOST_EXTERNAL:-$public_host}")"
  local nats_use_wss_external="${NATS_USE_WSS_EXTERNAL:-false}"
  # URL WSS externa devolvida aos viewers do portal (tela/terminal/arquivos/
  # processos/debug). Vazio = a API deriva de Nats__ServerHostExternal.
  local nats_ws_external_url="${NATS_WEBSOCKET_EXTERNAL_URL:-}"
  if [[ -z "$nats_ws_external_url" && "$nats_use_wss_external" == "true" && -n "$nats_server_external_host" ]]; then
    nats_ws_external_url="wss://${nats_server_external_host}/nats/"
  fi

  local -a web_hosts=("localhost" "127.0.0.1")
  web_hosts+=("$fido2_server_domain")
  if [[ "$ACCESS_MODE" == "internal" || "$ACCESS_MODE" == "hybrid" ]]; then
    web_hosts+=("$(normalize_host_without_scheme "$INTERNAL_API_HOST")")
  fi
  if [[ "$ACCESS_MODE" == "external" || "$ACCESS_MODE" == "hybrid" ]]; then
    web_hosts+=("$(normalize_host_without_scheme "$EXTERNAL_API_HOST")")
  fi

  local -a allowed_origins=()
  local host_entry=""
  for host_entry in "${web_hosts[@]}"; do
    [[ -n "$host_entry" ]] || continue
    local base_origin; base_origin="$(build_https_origin_from_host "$host_entry")"
    [[ -n "$base_origin" ]] || continue
    if [[ ! " ${allowed_origins[*]} " =~ " ${base_origin} " ]]; then
      allowed_origins+=("$base_origin")
    fi
  done

  if [[ -n "${DISCOVERY_ADDITIONAL_ALLOWED_ORIGINS:-}" ]]; then
    local extra_origin=""
    IFS=',' read -r -a _extra_origins <<< "$DISCOVERY_ADDITIONAL_ALLOWED_ORIGINS"
    for extra_origin in "${_extra_origins[@]}"; do
      extra_origin="$(printf '%s' "$extra_origin" | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"
      [[ -n "$extra_origin" ]] || continue
      if [[ ! " ${allowed_origins[*]} " =~ " ${extra_origin} " ]]; then
        allowed_origins+=("$extra_origin")
      fi
    done
  fi

  local cors_lines="" fido2_origin_lines=""
  local idx=0
  for origin in "${allowed_origins[@]}"; do
    cors_lines+="Security__Cors__AllowedOrigins__${idx}=${origin}"$'\n'
    fido2_origin_lines+="Authentication__Fido2__Origins__${idx}=${origin}"$'\n'
    idx=$((idx + 1))
  done

  local callout_subject
  callout_subject="$(printf '%s' "${NATS_AUTH_CALLOUT_SUBJECT:-\$SYS.REQ.USER.AUTH}" | sed -E 's/\\+\$/$/g')"
  local fanout_subject_lines; fanout_subject_lines="$(build_fanout_subject_lines)"
  # O command substitution remove o \n final: sem re-adicionar, o ultimo
  # Subjects__N cola na linha seguinte (Nats__FanoutStream__MaxAge=...),
  # corrompendo o subject e perdendo o MaxAge no discovery.env.
  [[ -n "$fanout_subject_lines" ]] && fanout_subject_lines+=$'\n'

  # Preserva o update do SO. Ele nao vem do ambiente do instalador (o
  # discovery.env nao e carregado), entao precisa ser lido do arquivo ANTES do
  # tee truncar — senao um install completo apagaria a configuracao.
  # Default: 1 para NOVAS instalacoes (vale ja nesta instalacao e nos updates
  # seguintes); instalacao existente PRESERVA o valor gravado, inclusive 0.
  local apply_system_updates_value
  apply_system_updates_value="$(resolve_apply_system_updates_value)"

  # Web Push: resolve/preserva o par VAPID ANTES do tee truncar o arquivo —
  # sem isso um update perderia as chaves e todas as inscricoes de navegador
  # deixariam de valer (o provedor passaria a responder 401/403).
  resolve_vapid_push_config "${fido2_server_domain:-}"

  # Cloudflare Turnstile: preserva configuracao existente e resolve hostnames permitidos.
  load_existing_turnstile_defaults
  normalize_turnstile_settings
  local turnstile_hostname_lines; turnstile_hostname_lines="$(build_turnstile_allowed_hostnames_lines)"
  [[ -n "$turnstile_hostname_lines" ]] && turnstile_hostname_lines+=$'\n'

  # Backup do env anterior ANTES de sobrescrever: o arquivo agora guarda o par
  # VAPID, entao "backup de tudo junto" precisa incluir as chaves. A retencao no
  # fim da funcao mantem apenas os DISCOVERY_KEEP_ENV_BACKUPS mais recentes.
  if sudo test -f /etc/discovery-api/discovery.env; then
    sudo cp -f /etc/discovery-api/discovery.env "/etc/discovery-api/discovery.env.bak-$(date +%Y%m%d%H%M%S)" 2>/dev/null || true
  fi

  # Chave de assinatura JWT do RemoteAccess. Precisa ser resolvida ANTES do tee:
  # o heredoc expande a variavel e, sem default, ${REMOTE_ACCESS_NATS_JWT_SIGNING_KEY}
  # abortava a instalacao com "unbound variable" (set -u). Preserva a chave ja
  # gravada no discovery.env (regerar invalidaria sessoes de acesso remoto em
  # andamento) e so gera uma nova quando nao existe nenhuma.
  local remote_access_nats_jwt_signing_key="${REMOTE_ACCESS_NATS_JWT_SIGNING_KEY:-}"
  if [[ -z "$remote_access_nats_jwt_signing_key" ]] \
     && sudo test -f /etc/discovery-api/discovery.env; then
    remote_access_nats_jwt_signing_key="$(sudo awk -F= '/^RemoteAccess__Nats__JwtSigningKey=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
  fi
  if [[ -z "$remote_access_nats_jwt_signing_key" ]]; then
    remote_access_nats_jwt_signing_key="$(generate_random_password 64)"
    log "RemoteAccess: chave JWT de sessao gerada e gravada no discovery.env."
  fi

  # Chave publica do servidor NATS (Server NKey 'N...') para ancorar a confianca
  # do Auth Callout. Tenta: (1) env explicita, (2) /varz do broker local, (3) valor
  # previamente gravado no discovery.env.
  local nats_server_public_key="${NATS_SERVER_PUBLIC_KEY:-}"
  if [[ -z "$nats_server_public_key" ]]; then
    nats_server_public_key="$(curl -fsS --max-time 2 http://127.0.0.1:8222/varz 2>/dev/null \
      | sed -n 's/.*"server_id"[[:space:]]*:[[:space:]]*"\([N][A-Z2-7]\{55\}\)".*/\1/p' | head -n 1 || true)"
  fi
  if [[ -z "$nats_server_public_key" ]] && sudo test -f /etc/discovery-api/discovery.env; then
    nats_server_public_key="$(sudo awk -F= '/^Nats__ServerPublicKey=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
  fi

  local old_umask; old_umask="$(umask)"
  umask 077
  local tmp_env_file; tmp_env_file="$(mktemp)"
  umask "$old_umask"
  trap 'rm -f "${tmp_env_file:-}" 2>/dev/null || true' RETURN

  cat > "$tmp_env_file" <<EOF
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_URLS=http://127.0.0.1:8080
# TLS termina no Nginx/Cloudflare; evita warning "Failed to determine the https port".
Security__Https__Enforce=$( [[ "${SECURITY_HTTPS_ENFORCE:-0}" == "1" ]] && echo true || echo false )
# ── Operacional (o publish remove o appsettings*.json da release) ──────────
# Sem HostOptions o default e StopHost: excecao nao tratada em BackgroundService
# derruba a API. Sem Logging__LogLevel__Microsoft=Warning o EF registra todo SQL
# em Information e o journal fica inutilizavel.
# (Nomes de categoria com ponto nao entram aqui: systemd EnvironmentFile so
#  aceita nomes validos; "Microsoft" cobre Microsoft.* por prefixo.)
HostOptions__BackgroundServiceExceptionBehavior=Ignore
Logging__LogLevel__Default=Information
Logging__LogLevel__Microsoft=Warning
Logging__LogLevel__FluentMigrator=Warning
OPENAPI__ENABLED=$( [[ "${OPENAPI_ENABLED:-0}" == "1" ]] && echo true || echo false )
OpenApi__Scalar__Enabled=$( [[ "${OPENAPI_SCALAR_ENABLED:-${OPENAPI_ENABLED:-0}}" == "1" ]] && echo true || echo false )
# ── Web Push (notificacoes do navegador) ───────────────────────────────────
# O par VAPID e gerado na primeira instalacao e PRESERVADO nos updates: trocar
# as chaves invalida todas as inscricoes de navegador existentes. Para usar um
# par proprio, defina PUSH_VAPID_PUBLIC_KEY / PUSH_VAPID_PRIVATE_KEY (e
# opcionalmente PUSH_VAPID_SUBJECT) no discovery-install.env ou no ambiente.
Push__Enabled=$( [[ "${PUSH_ENABLED:-1}" == "1" ]] && echo true || echo false )
Push__VapidPublicKey=${PUSH_VAPID_PUBLIC_KEY:-}
Push__VapidPrivateKey=${PUSH_VAPID_PRIVATE_KEY:-}
Push__VapidSubject=${PUSH_VAPID_SUBJECT:-}
ConnectionStrings__DefaultConnection=Host=127.0.0.1;Port=5432;Database=${POSTGRES_DB};Username=${POSTGRES_USER};Password=${POSTGRES_PASSWORD}
# Credenciais ficam em Nats__AuthUser/Nats__AuthPassword (abaixo) — nunca na URL:
# caracteres especiais da senha quebrariam o parser de URI.
Nats__Url=nats://127.0.0.1:4222
Nats__AuthUser=${NATS_AUTH_USER:-}
Nats__AuthPassword=${NATS_AUTH_PASSWORD:-}
Nats__AccountSeed=${NATS_ACCOUNT_SEED:-}
Nats__XKeySeed=${NATS_XKEY_SEED:-}
Nats__AccountPublicKey=${NATS_ACCOUNT_PUBLIC_KEY:-}
Nats__XKeyPublicKey=${NATS_XKEY_PUBLIC_KEY:-}
Nats__ServerPublicKey=${nats_server_public_key:-}
Nats__AuthCallout__Enabled=$( [[ "${NATS_AUTH_CALLOUT_ENABLED:-0}" == "1" ]] && echo true || echo false )
Nats__AuthCallout__Subject=${callout_subject}
Nats__ServerHostExternal=${nats_server_external_host}
Nats__ServerHostInternal=${NATS_SERVER_HOST_INTERNAL:-127.0.0.1}
Nats__UseWssExternal=${nats_use_wss_external}
# Vazio = a API deriva wss://<host externo>/nats/ (NatsWebSocketUrlNormalizer).
Nats__WebSocketExternalUrl=${nats_ws_external_url}
NATS_JS_ENABLED=${NATS_JS_ENABLED:-1}
NATS_JS_STORE_DIR=${NATS_JS_STORE_DIR:-${DISCOVERY_OPS_DIR:-/opt/discovery-ops}/nats/jetstream}
NATS_JS_MAX_MEMORY_STORE=${NATS_JS_MAX_MEMORY_STORE:-64M}
NATS_JS_MAX_FILE_STORE=${NATS_JS_MAX_FILE_STORE:-1024M}
NATS_JS_FANOUT_STREAM_ENABLED=${NATS_JS_FANOUT_STREAM_ENABLED:-1}
NATS_JS_FANOUT_STREAM_NAME=${NATS_JS_FANOUT_STREAM_NAME:-DISCOVERY_FANOUT_COMMANDS}
NATS_JS_FANOUT_STREAM_SUBJECTS=${NATS_JS_FANOUT_STREAM_SUBJECTS:-tenant.*.site.*.agents.command,tenant.*.agents.command}
NATS_JS_FANOUT_STREAM_MAX_AGE=${NATS_JS_FANOUT_STREAM_MAX_AGE:-24h}
NATS_JS_FANOUT_STREAM_MAX_BYTES=${NATS_JS_FANOUT_STREAM_MAX_BYTES:-33554432}
NATS_JS_FANOUT_STREAM_DUPE_WINDOW=${NATS_JS_FANOUT_STREAM_DUPE_WINDOW:-2m}
# Lado da API: a API atualiza o stream de fan-out no startup.
Nats__FanoutStream__Enabled=$( [[ "${NATS_JS_FANOUT_STREAM_ENABLED:-1}" == "1" || "${NATS_JS_FANOUT_STREAM_ENABLED:-1}" == "true" ]] && echo true || echo false )
Nats__FanoutStream__Name=${NATS_JS_FANOUT_STREAM_NAME:-DISCOVERY_FANOUT_COMMANDS}
${fanout_subject_lines}Nats__FanoutStream__MaxAge=${NATS_JS_FANOUT_STREAM_MAX_AGE:-24h}
Nats__FanoutStream__MaxBytes=${NATS_JS_FANOUT_STREAM_MAX_BYTES:-33554432}
Nats__FanoutStream__DuplicateWindow=${NATS_JS_FANOUT_STREAM_DUPE_WINDOW:-2m}
# ── Gate mTLS no HTTP do agent (OPT-IN; default DESLIGADO) ─────────────────
# O mTLS de agentes e ENTRE AGENTES (P2P/libp2p), nao no HTTP: atras do
# Cloudflare (proxy laranja) a borda termina o TLS e o certificado cliente nunca
# chega a origem — exigir mTLS aqui deixou TODOS os agentes em 401
# MTLS_CERT_REQUIRED (incidente 27/11/2026). Ligue (AGENT_MTLS_STRICT=1) apenas
# com um caminho DIRETO ate a origem E as diretivas de certificado cliente no
# nginx (ver write_site_proxy_config). Esta chave e reescrita a cada update:
# por isso precisa ser emitida aqui, e nao adicionada a mao no discovery.env.
AgentMtls__StrictMode=$( [[ "${AGENT_MTLS_STRICT:-0}" == "1" || "${AGENT_MTLS_STRICT:-0}" == "true" ]] && echo true || echo false )
AgentMtls__P2pMode=${AGENT_P2P_MTLS_MODE:-compat}
AgentPackage__PublicApiScheme=https
AgentPackage__PublicApiServer=${public_host}
AgentPackage__Profiles__linux__DiscoveryProjectPath=${DISCOVERY_AGENT_SRC}
AgentPackage__Profiles__linux__BinaryPath=${DISCOVERY_AGENT_SRC}/src/build/bin/discovery-agent.exe
AgentPackage__Profiles__linux__ServiceBinaryPath=${DISCOVERY_AGENT_SRC}/src/build/bin/discovery-service.exe
AgentPackage__Profiles__linux__OutputName=discovery-agent.exe
Authentication__Jwt__Issuer=discovery
Authentication__Jwt__Audience=discovery
Authentication__Jwt__PrivateKeyPath=/etc/discovery-api/certs/jwt-private.pem
Authentication__Jwt__PublicKeyPath=/etc/discovery-api/certs/jwt-public.pem
Authentication__Jwt__AccessTokenExpirationMinutes=${AUTHENTICATION_JWT_ACCESS_TOKEN_EXPIRATION_MINUTES:-60}
Authentication__Jwt__RefreshTokenExpirationDays=7
Authentication__Fido2__ServerDomain=${fido2_server_domain}
Authentication__Fido2__ServerName=${fido2_server_name}
${cors_lines}${fido2_origin_lines}DISCOVERY_ADDITIONAL_ALLOWED_ORIGINS=${DISCOVERY_ADDITIONAL_ALLOWED_ORIGINS:-}
# Paths/URLs do SELF-UPDATE aposentado NAO entram mais aqui: o instalador
# recalcula tudo internamente (install_discovery_server.sh / modes.sh) e nunca
# le esses valores de volta. Emiti-los so inchava o discovery.env. Mantidos
# apenas os que o instalador realmente relê do arquivo.
DISCOVERY_API_BASE=${DISCOVERY_API_BASE}
DISCOVERY_API_CURRENT=${DISCOVERY_API_CURRENT}
DISCOVERY_AGENT_GIT_REPO=${DISCOVERY_AGENT_GIT_REPO:-}
DISCOVERY_GIT_BRANCH=${DISCOVERY_GIT_BRANCH}
DISCOVERY_BOOTSTRAP_ADMIN_LOGIN=${DISCOVERY_BOOTSTRAP_ADMIN_LOGIN:-}
DISCOVERY_CLEAN_BUILD=${DISCOVERY_CLEAN_BUILD:-1}
# CGO_ENABLED do build do agente (menu do servidor): 1=ligado (default), 0=desligado.
DISCOVERY_AGENT_CGO_ENABLED=${DISCOVERY_AGENT_CGO_ENABLED:-1}
# Update do SO (lido tambem por apply_system_updates em install.sh).
# Padrao "1" nas novas instalacoes; instalacoes existentes preservam o valor.
DISCOVERY_APPLY_SYSTEM_UPDATES=${apply_system_updates_value}
# Relidas pelo instalador no UPDATE: write_site_proxy_config monta o server_name
# do nginx a partir delas. Persistir evita repetir o incidente do catch-all 444
# (dominio real nao casava e a Cloudflare devolvia 502).
ACCESS_MODE=${ACCESS_MODE:-internal}
DISCOVERY_FIDO2_SERVER_DOMAIN=${env_fido2_domain}
INTERNAL_API_HOST=${INTERNAL_API_HOST:-}
EXTERNAL_API_HOST=${EXTERNAL_API_HOST:-}
DISCOVERY_SITE_API_URL=${DISCOVERY_SITE_API_URL}
DISCOVERY_SITE_REALTIME_PROVIDER=${DISCOVERY_SITE_REALTIME_PROVIDER}
DISCOVERY_SITE_NATS_ENABLED=${DISCOVERY_SITE_NATS_ENABLED}
DISCOVERY_SITE_NATS_URL=${DISCOVERY_SITE_NATS_URL}
DISCOVERY_SITE_NATS_AUTH_MODE=${DISCOVERY_SITE_NATS_AUTH_MODE:-jwt_credentials}
DISCOVERY_SITE_AGENT_OFFLINE_FALLBACK_MS=${DISCOVERY_SITE_AGENT_OFFLINE_FALLBACK_MS:-60000}
NATS_WS_PORT=${NATS_WS_PORT:-8081}
NATS_WS_HOST=${NATS_WS_HOST:-127.0.0.1}
NATS_WS_TLS_ENABLED=${NATS_WS_TLS_ENABLED:-false}
TLS_CERT_PROVIDER=${TLS_CERT_PROVIDER:-self-signed}
ZEROSSL_CERT_DOMAIN=${ZEROSSL_CERT_DOMAIN:-}
ZEROSSL_CERT_ALT_DOMAINS=${ZEROSSL_CERT_ALT_DOMAINS:-}
ZEROSSL_ACME_EMAIL=${ZEROSSL_ACME_EMAIL:-}
ZEROSSL_ACME_EAB_KID=${ZEROSSL_ACME_EAB_KID:-}
ZEROSSL_ACME_EAB_HMAC_KEY=${ZEROSSL_ACME_EAB_HMAC_KEY:-}
ZEROSSL_DNS_RESOLVERS=${ZEROSSL_DNS_RESOLVERS:-1.1.1.1,8.8.8.8}
ZEROSSL_DNS_PROPAGATION_TIMEOUT_SECONDS=${ZEROSSL_DNS_PROPAGATION_TIMEOUT_SECONDS:-600}
ZEROSSL_DNS_POLL_INTERVAL_SECONDS=${ZEROSSL_DNS_POLL_INTERVAL_SECONDS:-15}
ZEROSSL_RENEW_DAYS_BEFORE_EXPIRY=${ZEROSSL_RENEW_DAYS_BEFORE_EXPIRY:-30}
ZEROSSL_AUTO_RENEW_ENABLED=${ZEROSSL_AUTO_RENEW_ENABLED:-1}
ZEROSSL_DNS_AUTOMATION_HOOK=${ZEROSSL_DNS_AUTOMATION_HOOK:-}
LETSENCRYPT_CERT_DOMAIN=${LETSENCRYPT_CERT_DOMAIN:-}
LETSENCRYPT_CERT_ALT_DOMAINS=${LETSENCRYPT_CERT_ALT_DOMAINS:-}
LETSENCRYPT_ACME_EMAIL=${LETSENCRYPT_ACME_EMAIL:-}
LETSENCRYPT_DNS_RESOLVERS=${LETSENCRYPT_DNS_RESOLVERS:-1.1.1.1,8.8.8.8}
LETSENCRYPT_DNS_PROPAGATION_TIMEOUT_SECONDS=${LETSENCRYPT_DNS_PROPAGATION_TIMEOUT_SECONDS:-600}
LETSENCRYPT_DNS_POLL_INTERVAL_SECONDS=${LETSENCRYPT_DNS_POLL_INTERVAL_SECONDS:-15}
LETSENCRYPT_RENEW_DAYS_BEFORE_EXPIRY=${LETSENCRYPT_RENEW_DAYS_BEFORE_EXPIRY:-30}
LETSENCRYPT_AUTO_RENEW_ENABLED=${LETSENCRYPT_AUTO_RENEW_ENABLED:-1}
LETSENCRYPT_DNS_AUTOMATION_HOOK=${LETSENCRYPT_DNS_AUTOMATION_HOOK:-}
# ── Acesso Remoto Nativo (RemoteAccess) ────────────────────────────────────
RemoteAccess__Enabled=$( [[ "${REMOTE_ACCESS_ENABLED:-1}" == "1" ]] && echo true || echo false )
RemoteAccess__DefaultTtlMinutes=${REMOTE_ACCESS_DEFAULT_TTL_MINUTES:-30}
RemoteAccess__MaxSessionDurationMinutes=${REMOTE_ACCESS_MAX_SESSION_DURATION_MINUTES:-$remote_session_max_minutes}
RemoteAccess__MaxConcurrentSessionsPerAgent=${REMOTE_ACCESS_MAX_CONCURRENT_SESSIONS_PER_AGENT:-1}
RemoteAccess__MaxConcurrentSessionsPerUser=${REMOTE_ACCESS_MAX_CONCURRENT_SESSIONS_PER_USER:-5}
RemoteAccess__Nats__JwtSigningKey=${remote_access_nats_jwt_signing_key}
RemoteAccess__Nats__FrameSubjectPrefix=${REMOTE_ACCESS_NATS_FRAME_SUBJECT_PREFIX:-remote.session}
RemoteAccess__Nats__MaxPayloadBytes=${REMOTE_ACCESS_NATS_MAX_PAYLOAD_BYTES:-2097152}
RemoteAccess__Nats__ExpirationCheckIntervalSeconds=${REMOTE_ACCESS_NATS_EXPIRATION_CHECK_INTERVAL_SECONDS:-15}
RemoteAccess__WebRtc__Enabled=${REMOTE_ACCESS_WEBRTC_ENABLED:-true}
RemoteAccess__WebRtc__StunUrls__0=${REMOTE_ACCESS_WEBRTC_STUN_URLS_0:-stun:stun.l.google.com:19302}
RemoteAccess__WebRtc__TurnCredentialTtlMinutes=${REMOTE_ACCESS_WEBRTC_TURN_CREDENTIAL_TTL_MINUTES:-60}
RemoteAccess__WebRtc__IceTimeoutSeconds=${REMOTE_ACCESS_WEBRTC_ICE_TIMEOUT_SECONDS:-5}
RemoteAccess__Quality__DefaultProfile=${REMOTE_ACCESS_QUALITY_DEFAULT_PROFILE:-high}
RemoteAccess__Quality__AdaptiveEnabled=${REMOTE_ACCESS_QUALITY_ADAPTIVE_ENABLED:-true}
RemoteAccess__Quality__MinFps=${REMOTE_ACCESS_QUALITY_MIN_FPS:-5}
RemoteAccess__Quality__MaxFps=${REMOTE_ACCESS_QUALITY_MAX_FPS:-30}
RemoteAccess__Quality__DefaultCodec=${REMOTE_ACCESS_QUALITY_DEFAULT_CODEC:-auto}
RemoteAccess__Recording__Enabled=${REMOTE_ACCESS_RECORDING_ENABLED:-true}
RemoteAccess__Recording__DefaultOn=${REMOTE_ACCESS_RECORDING_DEFAULT_ON:-false}
RemoteAccess__Recording__StorageProvider=${REMOTE_ACCESS_RECORDING_STORAGE_PROVIDER:-Local}
RemoteAccess__Recording__Local__BasePath=${REMOTE_ACCESS_RECORDING_LOCAL_BASE_PATH:-/var/discovery/recordings}
RemoteAccess__Recording__Local__MaxDiskUsageGb=${REMOTE_ACCESS_RECORDING_LOCAL_MAX_DISK_USAGE_GB:-50}
# ── Debug Remoto (canal de controle unico + renovacao continua) ────────────
# O teto vem de REMOTE_SESSION_MAX_DURATION_HOURS (prompt do instalador).
RemoteDebug__DefaultTtlMinutes=${REMOTE_DEBUG_DEFAULT_TTL_MINUTES:-20}
RemoteDebug__MinTtlMinutes=${REMOTE_DEBUG_MIN_TTL_MINUTES:-2}
RemoteDebug__MaxTtlMinutes=${REMOTE_DEBUG_MAX_TTL_MINUTES:-120}
RemoteDebug__MaxSessionDurationMinutes=$remote_session_max_minutes
RemoteDebug__PingIntervalSeconds=${REMOTE_DEBUG_PING_INTERVAL_SECONDS:-5}
RemoteDebug__MissedPingsBeforeClose=${REMOTE_DEBUG_MISSED_PINGS_BEFORE_CLOSE:-3}
RemoteDebug__InitialGraceSeconds=${REMOTE_DEBUG_INITIAL_GRACE_SECONDS:-60}
RemoteDebug__KeepAliveSeconds=${REMOTE_DEBUG_KEEP_ALIVE_SECONDS:-60}
RemoteDebug__KeepAliveTimeoutSeconds=${REMOTE_DEBUG_KEEP_ALIVE_TIMEOUT_SECONDS:-300}
# >>> DISCOVERY_OBJECT_STORAGE_BEGIN
# ── Object storage (anexos/prints) ────────────────────────────────────────
# DISCOVERY_OBJECT_STORAGE_MODE: rustfs (instalado nesta maquina), external
# (S3-compativel externo) ou skip. O endpoint guardado no banco e apenas
# host[:porta]; o caminho do bucket e publicado pelo nginx no mesmo host.
DISCOVERY_OBJECT_STORAGE_MODE=${DISCOVERY_OBJECT_STORAGE_MODE:-skip}
DISCOVERY_OBJECT_STORAGE_BUCKET=${DISCOVERY_OBJECT_STORAGE_BUCKET:-discovery-files}
DISCOVERY_OBJECT_STORAGE_ENDPOINT=${DISCOVERY_OBJECT_STORAGE_ENDPOINT:-}
DISCOVERY_OBJECT_STORAGE_REGION=${DISCOVERY_OBJECT_STORAGE_REGION:-us-east-1}
DISCOVERY_OBJECT_STORAGE_ACCESS_KEY=${DISCOVERY_OBJECT_STORAGE_ACCESS_KEY:-}
DISCOVERY_OBJECT_STORAGE_SECRET_KEY=${DISCOVERY_OBJECT_STORAGE_SECRET_KEY:-}
DISCOVERY_OBJECT_STORAGE_USE_PATH_STYLE=${DISCOVERY_OBJECT_STORAGE_USE_PATH_STYLE:-true}
DISCOVERY_OBJECT_STORAGE_SSL_VERIFY=${DISCOVERY_OBJECT_STORAGE_SSL_VERIFY:-true}
DISCOVERY_OBJECT_STORAGE_URL_TTL_HOURS=${DISCOVERY_OBJECT_STORAGE_URL_TTL_HOURS:-24}
DISCOVERY_OBJECT_STORAGE_PORT=${DISCOVERY_OBJECT_STORAGE_PORT:-9000}
DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED=${DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED:-y}
DISCOVERY_OBJECT_STORAGE_MAX_UPLOAD=${DISCOVERY_OBJECT_STORAGE_MAX_UPLOAD:-64m}
RUSTFS_VERSION=${RUSTFS_VERSION:-1.0.1}
RUSTFS_ADDRESS=${RUSTFS_ADDRESS:-127.0.0.1:9000}
RUSTFS_DATA_DIR=${RUSTFS_DATA_DIR:-/opt/rustfs/data}
# Modo interno (RustFS do servidor): o CLI --set-object-storage grava o flag no
# banco e a API usa os ObjectStorage__* abaixo. No modo interno o SERVIDOR opera
# por loopback e as URLs pre-assinadas sao assinadas com o endpoint publico (o
# host que o agent/navegador alcanca).
DISCOVERY_OBJECT_STORAGE_INTERNAL=$( [[ "${DISCOVERY_OBJECT_STORAGE_MODE:-skip}" == "rustfs" ]] && echo true || echo false )
ObjectStorage__Mode=$( [[ "${DISCOVERY_OBJECT_STORAGE_MODE:-skip}" == "rustfs" ]] && echo internal || echo database )
ObjectStorage__InternalEndpoint=http://127.0.0.1:${DISCOVERY_OBJECT_STORAGE_PORT:-9000}
ObjectStorage__PublicEndpoint=${DISCOVERY_OBJECT_STORAGE_ENDPOINT:-}
ObjectStorage__Bucket=${DISCOVERY_OBJECT_STORAGE_BUCKET:-discovery-files}
ObjectStorage__Region=${DISCOVERY_OBJECT_STORAGE_REGION:-us-east-1}
ObjectStorage__AccessKey=${DISCOVERY_OBJECT_STORAGE_ACCESS_KEY:-}
ObjectStorage__SecretKey=${DISCOVERY_OBJECT_STORAGE_SECRET_KEY:-}
ObjectStorage__UsePathStyle=${DISCOVERY_OBJECT_STORAGE_USE_PATH_STYLE:-true}
ObjectStorage__SslVerify=${DISCOVERY_OBJECT_STORAGE_SSL_VERIFY:-true}
ObjectStorage__UrlTtlHours=${DISCOVERY_OBJECT_STORAGE_URL_TTL_HOURS:-24}
# <<< DISCOVERY_OBJECT_STORAGE_END
# ── Cloudflare Turnstile (CAPTCHA no login) ────────────────────────────────
TURNSTILE_ENABLED=${TURNSTILE_ENABLED:-0}
TURNSTILE_SITE_KEY=${TURNSTILE_SITE_KEY:-}
TURNSTILE_SECRET_KEY=${TURNSTILE_SECRET_KEY:-}
TURNSTILE_ALLOWED_HOSTNAMES=${TURNSTILE_ALLOWED_HOSTNAMES:-}
Security__Turnstile__Enabled=$( [[ "${TURNSTILE_ENABLED:-0}" == "1" ]] && echo true || echo false )
Security__Turnstile__SiteKey=${TURNSTILE_SITE_KEY:-}
Security__Turnstile__SecretKey=${TURNSTILE_SECRET_KEY:-}
${turnstile_hostname_lines}Security__Turnstile__ExpectedAction=login
EOF

  [[ -s "$tmp_env_file" ]] || fail "Arquivo discovery.env gerado vazio."
  sudo install -m 640 -o root -g discovery-api "$tmp_env_file" /etc/discovery-api/discovery.env
  rm -f "$tmp_env_file"

  # Retencao: nao deixar .bak do env acumulando indefinidamente.
  prune_backups "${DISCOVERY_KEEP_ENV_BACKUPS:-2}" /etc/discovery-api/discovery.env.bak*
}

# ── Self-update automation (REMOVED) ──────────────────────────────────────
#
# O self-update AUTOMATICO foi removido por decisao de produto: atualizacoes do
# servidor devem ser sempre MANUAIS, executadas pelo administrador via
# `install_discovery_server.sh --mode update` (opcao 3 do bootstrap/menu).
# Esta funcao apenas limpa qualquer automatizacao remanescente de instalacoes
# antigas (timer/service systemd + script standalone em /opt/discovery-ops).
remove_selfupdate_automation() {
  local removed=0

  if sudo systemctl list-unit-files --no-legend discovery-selfupdate.timer 2>/dev/null | grep -q .; then
    log "Removendo timer de self-update automatico (update passa a ser sempre manual)..."
    sudo systemctl disable --now discovery-selfupdate.timer >/dev/null 2>&1 || true
    sudo rm -f /etc/systemd/system/discovery-selfupdate.timer
    removed=1
  fi
  if sudo systemctl list-unit-files --no-legend discovery-selfupdate.service 2>/dev/null | grep -q .; then
    sudo systemctl stop discovery-selfupdate.service >/dev/null 2>&1 || true
    sudo rm -f /etc/systemd/system/discovery-selfupdate.service
    removed=1
  fi
  if [[ "$removed" -eq 1 ]]; then
    sudo systemctl daemon-reload
    log "Automacao de self-update removida com sucesso."
  fi

  # Remove o script standalone (somente executavel pelo fluxo automatico antigo).
  sudo rm -f "${DISCOVERY_OPS_DIR:-/opt/discovery-ops}/selfupdate-discovery-api.sh" 2>/dev/null || true
}

# ── Systemd service ────────────────────────────────────────────────────────

write_systemd_service() {
  log "Criando/verificando servico systemd discovery-api"
  local service_file="/etc/systemd/system/discovery-api.service"
  local tmp_service; tmp_service="$(mktemp)"
  local dotnet_root_line=""
  local dotnet_bin_path=""
  if command -v dotnet >/dev/null 2>&1; then
    dotnet_bin_path="$(readlink -f "$(command -v dotnet)" 2>/dev/null || true)"
    if [[ -n "$dotnet_bin_path" ]]; then
      dotnet_root_line="Environment=DOTNET_ROOT=$(dirname "$dotnet_bin_path")"$'\n'
    fi
  fi

  local host_cpus mem_total_mb swap_total_mb
  host_cpus="$(nproc 2>/dev/null || echo 2)"
  mem_total_mb="$(awk '/^MemTotal:/ {printf "%d", $2/1024}' /proc/meminfo 2>/dev/null || echo 4096)"
  swap_total_mb="$(awk '/^SwapTotal:/ {printf "%d", $2/1024}' /proc/meminfo 2>/dev/null || echo 0)"

  local default_cpu_quota="400%"
  if [[ "$host_cpus" -le 4 ]]; then
    default_cpu_quota="$((host_cpus * 90))%"
  fi

  local default_mem_max_mb=$(( (mem_total_mb * 65) / 100 ))
  if [[ "$default_mem_max_mb" -lt 2000 ]]; then
    default_mem_max_mb=2000
  elif [[ "$default_mem_max_mb" -gt 6000 ]]; then
    default_mem_max_mb=6000
  fi

  local cpu_quota="${DISCOVERY_BUILD_CPU_QUOTA:-$default_cpu_quota}"
  local cpu_weight="${DISCOVERY_BUILD_CPU_WEIGHT:-20}"
  local io_weight="${DISCOVERY_BUILD_IO_WEIGHT:-50}"
  local mem_max="${DISCOVERY_BUILD_MEMORY_MAX:-${default_mem_max_mb}M}"
  local mem_high=""
  if [[ -n "${DISCOVERY_BUILD_MEMORY_HIGH+x}" ]]; then
    mem_high="$DISCOVERY_BUILD_MEMORY_HIGH"
  elif [[ "$swap_total_mb" -ge 512 ]]; then
    local default_mem_high_mb=$(( (default_mem_max_mb * 80) / 100 ))
    mem_high="${default_mem_high_mb}M"
  fi

  local mem_high_line=""
  if [[ -n "$mem_high" ]]; then
    mem_high_line="MemoryHigh=${mem_high}"$'\n'
  fi

  cat > "$tmp_service" <<EOF
[Unit]
Description=Discovery API
After=network-online.target postgresql.service nats-server.service
Wants=network-online.target

[Service]
Type=simple
User=discovery-api
Group=discovery-api
WorkingDirectory=${DISCOVERY_API_CURRENT}
EnvironmentFile=/etc/discovery-api/discovery.env
# HOME gravavel + PATH com GOBIN (/usr/local/bin) para que o processo de build
# do agent (Wails v3) encontre o binario wails3 e grave o cache do Go.
# /var/lib/discovery-api/go/bin cobre o caso do build auto-instalar o wails3
# no GOPATH do usuario de servico (fallback quando o /usr/local/bin nao existe).
Environment=HOME=/var/lib/discovery-api
${dotnet_root_line}Environment=PATH=/usr/local/bin:/usr/local/go/bin:/var/lib/discovery-api/go/bin:/usr/bin:/bin:/usr/sbin:/sbin
ExecStart=${DISCOVERY_API_CURRENT}/Discovery.Api
Restart=always
RestartSec=5
NoNewPrivileges=true
PrivateTmp=true
LimitNOFILE=65536
# --- Contencao de recursos (C5) -------------------------------------------
# O build do agent (Go/CGO/MinGW + NSIS) e o sync do winget-pkgs (git) rodam
# DENTRO deste servico. Sem teto, saturam CPU/RAM.
# - MemoryHigh exige swap no host: sem swap, memoria anonima nao pode ser
#   despejada e o cgroup entra em livelock de reclaim de page cache/executaveis.
# - OOMPolicy=continue permite que o kernel mate um processo filho (ex.: git,
#   go build) em caso de OOM sem derrubar a API inteira.
# Ajustaveis por variavel de ambiente; vazio desativa a diretiva.
CPUQuota=${cpu_quota}
CPUWeight=${cpu_weight}
IOWeight=${io_weight}
${mem_high_line}MemoryMax=${mem_max}
OOMPolicy=continue

[Install]
WantedBy=multi-user.target
EOF

  local needs_restart=0
  if sudo test -f "$service_file"; then
    if ! sudo diff -q "$tmp_service" "$service_file" >/dev/null 2>&1; then
      log "Arquivo de servico discovery-api alterado; atualizando."
      sudo install -m 644 -o root -g root "$tmp_service" "$service_file"
      sudo systemctl daemon-reload
      needs_restart=1
    else
      log "Arquivo de servico discovery-api inalterado; mantendo atual."
    fi
  else
    sudo install -m 644 -o root -g root "$tmp_service" "$service_file"
    sudo systemctl daemon-reload
    needs_restart=1
  fi
  rm -f "$tmp_service"

  sudo systemctl enable discovery-api
  if [[ "$needs_restart" -eq 1 ]] || ! sudo systemctl is-active --quiet discovery-api 2>/dev/null; then
    sudo systemctl restart discovery-api
  else
    log "Servico discovery-api ja ativo e unit inalterado; pulando restart."
  fi

  write_health_monitor_units
  write_runtime_guard_units
}

# Monitor periodico do /health (somente log, sem notificacao externa).
#
# Motivo: em 2026-10-31 o /health ficou 503 por horas (schema divergente) e
# ninguem percebeu — o update so falhou quando alguem o executou. Um timer de
# 2 min deixa o estado no journal sem depender de dashboards.
write_health_monitor_units() {
  local check_path="/usr/local/bin/discovery-health-check"
  local service_file="/etc/systemd/system/discovery-health-check.service"
  local timer_file="/etc/systemd/system/discovery-health-check.timer"

  log "Criando/verificando monitor de /health (systemd timer)"

  local tmp_check; tmp_check="$(mktemp)"
  cat > "$tmp_check" <<'EOF'
#!/usr/bin/env bash
# Verifica o /health da API e registra o resultado no journal.
# Sem notificacao externa de proposito: o objetivo e ter historico do estado.
set -uo pipefail

url="${DISCOVERY_HEALTH_URL:-http://127.0.0.1:8080/health}"
body="$(curl -fsS --max-time 5 "$url" 2>/dev/null)"
status=$?

cg_dir="/sys/fs/cgroup/system.slice/discovery-api.service"
if [[ -r "$cg_dir/memory.pressure" ]]; then
  full_avg60="$(awk -F'[ =]+' '/^full / {for (i=1;i<=NF;i++) if ($i=="avg60") {print $(i+1); exit}}' "$cg_dir/memory.pressure" 2>/dev/null)"
  if [[ -n "$full_avg60" ]] && awk -v v="$full_avg60" 'BEGIN { exit !(v > 20.0) }'; then
    mem_cur="$(cat "$cg_dir/memory.current" 2>/dev/null || echo "?")"
    mem_high="$(cat "$cg_dir/memory.high" 2>/dev/null || echo "?")"
    high_ev="$(awk '$1=="high" {print $2}' "$cg_dir/memory.events" 2>/dev/null || echo "?")"
    printf 'ALERTA cgroup memory.pressure alto: full avg60=%s%% (memory.current=%s, memory.high=%s, high_events=%s)\n' \
      "$full_avg60" "$mem_cur" "$mem_high" "$high_ev" >&2
  fi
fi

if [[ "$status" -eq 0 ]]; then
  printf 'health OK: %s\n' "${body:0:600}"
  exit 0
fi

printf 'health FALHOU (curl rc=%s, url=%s): %s\n' "$status" "$url" "${body:-sem corpo}" >&2
exit 1
EOF

  local tmp_service; tmp_service="$(mktemp)"
  cat > "$tmp_service" <<'EOF'
[Unit]
Description=Discovery API health check (log no journal)
After=discovery-api.service

[Service]
Type=oneshot
ExecStart=/usr/local/bin/discovery-health-check
User=root
EOF

  local tmp_timer; tmp_timer="$(mktemp)"
  cat > "$tmp_timer" <<'EOF'
[Unit]
Description=Discovery API health check a cada 2 minutos

[Timer]
OnBootSec=2min
OnUnitActiveSec=2min
AccuracySec=15s
Unit=discovery-health-check.service

[Install]
WantedBy=timers.target
EOF

  sudo install -m 755 -o root -g root "$tmp_check" "$check_path"
  sudo install -m 644 -o root -g root "$tmp_service" "$service_file"
  sudo install -m 644 -o root -g root "$tmp_timer" "$timer_file"
  rm -f "$tmp_check" "$tmp_service" "$tmp_timer"

  sudo systemctl daemon-reload
  sudo systemctl enable --now discovery-health-check.timer >/dev/null 2>&1 || warn "Falha ao habilitar discovery-health-check.timer"
}

# Guard de runtime: reinicia a API quando o framework .NET (ou uma dependencia
# nativa) e atualizado sob o processo que ja esta em execucao.
#
# Motivo (incidente 2026-11-02): um apt upgrade trocou dotnet-runtime-10.0 de
# 10.0.13 para 10.0.14 as 09:04 enquanto a API rodava desde 09:02. O dpkg apagou
# /usr/lib/dotnet/shared/Microsoft.NETCore.App/10.0.13; a primeira assembly
# carregada SOB DEMANDA passou a falhar com FileNotFoundException
# (System.Runtime.Serialization.Primitives, pedida pela Fido2NetLib em
# AssertionOptions.ToJson) e o login por MFA/FIDO2 devolveu HTTP 400 - enquanto o
# /health seguia 200 e o discovery-health-check.timer nao acusava nada. Sem
# needrestart instalado, nada reiniciava o servico.
#
# O timer abaixo cobre qualquer upgrade de runtime (dotnet, openssl, icu) ou
# release apagada; o hook do apt antecipa o restart no instante do upgrade.
write_runtime_guard_units() {
  local templates_dir="${TEMPLATES_DIR:-}"
  if [[ -z "$templates_dir" ]]; then
    templates_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")/../templates" 2>/dev/null && pwd)"
  fi
  local guard_src="$templates_dir/discovery-runtime-guard.sh"
  local service_src="$templates_dir/discovery-api-runtime-guard.service"
  local timer_src="$templates_dir/discovery-api-runtime-guard.timer"
  local hook_src="$templates_dir/apt-discovery-dotnet-restart.conf"

  local missing=0 src
  for src in "$guard_src" "$service_src" "$timer_src" "$hook_src"; do
    if [[ ! -f "$src" ]]; then
      warn "Template do guard de runtime ausente: $src"
      missing=1
    fi
  done
  if [[ "$missing" -ne 0 ]]; then
    warn "Guard de runtime nao instalado (templates ausentes)."
    return 0
  fi

  log "Criando/verificando guard de runtime .NET (timer systemd + hook do apt)"
  # O guard e defesa extra: falhar aqui NAO deve abortar o update (set -e).
  if ! {
    sudo install -m 755 -o root -g root "$guard_src" /usr/local/sbin/discovery-runtime-guard &&
      sudo install -m 644 -o root -g root "$service_src" /etc/systemd/system/discovery-api-runtime-guard.service &&
      sudo install -m 644 -o root -g root "$timer_src" /etc/systemd/system/discovery-api-runtime-guard.timer &&
      sudo install -m 644 -o root -g root "$hook_src" /etc/apt/apt.conf.d/99-discovery-dotnet-restart
  }; then
    warn "Falha ao instalar o guard de runtime; seguindo com o update (sem essa defesa extra)."
    return 0
  fi

  sudo systemctl daemon-reload || warn "daemon-reload falhou apos instalar o guard de runtime."
  if ! sudo systemctl enable --now discovery-api-runtime-guard.timer >/dev/null 2>&1; then
    warn "Falha ao habilitar discovery-api-runtime-guard.timer"
  fi
}

# ── Nginx site proxy ──────────────────────────────────────────────────────

write_site_proxy_config() {
  log "Configurando Nginx para portal web + proxy da API"
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"

  # M-fix (site fora apos update — homologacao 13/09): no modo UPDATE o shell
  # nao tem as vars de dominio/access-mode (sao definidas na instalacao, e o
  # update roda em shell limpo). Resultado: server_name renderizava apenas
  # "localhost 127.0.0.1" e o catch-all (server_name _; return 444) descartava
  # TODO o trafego do dominio real. Carrega do env o que estiver ausente.
  _env_key() { sudo awk -F= -v k="$1" '$1==k{sub("^[^=]*=","");print;exit}' "$env_file" 2>/dev/null; }
  ACCESS_MODE="${ACCESS_MODE:-$(_env_key ACCESS_MODE)}"
  DISCOVERY_FIDO2_SERVER_DOMAIN="${DISCOVERY_FIDO2_SERVER_DOMAIN:-$(_env_key DISCOVERY_FIDO2_SERVER_DOMAIN)}"
  INTERNAL_API_HOST="${INTERNAL_API_HOST:-$(_env_key INTERNAL_API_HOST)}"
  EXTERNAL_API_HOST="${EXTERNAL_API_HOST:-$(_env_key EXTERNAL_API_HOST)}"
  if [[ -z "${AGENT_MTLS_STRICT:-}" ]]; then
    local env_mtls_strict
    env_mtls_strict="$(_env_key AgentMtls__StrictMode)"
    if [[ "${env_mtls_strict,,}" == "true" || "$env_mtls_strict" == "1" ]]; then
      AGENT_MTLS_STRICT="1"
    fi
  fi

  local access_mode="${ACCESS_MODE:-internal}"
  local fido2_server_domain; fido2_server_domain="$(resolve_fido2_server_domain)"

  _normalize_nginx_host() {
    local h
    h="$(normalize_host_without_scheme "${1:-}")"
    if [[ -n "$h" && "$h" != \[* ]]; then
      h="${h%%:*}"
    fi
    printf '%s' "$h"
  }

  local -a server_names=("localhost" "127.0.0.1")
  local norm_fido2 norm_internal norm_external
  norm_fido2="$(_normalize_nginx_host "$fido2_server_domain")"
  [[ -n "$norm_fido2" ]] && server_names+=("$norm_fido2")
  if [[ "$access_mode" == "internal" || "$access_mode" == "hybrid" ]] && [[ -n "${INTERNAL_API_HOST:-}" ]]; then
    norm_internal="$(_normalize_nginx_host "$INTERNAL_API_HOST")"
    [[ -n "$norm_internal" ]] && server_names+=("$norm_internal")
  fi
  if [[ "$access_mode" == "external" || "$access_mode" == "hybrid" ]] && [[ -n "${EXTERNAL_API_HOST:-}" ]]; then
    norm_external="$(_normalize_nginx_host "$EXTERNAL_API_HOST")"
    [[ -n "$norm_external" ]] && server_names+=("$norm_external")
  fi

  # M-fix: o dominio do CERTIFICADO sempre entra no server_name — o cert so
  # cobre ele, e instalacoes antigas podem nao ter persistido ACCESS_MODE/hosts
  # no env (caso da homologacao: apenas ZEROSSL_CERT_DOMAIN=tngplacas.com.br).
  local cert_domain cert_alt
  cert_domain="$(_env_key ZEROSSL_CERT_DOMAIN)"
  [[ -z "$cert_domain" ]] && cert_domain="$(_env_key LETSENCRYPT_CERT_DOMAIN)"
  cert_domain="$(_normalize_nginx_host "$cert_domain")"
  [[ -n "$cert_domain" ]] && server_names+=("$cert_domain")
  cert_alt="$(_env_key ZEROSSL_CERT_ALT_DOMAINS)"
  [[ -z "$cert_alt" ]] && cert_alt="$(_env_key LETSENCRYPT_CERT_ALT_DOMAINS)"
  if [[ -n "$cert_alt" ]]; then
    local -a alt_list=()
    local alt
    IFS=',' read -ra alt_list <<< "$cert_alt"
    for alt in "${alt_list[@]}"; do
      alt="$(_normalize_nginx_host "${alt// /}")"
      [[ -n "$alt" ]] && server_names+=("$alt")
    done
  fi

  # Deduplica preservando a ordem. Um dos hosts resolvidos pode ser
  # literalmente "localhost"/"127.0.0.1" (ja na base) — ex.: quando
  # DISCOVERY_FIDO2_SERVER_DOMAIN nao esta no env e resolve_fido2_server_domain
  # cai no fallback. O nginx aceita server_name repetido, mas emite
  # "conflicting server name ... ignored" e o nome duplicado nao serve nada.
  local -a server_names_unique=()
  local name existing found
  for name in "${server_names[@]}"; do
    [[ -n "$name" ]] || continue
    found=0
    for existing in "${server_names_unique[@]}"; do
      [[ "$existing" == "$name" ]] && { found=1; break; }
    done
    (( found == 1 )) || server_names_unique+=("$name")
  done
  server_names=("${server_names_unique[@]}")

  local server_name_list; server_name_list="$(printf '%s ' "${server_names[@]}")"
  server_name_list="${server_name_list% }"

  local redirect_rules=""
  if [[ "$access_mode" == "internal" || "$access_mode" == "hybrid" ]]; then
    local normalized_internal_host
    normalized_internal_host="$(normalize_host_without_scheme "${INTERNAL_API_HOST:-}")"
    if [[ -n "$normalized_internal_host" && "$normalized_internal_host" != "$fido2_server_domain" ]]; then
      redirect_rules+="  if (\$host = ${normalized_internal_host}) {"$'\n'
      redirect_rules+="    return 308 https://${fido2_server_domain}\$request_uri;"$'\n'
      redirect_rules+="  }"$'\n'
    fi
  fi

# ── Object storage: publica o caminho do bucket no MESMO host do portal ──
  # O endpoint guardado no banco e apenas host[:porta]; o bucket entra como
  # primeiro segmento do path (path-style), entao basta um location ^~ /bucket/.
  local object_storage_location=""
  local os_mode os_bucket os_max_upload
  # Infere o modo quando o env ainda nao tem a chave (adoption de RustFS ja
  # instalado): sem isso o location do bucket so apareceria no update seguinte.
  load_existing_object_storage_defaults
  os_mode="$(printf '%s' "${DISCOVERY_OBJECT_STORAGE_MODE:-$(_env_key DISCOVERY_OBJECT_STORAGE_MODE)}" | tr '[:upper:]' '[:lower:]')"
  os_mode="${os_mode:-skip}"
  os_bucket="${DISCOVERY_OBJECT_STORAGE_BUCKET:-$(_env_key DISCOVERY_OBJECT_STORAGE_BUCKET)}"
  os_max_upload="${DISCOVERY_OBJECT_STORAGE_MAX_UPLOAD:-$(_env_key DISCOVERY_OBJECT_STORAGE_MAX_UPLOAD)}"
  os_max_upload="${os_max_upload:-64m}"
  local os_nginx_enabled="${DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED:-$(_env_key DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED)}"
  os_nginx_enabled="${os_nginx_enabled:-y}"

  if [[ "$os_mode" == "rustfs" && "$os_nginx_enabled" == "y" && -n "$os_bucket" ]]; then
    # Heredoc CITADO: o bloco tem variaveis do NGINX ($host, $remote_addr...) e
    # com <<EOF o shell tentaria expandi-las — com `set -u` isso abortava o
    # write_site_proxy_config ("host: unbound variable") e o location nunca era
    # gerado. O bucket/limite entram por placeholder, substituidos logo abaixo.
    object_storage_location="$(cat <<'OSEOF'
  location ^~ /__OS_BUCKET__/ {
    proxy_pass http://discovery_object_storage_backend;
    proxy_http_version 1.1;
    # SigV4 assina o Host: NAO reescrever para o upstream (invalidaria a URL).
    proxy_set_header Host $host;
    proxy_set_header X-Real-IP $remote_addr;
    proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
    proxy_set_header X-Forwarded-Proto $scheme;
    # Upload/download de arquivo: sem buffer em disco e com timeout longo.
    proxy_request_buffering off;
    proxy_buffering off;
    client_max_body_size __OS_MAX_UPLOAD__;
    proxy_read_timeout 300s;
    proxy_send_timeout 300s;
  }
OSEOF
)"
    object_storage_location="${object_storage_location//__OS_BUCKET__/$os_bucket}"
    object_storage_location="${object_storage_location//__OS_MAX_UPLOAD__/$os_max_upload}"
  elif [[ "$os_mode" == "rustfs" ]]; then
    warn "RustFS configurado (bucket ${os_bucket:-definido}) mas a publicacao pelo nginx esta desativada (DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED=${os_nginx_enabled}). URLs pre-assinadas so funcionam na rede interna."
  fi
  [[ -f "$NGINX_TEMPLATE_PATH" ]] || fail "Template Nginx nao encontrado: $NGINX_TEMPLATE_PATH"

  # A CA interna dos agentes continua sendo garantida: ela assina o certificado
  # consumido pelo mTLS ENTRE AGENTES (P2P/libp2p) e pelo endpoint de enrollment.
  if declare -F setup_agent_mtls_ca >/dev/null 2>&1; then
    setup_agent_mtls_ca || warn "Falha ao garantir CA mTLS de agents (enrollment/P2P)"
  fi

  # O nginx so pede certificado cliente quando o gate HTTP esta LIGADO
  # (AGENT_MTLS_STRICT=1), que tambem liga AgentMtls:StrictMode no discovery.env:
  # os dois precisam andar juntos, senao o gate exige um certificado que o nginx
  # nunca pede (foi o estado que derrubou a frota com 401 MTLS_CERT_REQUIRED em
  # 27/11/2026). Atras do Cloudflare (proxy laranja) o certificado cliente NAO
  # chega a origem: so ligue isso com um caminho DIRETO ate a origem (hostname
  # DNS-only/porta dedicada). Este bloco e regenerado a cada update, por isso as
  # diretivas sao emitidas aqui e nao adicionadas a mao.
  local agent_mtls_directives=""
  if [[ "${AGENT_MTLS_STRICT:-0}" == "1" || "${AGENT_MTLS_STRICT:-0}" == "true" ]]; then
    if sudo test -s /etc/discovery-api/certs/agent-ca.crt; then
      agent_mtls_directives="$(cat <<'MTLS_EOF'
  ssl_client_certificate /etc/discovery-api/certs/agent-ca.crt;
  ssl_verify_client optional;
  ssl_verify_depth 2;
MTLS_EOF
)"
      warn "AGENT_MTLS_STRICT=1: nginx passa a pedir certificado cliente. Isso so funciona com acesso DIRETO a origem (sem proxy que encerre o TLS)."
    else
      fail "AGENT_MTLS_STRICT=1 mas a CA /etc/discovery-api/certs/agent-ca.crt nao existe: o gate HTTP rejeitaria todos os agentes."
    fi
  fi

  # Nginx 1.25.1+ depreciou "listen ... http2" em favor da diretiva "http2 on;".
  # Mantemos compatibilidade com Nginx 1.18 (Ubuntu 20.04/22.04) detectando a versao.
  local https_listen_directives
  local nginx_ver="" nginx_major=0 nginx_minor=0 nginx_patch=0
  nginx_ver="$(nginx -v 2>&1 | sed -n 's|.*nginx/\([0-9][0-9]*\.[0-9][0-9]*\.[0-9][0-9]*\).*|\1|p' || true)"
  if [[ -n "$nginx_ver" ]]; then
    IFS='.' read -r nginx_major nginx_minor nginx_patch <<< "$nginx_ver"
  fi
  if (( nginx_major > 1 || (nginx_major == 1 && nginx_minor > 25) || (nginx_major == 1 && nginx_minor == 25 && nginx_patch >= 1) )); then
    https_listen_directives="$(cat <<'HTTP2_EOF'
  listen 443 ssl;
  listen [::]:443 ssl;
  http2 on;
HTTP2_EOF
)"
  else
    https_listen_directives="$(cat <<'HTTP2_EOF'
  listen 443 ssl http2;
  listen [::]:443 ssl http2;
HTTP2_EOF
)"
  fi

  local rendered_conf; rendered_conf="$(mktemp)"
  awk \
    -v server_name_list="$server_name_list" \
    -v discovery_site_current="$DISCOVERY_SITE_CURRENT" \
    -v nats_ws_port="${NATS_WS_PORT:-8081}" \
    -v redirect_rules="$redirect_rules" \
    -v object_storage_location="$object_storage_location" \
    -v agent_mtls_directives="$agent_mtls_directives" \
    -v https_listen_directives="$https_listen_directives" \
    '{
      gsub("__SERVER_NAME_LIST__", server_name_list)
      gsub("__DISCOVERY_SITE_CURRENT__", discovery_site_current)
      gsub("__NATS_WS_PORT__", nats_ws_port)
      if ($0 ~ /__HTTPS_LISTEN_DIRECTIVES__/) {
        printf "%s\n", https_listen_directives
        next
      }
      if ($0 ~ /__REDIRECT_RULES__/) {
        if (length(redirect_rules) > 0) { printf "%s", redirect_rules }
        next
      }
      if ($0 ~ /__AGENT_MTLS_DIRECTIVES__/) {
        if (length(agent_mtls_directives) > 0) { printf "%s\n", agent_mtls_directives }
        next
      }
      # Storage: mesmo bloco de location nos dois vhosts (443 e 80). No vhost 80
      # ele vem ANTES do redirect para http:// pre-assinado nao passar por 301.
      if ($0 ~ /__OBJECT_STORAGE_LOCATION__/ || $0 ~ /__OBJECT_STORAGE_LOCATION_PORT80__/) {
        if (length(object_storage_location) > 0) { printf "%s\n", object_storage_location }
        next
      }
      print
    }' "$NGINX_TEMPLATE_PATH" > "$rendered_conf"

  local nginx_changed=1
  local nginx_backup_file=""
  if sudo test -f /etc/nginx/sites-available/discovery-rmm; then
    if sudo cmp -s "$rendered_conf" /etc/nginx/sites-available/discovery-rmm 2>/dev/null; then
      nginx_changed=0
    else
      nginx_backup_file="/etc/nginx/sites-available/discovery-rmm.bak.$(date +%Y%m%d%H%M%S)"
      sudo cp -f /etc/nginx/sites-available/discovery-rmm "$nginx_backup_file"
    fi
  fi
  if [[ "$nginx_changed" -eq 1 ]]; then
    sudo install -m 644 -o root -g root "$rendered_conf" /etc/nginx/sites-available/discovery-rmm
  fi
  rm -f "$rendered_conf"

  sudo rm -f /etc/nginx/sites-enabled/default
  sudo ln -sfn /etc/nginx/sites-available/discovery-rmm /etc/nginx/sites-enabled/discovery-rmm

  # O nginx CARREGA todo arquivo em sites-enabled (`include .../sites-enabled/*`).
  # Qualquer residuo NOSSO com prefixo "discovery-rmm." (working, bak, bak2, old)
  # vira um server block duplicado e gera dezenas de warnings "conflicting server
  # name". O instalador antigo so removia "discovery-rmm.working*" e o
  # diagnostico abaixo EXCLUIA tudo que continha "discovery-rmm" — entao um
  # discovery-rmm.bak2 ficava invisivel E carregado pelo nginx.
  # Agora qualquer "discovery-rmm.*" residual sai de sites-enabled.
  local residual
  while IFS= read -r residual; do
    [[ -n "$residual" ]] || continue
    sudo mkdir -p /etc/nginx/backups
    if sudo mv -f "$residual" /etc/nginx/backups/ 2>/dev/null; then
      warn "Residual do nginx movido para /etc/nginx/backups: $(basename "$residual")"
    fi
  done < <(sudo find /etc/nginx/sites-enabled -maxdepth 1 -name "discovery-rmm.*" 2>/dev/null || true)

  # Retencao dos backups do config do portal.
  prune_backups "${DISCOVERY_KEEP_NGINX_BACKUPS:-2}" /etc/nginx/sites-available/discovery-rmm.bak*

  # Diagnostico: configs de TERCEIROS que declaram localhost/127.0.0.1 geram os
  # mesmos warnings. Nao removemos (nao sao nossos), apenas avisamos.
  local conflict_files
  conflict_files="$(sudo grep -lE "server_name[[:space:]].*(localhost|127\.0\.0\.1)" /etc/nginx/sites-enabled/* 2>/dev/null | grep -v '/discovery-rmm$' || true)"
  if [[ -n "$conflict_files" ]]; then
    warn "Server names localhost/127.0.0.1 declarados em outros configs do nginx (nginx ignora duplicados): $conflict_files"
  fi

  if ! sudo nginx -t; then
    if [[ -n "$nginx_backup_file" ]] && sudo test -f "$nginx_backup_file"; then
      warn "nginx -t falhou; restaurando $nginx_backup_file para manter o proxy ativo."
      sudo cp -f "$nginx_backup_file" /etc/nginx/sites-available/discovery-rmm
    fi
    return 1
  fi
  sudo systemctl enable nginx
  if sudo systemctl is-active --quiet nginx 2>/dev/null; then
    if [[ "$nginx_changed" -eq 1 ]]; then
      sudo systemctl reload nginx
    else
      log "Configuracao do nginx inalterada; mantendo worker ativo."
    fi
  else
    sudo systemctl restart nginx
  fi
}

# ── Admin recovery ─────────────────────────────────────────────────────────

wait_for_discovery_api_ready() {
  # 6 minutos: o PRIMEIRO start roda ~230 migrations + seeds antes de abrir o
  # /health, e em maquina lenta isso passa dos 2 minutos do default antigo
  # (o instalador abortava mesmo com a API indo ficar saudavel).
  local max_attempts="${1:-180}"
  local sleep_seconds="${2:-2}"
  local max_restarts="${DISCOVERY_API_MAX_RESTARTS_BEFORE_FAIL:-3}"
  local attempt restarts
  local health_url="http://127.0.0.1:8080/health"

  log "Aguardando discovery-api concluir o startup em ${health_url}"

  for ((attempt = 1; attempt <= max_attempts; attempt++)); do
    if sudo systemctl is-active --quiet discovery-api && curl -fsS "$health_url" >/dev/null 2>&1; then
      log "discovery-api respondeu com sucesso em /health"
      return 0
    fi
    if sudo systemctl is-failed --quiet discovery-api; then break; fi

    # Com Restart=always o systemd NUNCA marca a unit como "failed" (fica em
    # activating/auto-restart), entao o is-failed acima nao detecta crash-loop.
    # O contador NRestarts so cresce quando o processo morre: 3 mortes ja
    # indicam erro de startup e nao vale esperar os 6 minutos.
    restarts="$(sudo systemctl show -p NRestarts --value discovery-api 2>/dev/null || echo 0)"
    if [[ "$restarts" =~ ^[0-9]+$ ]] && (( restarts >= max_restarts )); then
      warn "discovery-api reiniciou ${restarts}x sem ficar saudavel; abortando a espera."
      break
    fi

    sleep "$sleep_seconds"
  done

  sudo systemctl status discovery-api --no-pager || true
  sudo journalctl -u discovery-api -n 50 --no-pager || true
  fail "discovery-api nao ficou pronta a tempo; bootstrap administrativo abortado."
}

# Reinicia a discovery-api apos um update e espera o /health responder.
# Se a nova release nao ficar saudavel, religa a release anterior (symlink
# `current` capturado antes do restart) e reinicia novamente. Retorna 1 em
# falha (com rollback ja aplicado) — o chamador decide abortar ou seguir.
restart_api_with_rollback() {
  # ATENCAO: publish_api troca o symlink `current` para a release NOVA antes
  # deste restart. Usar `current` como "release anterior" fazia o rollback
  # re-apontar para a propria release quebrada. O alvo correto e a release mais
  # recente do diretorio de releases que nao seja a atual.
  local current_release=""
  if sudo -u discovery-api test -L "${DISCOVERY_API_CURRENT:-}" 2>/dev/null; then
    current_release="$(sudo -u discovery-api readlink -f "$DISCOVERY_API_CURRENT" 2>/dev/null || true)"
  fi

  # Hardening (incidente 2026-10-31 16:28): a deteccao anterior dependia de
  # current_release resolver; se vier vazio, o rollback inteiro era pulado
  # ("Sem release anterior") mesmo com dezenas de releases no diretorio.
  #
  # Correcao (update de 2026-10-31 19:57): a versao anterior comparava com
  # `grep -vxF` o caminho do symlink `current` (sem barra final, como sai de
  # `readlink -f`) contra a saida de `ls -1dt dir/*/` (COM barra final). A
  # comparacao nunca casava, entao "release anterior" virava a propria release
  # recem-publicada — o rollback re-apontava `current` para o que acabou de
  # falhar. Agora cada candidato e normalizado com `readlink -f` antes de
  # comparar; se `current` nao resolver, a mais recente (publicada agora) e
  # ignorada.
  local previous_release=""
  if [[ -n "${DISCOVERY_API_PREVIOUS_RELEASE:-}" && "$DISCOVERY_API_PREVIOUS_RELEASE" != "$current_release" ]] \
     && sudo -u discovery-api test -x "$DISCOVERY_API_PREVIOUS_RELEASE/Discovery.Api" 2>/dev/null; then
    previous_release="$DISCOVERY_API_PREVIOUS_RELEASE"
  else
    local releases_root
    releases_root="$(dirname "${DISCOVERY_API_CURRENT:-/opt/discovery-api/current}")/releases"
    if sudo -u discovery-api test -d "$releases_root" 2>/dev/null; then
      local candidate resolved skipped_newest=0
      while IFS= read -r candidate; do
        resolved="$(sudo -u discovery-api readlink -f "$candidate" 2>/dev/null || true)"
        [[ -z "$resolved" ]] && continue
        if [[ -z "$current_release" && "$skipped_newest" -eq 0 ]]; then
          skipped_newest=1
          continue
        fi
        [[ -n "$current_release" && "$resolved" == "$current_release" ]] && continue
        sudo -u discovery-api test -x "$resolved/Discovery.Api" 2>/dev/null || continue
        previous_release="$resolved"
        break
      done < <(sudo -u discovery-api ls -1dt "$releases_root"/*/ 2>/dev/null || true)
    fi
  fi

  if ! sudo systemctl restart discovery-api; then
    warn "Falha ao reiniciar discovery-api."
    return 1
  fi

  # 6 min (180 x 2s), o mesmo teto do wait_for_discovery_api_ready: um update
  # que traz migrations novas roda-as no startup antes de abrir o /health e os
  # 2 min antigos abortavam (com rollback) um deploy que ia ficar saudavel.
  # Ajustavel por DISCOVERY_API_HEALTH_ATTEMPTS.
  local health_attempts="${DISCOVERY_API_HEALTH_ATTEMPTS:-180}"
  local max_restarts="${DISCOVERY_API_MAX_RESTARTS_BEFORE_FAIL:-4}"
  local attempt svc_state restarts
  for attempt in $(seq 1 "$health_attempts"); do
    if sudo systemctl is-active --quiet discovery-api 2>/dev/null \
       && curl -fsS --max-time 5 http://127.0.0.1:8080/health >/dev/null 2>&1; then
      ui_ok "discovery-api saudavel apos o update."
      return 0
    fi
    if sudo systemctl is-failed --quiet discovery-api 2>/dev/null; then
      warn "discovery-api entrou em estado failed durante o startup."
      break
    fi
    restarts="$(sudo systemctl show discovery-api -p NRestarts --value 2>/dev/null || echo 0)"
    if [[ "$restarts" =~ ^[0-9]+$ ]] && (( restarts >= max_restarts )); then
      warn "discovery-api em crash-loop (NRestarts=${restarts}); abortando espera para iniciar rollback."
      break
    fi
    if (( attempt % 8 == 0 )); then
      svc_state="$(sudo systemctl is-active discovery-api 2>/dev/null || echo unknown)"
      log "Aguardando /health da API (${attempt}/${health_attempts}, estado=${svc_state}, restarts=${restarts:-0})..."
    fi
    sleep 2
  done

  local health_code health_body
  health_code="$(curl -s -o /tmp/discovery-health-err.tmp -w '%{http_code}' --max-time 5 http://127.0.0.1:8080/health 2>/dev/null || echo 000)"
  health_body="$(head -c 300 /tmp/discovery-health-err.tmp 2>/dev/null || true)"
  rm -f /tmp/discovery-health-err.tmp 2>/dev/null || true
  warn "API nao ficou saudavel apos o update (HTTP=${health_code}${health_body:+, body=${health_body}})."
  warn "Ultimas linhas do journalctl -u discovery-api:"
  sudo journalctl -u discovery-api -n 25 --no-pager >&2 || true

  warn "Executando rollback para a release anterior."
  if [[ -n "$previous_release" ]] && sudo -u discovery-api test -d "$previous_release" 2>/dev/null; then
    sudo -u discovery-api ln -s "$previous_release" "${DISCOVERY_API_CURRENT}.tmp.$$"
    sudo -u discovery-api mv -Tf "${DISCOVERY_API_CURRENT}.tmp.$$" "$DISCOVERY_API_CURRENT"
    sudo systemctl restart discovery-api || true
    for attempt in $(seq 1 60); do
      if sudo systemctl is-active --quiet discovery-api 2>/dev/null \
         && curl -fsS --max-time 5 http://127.0.0.1:8080/health >/dev/null 2>&1; then
        warn "Rollback concluido: release anterior ativa novamente ($previous_release)."
        return 1
      fi
      sleep 2
    done
    warn "Rollback aplicado, mas a API segue sem resposta. Verifique: sudo journalctl -u discovery-api -n 100"
  else
    warn "Sem release anterior valida para rollback. Verifique: sudo journalctl -u discovery-api -n 100"
  fi
  return 1
}

persist_bootstrap_admin_login_in_env() {
  local bootstrap_login="$1"
  local env_file="${2:-/etc/discovery-api/discovery.env}"

  [[ -n "$bootstrap_login" ]] || return 0
  bootstrap_login="${bootstrap_login//$'\r'/}"
  bootstrap_login="${bootstrap_login//$'\n'/}"

  if ! sudo test -f "$env_file"; then
    warn "Arquivo de ambiente da API nao encontrado para persistir login bootstrap: $env_file"
    return 0
  fi

  local tmp_file
  tmp_file="$(mktemp)"
  sudo awk '!/^DISCOVERY_BOOTSTRAP_ADMIN_LOGIN=/' "$env_file" > "$tmp_file"
  printf 'DISCOVERY_BOOTSTRAP_ADMIN_LOGIN=%s\n' "$bootstrap_login" >> "$tmp_file"
  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
}

run_db_migrations() {
  log "Aguardando startup da API para executar o bootstrap administrativo"

  local api_env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  local api_current="${DISCOVERY_API_CURRENT:-/opt/discovery-api/current}"

  if ! sudo -u discovery-api test -x "$api_current/Discovery.Api"; then
    fail "Binario da API nao encontrado em $api_current/Discovery.Api. Assegure-se de que publish_api foi executado com sucesso antes."
  fi

  wait_for_discovery_api_ready
  prepare_bootstrap_admin_login "final"

  log "API pronta; executando bootstrap admin via --recover-admin..."
  if ! sudo -u discovery-api test -r "$api_env_file"; then
    fail "Arquivo de ambiente da API nao encontrado ou sem leitura para discovery-api: $api_env_file"
  fi

  local output
  local bootstrap_login="${DISCOVERY_BOOTSTRAP_ADMIN_LOGIN:-${ADMIN_RECOVERY_LOGIN:-}}"
  [[ -n "$bootstrap_login" ]] || fail "Login do primeiro acesso nao foi preparado antes do bootstrap admin."
  persist_bootstrap_admin_login_in_env "$bootstrap_login" "$api_env_file"

  output="$(sudo -u discovery-api env \
    DISCOVERY_API_MAINTENANCE_ENV_FILE="$api_env_file" \
    DISCOVERY_API_MAINTENANCE_CURRENT="$api_current" \
    DISCOVERY_API_BOOTSTRAP_LOGIN="$bootstrap_login" \
    DISCOVERY_API_BOOTSTRAP_PASSWORD="${DISCOVERY_BOOTSTRAP_ADMIN_PASSWORD:-}" \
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
      if [[ -n "${DISCOVERY_API_BOOTSTRAP_PASSWORD:-}" ]]; then
        printf "%s\n" "$DISCOVERY_API_BOOTSTRAP_PASSWORD" | "${recover_args[@]}" --password-stdin
      else
        "${recover_args[@]}"
      fi
    ' 2>&1)" || {
    local exit_code=$?
    fail "recover-admin falhou com codigo ${exit_code}:\n${output}"
  }

  log "Admin bootstrap concluido. Credenciais geradas pelo recover-admin."

  local filtered_output
  filtered_output="$(printf '%s\n' "$output" | sed -n '/^Admin recovery completed\./,$p')"
  if [[ -z "$filtered_output" ]]; then filtered_output="$output"; fi

  # BUG 2026-11-21 (producao ARM64): o recover-admin imprimia a senha como
  # " <senha>" (espaco a esquerda para alinhar com o titulo). Quem copiava a
  # linha levava o espaco junto e o primeiro acesso falhava com "Credenciais
  # invalidas" usando a senha CORRETA — instalacao sem acesso. Comprovado:
  # mesmo par usuario/senha, com espaco -> HTTP 401, sem espaco -> HTTP 200.
  #
  # Correcao em duas camadas:
  #  1) o C# nao imprime mais o espaco (MaintenanceMode.PrintResult);
  #  2) aqui, reimprimimos a senha DESTACADA e sem espaco, para que a copia
  #     do operador seja sempre a senha valida — funciona mesmo com uma API
  #     antiga ja instalada (o binario do servidor pode nao ter o fix).
  local temp_password
  temp_password="$(printf '%s\n' "$output" \
    | sed -n '/TEMPORARY PASSWORD (auto-generated)/{n;n;p;}' \
    | head -n 1 \
    | sed 's/^[[:space:]]*//;s/[[:space:]]*$//')"

  # Remove a senha (e o ruido em volta) do bloco exibido: ela e reimpressa
  # abaixo de forma inequivoca, e nao queremos a versao com espaco em lugar
  # nenhum da saida do instalador.
  filtered_output="$(printf '%s\n' "$filtered_output" \
    | sed '/TEMPORARY PASSWORD (auto-generated)/,/^==========/d')"
  ADMIN_RECOVERY_OUTPUT="$filtered_output"

  ADMIN_RECOVERY_LOGIN="$(printf '%s\n' "$output" | sed -nE 's/^[[:space:]]*(Login|Usuario|User(name)?)[[:space:]]*:[[:space:]]*(.+)$/\3/p' | head -n 1)"
  if [[ -z "${ADMIN_RECOVERY_LOGIN:-}" ]]; then ADMIN_RECOVERY_LOGIN="$bootstrap_login"; fi

  # Senha destacada, sem espacos, entre marcadores que NAO fazem parte dela.
  if [[ -n "$temp_password" ]]; then
    ADMIN_RECOVERY_PASSWORD="$temp_password"
    log "Senha temporaria do administrador capturada (${#temp_password} caracteres)."
  fi
}

# ── NATS env update helpers ────────────────────────────────────────────────

# Garante que o par VAPID existe no discovery.env NO CAMINHO DE UPDATE.
# `write_environment_file` so roda no install; sem esta funcao, um servidor que
# faca apenas update nunca geraria as chaves e o Web Push ficaria inativo.
# Preserva o par existente — regenerar invalidaria as inscricoes de navegador.
ensure_vapid_environment_file() {
  local env_file="/etc/discovery-api/discovery.env"
  if ! sudo test -f "$env_file"; then
    warn "Arquivo $env_file nao encontrado. Pulando configuracao de Web Push."
    return 0
  fi

  # Mesma resolucao do install: ambiente > discovery.env > par novo.
  local fallback_domain=""
  fallback_domain="$(resolve_fido2_server_domain 2>/dev/null || true)"
  resolve_vapid_push_config "$fallback_domain"

  if [[ -z "$PUSH_VAPID_PUBLIC_KEY" || -z "$PUSH_VAPID_PRIVATE_KEY" ]]; then
    return 0
  fi

  local old_umask; old_umask="$(umask)"
  umask 077
  local tmp_file; tmp_file="$(mktemp)"
  umask "$old_umask"
  trap 'rm -f "${tmp_file:-}" 2>/dev/null || true' RETURN

  # Reescreve APENAS o bloco do Web Push; o resto do arquivo e preservado.
  if ! sudo awk '!/^Push__Enabled=/ && !/^Push__VapidPublicKey=/ && !/^Push__VapidPrivateKey=/ && !/^Push__VapidSubject=/ && !/^# ── Web Push \(notificacoes do navegador\)/' \
    "$env_file" > "$tmp_file"; then
    rm -f "$tmp_file" 2>/dev/null || true
    fail "Falha ao filtrar $env_file durante atualizacao de Web Push."
  fi

  cat >> "$tmp_file" <<EOF
# ── Web Push (notificacoes do navegador) ───────────────────────────────────
Push__Enabled=$( [[ "${PUSH_ENABLED:-1}" == "1" ]] && echo true || echo false )
Push__VapidPublicKey=${PUSH_VAPID_PUBLIC_KEY}
Push__VapidPrivateKey=${PUSH_VAPID_PRIVATE_KEY}
Push__VapidSubject=${PUSH_VAPID_SUBJECT}
EOF

  if [[ ! -s "$tmp_file" ]]; then
    rm -f "$tmp_file" 2>/dev/null || true
    fail "Arquivo temporario vazio ao atualizar Web Push."
  fi
  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
  log "Variaveis de Web Push atualizadas no $env_file"
}

update_remote_access_environment_file() {
  local env_file="/etc/discovery-api/discovery.env"
  if ! sudo test -f "$env_file"; then
    log "Arquivo $env_file nao encontrado. Pulando atualizacao de variaveis RemoteAccess da API."; return
  fi

  # Gera chave JWT se nao existir (generate_random_password trata o SIGPIPE
  # do `tr|head` de forma segura — nao usar pipeline cru aqui).
  local jwt_key="${REMOTE_ACCESS_NATS_JWT_SIGNING_KEY:-}"
  if [[ -z "$jwt_key" ]]; then
    # O arquivo guarda a chave como RemoteAccess__Nats__JwtSigningKey (nome que
    # a API le). Antes procurava-se REMOTE_ACCESS_NATS_JWT_SIGNING_KEY, que
    # nunca existe no discovery.env: a chave era REGERADA a cada update e as
    # sessoes de acesso remoto em andamento caiam.
    jwt_key="$(sudo awk -F= '/^RemoteAccess__Nats__JwtSigningKey=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  fi
  if [[ -z "$jwt_key" ]]; then
    log "Gerando chave JWT para RemoteAccess (NATS session tokens)..."
    jwt_key="$(generate_random_password 64)"
  fi

  log "Atualizando variaveis RemoteAccess no $env_file"

  local remote_session_max_minutes
  remote_session_max_minutes="$(resolve_remote_session_max_minutes)"

  local old_umask; old_umask="$(umask)"
  umask 077
  local tmp_file; tmp_file="$(mktemp)"
  umask "$old_umask"
  trap 'rm -f "${tmp_file:-}" 2>/dev/null || true' RETURN

  # Copia todas as linhas que NAO pertencem aos blocos reescritos abaixo.
  if ! sudo awk '!/^RemoteAccess__/ && !/^RemoteDebug__/' "$env_file" > "$tmp_file"; then
    rm -f "$tmp_file" 2>/dev/null || true
    fail "Falha ao filtrar $env_file durante atualizacao de RemoteAccess."
  fi

  cat >> "$tmp_file" <<EOF
RemoteAccess__Enabled=$( [[ "${REMOTE_ACCESS_ENABLED:-1}" == "1" ]] && echo true || echo false )
RemoteAccess__DefaultTtlMinutes=${REMOTE_ACCESS_DEFAULT_TTL_MINUTES:-30}
RemoteAccess__MaxSessionDurationMinutes=${REMOTE_ACCESS_MAX_SESSION_DURATION_MINUTES:-$remote_session_max_minutes}
RemoteAccess__MaxConcurrentSessionsPerAgent=${REMOTE_ACCESS_MAX_CONCURRENT_SESSIONS_PER_AGENT:-1}
RemoteAccess__MaxConcurrentSessionsPerUser=${REMOTE_ACCESS_MAX_CONCURRENT_SESSIONS_PER_USER:-5}
RemoteAccess__Nats__JwtSigningKey=${jwt_key}
RemoteAccess__Nats__FrameSubjectPrefix=${REMOTE_ACCESS_NATS_FRAME_SUBJECT_PREFIX:-remote.session}
RemoteAccess__Nats__MaxPayloadBytes=${REMOTE_ACCESS_NATS_MAX_PAYLOAD_BYTES:-2097152}
RemoteAccess__Nats__ExpirationCheckIntervalSeconds=${REMOTE_ACCESS_NATS_EXPIRATION_CHECK_INTERVAL_SECONDS:-15}
RemoteAccess__WebRtc__Enabled=${REMOTE_ACCESS_WEBRTC_ENABLED:-true}
RemoteAccess__WebRtc__StunUrls__0=${REMOTE_ACCESS_WEBRTC_STUN_URLS_0:-stun:stun.l.google.com:19302}
RemoteAccess__WebRtc__TurnCredentialTtlMinutes=${REMOTE_ACCESS_WEBRTC_TURN_CREDENTIAL_TTL_MINUTES:-60}
RemoteAccess__WebRtc__IceTimeoutSeconds=${REMOTE_ACCESS_WEBRTC_ICE_TIMEOUT_SECONDS:-5}
RemoteAccess__Quality__DefaultProfile=${REMOTE_ACCESS_QUALITY_DEFAULT_PROFILE:-high}
RemoteAccess__Quality__AdaptiveEnabled=${REMOTE_ACCESS_QUALITY_ADAPTIVE_ENABLED:-true}
RemoteAccess__Quality__MinFps=${REMOTE_ACCESS_QUALITY_MIN_FPS:-5}
RemoteAccess__Quality__MaxFps=${REMOTE_ACCESS_QUALITY_MAX_FPS:-30}
RemoteAccess__Quality__DefaultCodec=${REMOTE_ACCESS_QUALITY_DEFAULT_CODEC:-auto}
RemoteAccess__Recording__Enabled=${REMOTE_ACCESS_RECORDING_ENABLED:-true}
RemoteAccess__Recording__DefaultOn=${REMOTE_ACCESS_RECORDING_DEFAULT_ON:-false}
RemoteAccess__Recording__StorageProvider=${REMOTE_ACCESS_RECORDING_STORAGE_PROVIDER:-Local}
RemoteAccess__Recording__Local__BasePath=${REMOTE_ACCESS_RECORDING_LOCAL_BASE_PATH:-/var/discovery/recordings}
RemoteAccess__Recording__Local__MaxDiskUsageGb=${REMOTE_ACCESS_RECORDING_LOCAL_MAX_DISK_USAGE_GB:-50}
# ── Debug Remoto (canal de controle unico + renovacao continua) ────────────
# O teto vem de REMOTE_SESSION_MAX_DURATION_HOURS (prompt do instalador).
RemoteDebug__DefaultTtlMinutes=${REMOTE_DEBUG_DEFAULT_TTL_MINUTES:-20}
RemoteDebug__MinTtlMinutes=${REMOTE_DEBUG_MIN_TTL_MINUTES:-2}
RemoteDebug__MaxTtlMinutes=${REMOTE_DEBUG_MAX_TTL_MINUTES:-120}
RemoteDebug__MaxSessionDurationMinutes=$remote_session_max_minutes
RemoteDebug__PingIntervalSeconds=${REMOTE_DEBUG_PING_INTERVAL_SECONDS:-5}
RemoteDebug__MissedPingsBeforeClose=${REMOTE_DEBUG_MISSED_PINGS_BEFORE_CLOSE:-3}
RemoteDebug__InitialGraceSeconds=${REMOTE_DEBUG_INITIAL_GRACE_SECONDS:-60}
RemoteDebug__KeepAliveSeconds=${REMOTE_DEBUG_KEEP_ALIVE_SECONDS:-60}
RemoteDebug__KeepAliveTimeoutSeconds=${REMOTE_DEBUG_KEEP_ALIVE_TIMEOUT_SECONDS:-300}
EOF

  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
  log "Variaveis RemoteAccess atualizadas no $env_file"
}

load_existing_turnstile_defaults() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  if ! sudo test -f "$env_file" 2>/dev/null; then
    return 0
  fi

  local existing_enabled existing_site_key existing_secret_key existing_hostnames
  existing_enabled="$(sudo awk -F= '/^TURNSTILE_ENABLED=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  if [[ -z "$existing_enabled" ]]; then
    existing_enabled="$(sudo awk -F= '/^Security__Turnstile__Enabled=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  fi
  existing_site_key="$(sudo awk -F= '/^TURNSTILE_SITE_KEY=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  if [[ -z "$existing_site_key" ]]; then
    existing_site_key="$(sudo awk -F= '/^Security__Turnstile__SiteKey=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  fi
  existing_secret_key="$(sudo awk -F= '/^TURNSTILE_SECRET_KEY=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  if [[ -z "$existing_secret_key" ]]; then
    existing_secret_key="$(sudo awk -F= '/^Security__Turnstile__SecretKey=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
  fi
  existing_hostnames="$(sudo awk -F= '/^TURNSTILE_ALLOWED_HOSTNAMES=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"

  if [[ -z "${TURNSTILE_ENABLED:-}" && -n "$existing_enabled" ]]; then
    TURNSTILE_ENABLED="$existing_enabled"
  fi
  if [[ -z "${TURNSTILE_SITE_KEY:-}" && -n "$existing_site_key" ]]; then
    TURNSTILE_SITE_KEY="$existing_site_key"
  fi
  if [[ -z "${TURNSTILE_SECRET_KEY:-}" && -n "$existing_secret_key" ]]; then
    TURNSTILE_SECRET_KEY="$existing_secret_key"
  fi
  if [[ -z "${TURNSTILE_ALLOWED_HOSTNAMES:-}" && -n "$existing_hostnames" ]]; then
    TURNSTILE_ALLOWED_HOSTNAMES="$existing_hostnames"
  fi
}

build_turnstile_allowed_hostnames_lines() {
  local -a hosts=()
  local raw_entry="" normalized=""

  if [[ -n "${TURNSTILE_ALLOWED_HOSTNAMES:-}" ]]; then
    IFS=',' read -r -a _explicit_hosts <<< "$TURNSTILE_ALLOWED_HOSTNAMES"
    for raw_entry in "${_explicit_hosts[@]}"; do
      normalized="$(normalize_host_without_scheme "$raw_entry")"
      normalized="${normalized%%:*}"
      [[ -n "$normalized" ]] || continue
      if [[ ! " ${hosts[*]} " =~ " ${normalized} " ]]; then
        hosts+=("$normalized")
      fi
    done
  else
    local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
    local ext_host="${EXTERNAL_API_HOST:-}"
    local int_host="${INTERNAL_API_HOST:-}"
    local fido2_host="${DISCOVERY_FIDO2_SERVER_DOMAIN:-}"
    if sudo test -f "$env_file" 2>/dev/null; then
      [[ -z "$ext_host" ]] && ext_host="$(sudo awk -F= '/^EXTERNAL_API_HOST=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
      [[ -z "$int_host" ]] && int_host="$(sudo awk -F= '/^INTERNAL_API_HOST=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
      [[ -z "$fido2_host" ]] && fido2_host="$(sudo awk -F= '/^DISCOVERY_FIDO2_SERVER_DOMAIN=/{sub("^[^=]*=",""); print; exit}' "$env_file" 2>/dev/null || true)"
    fi
    if [[ -z "$fido2_host" ]] && declare -F resolve_fido2_server_domain >/dev/null 2>&1; then
      fido2_host="$(resolve_fido2_server_domain 2>/dev/null || true)"
    fi

    for raw_entry in "$ext_host" "$int_host" "$fido2_host"; do
      normalized="$(normalize_host_without_scheme "$raw_entry")"
      normalized="${normalized%%:*}"
      [[ -n "$normalized" ]] || continue
      [[ "$normalized" == "localhost" || "$normalized" == "127.0.0.1" ]] && continue
      if [[ ! " ${hosts[*]} " =~ " ${normalized} " ]]; then
        hosts+=("$normalized")
      fi
    done
  fi

  local out="" i=0 h=""
  if (( ${#hosts[@]} > 0 )); then
    for h in "${hosts[@]}"; do
      out+="Security__Turnstile__AllowedHostnames__${i}=${h}"$'\n'
      i=$((i + 1))
    done
  fi
  printf '%s' "$out"
}

update_turnstile_environment_file() {
  local skip_load="${1:-0}"
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  if ! sudo test -f "$env_file"; then
    log "Arquivo $env_file nao encontrado. Pulando atualizacao de variaveis Turnstile da API."
    return 0
  fi

  if [[ "$skip_load" != "1" ]]; then
    load_existing_turnstile_defaults
  fi
  normalize_turnstile_settings

  local turnstile_hostname_lines
  turnstile_hostname_lines="$(build_turnstile_allowed_hostnames_lines)"
  [[ -n "$turnstile_hostname_lines" ]] && turnstile_hostname_lines+=$'\n'

  local old_umask; old_umask="$(umask)"
  umask 077
  local tmp_file; tmp_file="$(mktemp)"
  umask "$old_umask"
  trap 'rm -f "${tmp_file:-}" 2>/dev/null || true' RETURN

  if ! sudo awk '!/^TURNSTILE_/ && !/^Security__Turnstile__/ && !/^# ── Cloudflare Turnstile \(CAPTCHA no login\)/' "$env_file" > "$tmp_file"; then
    rm -f "$tmp_file" 2>/dev/null || true
    fail "Falha ao filtrar $env_file durante atualizacao do Turnstile."
  fi

  cat >> "$tmp_file" <<EOF
# ── Cloudflare Turnstile (CAPTCHA no login) ────────────────────────────────
TURNSTILE_ENABLED=${TURNSTILE_ENABLED:-0}
TURNSTILE_SITE_KEY=${TURNSTILE_SITE_KEY:-}
TURNSTILE_SECRET_KEY=${TURNSTILE_SECRET_KEY:-}
TURNSTILE_ALLOWED_HOSTNAMES=${TURNSTILE_ALLOWED_HOSTNAMES:-}
Security__Turnstile__Enabled=$( [[ "${TURNSTILE_ENABLED:-0}" == "1" ]] && echo true || echo false )
Security__Turnstile__SiteKey=${TURNSTILE_SITE_KEY:-}
Security__Turnstile__SecretKey=${TURNSTILE_SECRET_KEY:-}
${turnstile_hostname_lines}Security__Turnstile__ExpectedAction=login
EOF

  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
  log "Variaveis Cloudflare Turnstile atualizadas no $env_file"
}
# Persiste as variaveis do object storage no discovery.env (modo UPDATE).
# Segue o padrao do update_remote_access_environment_file: filtra as linhas do
# bloco e reescreve, para nao duplicar chaves a cada execucao.
update_object_storage_environment_file() {
  local env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  if ! sudo test -f "$env_file"; then
    log "Arquivo $env_file nao encontrado. Pulando atualizacao das variaveis de storage."; return
  fi

  # Sem carregar o que ja esta no env o modo viraria "skip" e o bloco seria
  # reescrito apagando a configuracao existente.
  load_existing_object_storage_defaults
  normalize_object_storage_settings

  # Filtra o bloco anterior pelo par de marcadores (BEGIN/END) e, por
  # compatibilidade, tambem as chaves soltas e o cabecalho de comentario das
  # versoes antigas (que acumulava comentario a cada update). Isso deixa o
  # arquivo regenerado estavel: se nada mudou, o cmp abaixo detecta e nao
  # regrava.
  local old_umask; old_umask="$(umask)"
  umask 077
  local tmp_file; tmp_file="$(mktemp)"
  umask "$old_umask"
  trap 'rm -f "${tmp_file:-}" 2>/dev/null || true' RETURN

  if ! sudo awk '
    /^# >>> DISCOVERY_OBJECT_STORAGE_BEGIN/ { in_block=1; next }
    /^# <<< DISCOVERY_OBJECT_STORAGE_END/   { in_block=0; next }
    in_block { next }
    /^# ── Object storage/ { in_legacy_comments=1; next }
    in_legacy_comments { if ($0 ~ /^#/) next; in_legacy_comments=0 }
    /^DISCOVERY_OBJECT_STORAGE_/ || /^RUSTFS_/ || /^ObjectStorage__/ { next }
    { print }
  ' "$env_file" > "$tmp_file"; then
    rm -f "$tmp_file" 2>/dev/null || true
    fail "Falha ao filtrar $env_file durante atualizacao de object storage."
  fi

  cat >> "$tmp_file" <<EOF
# >>> DISCOVERY_OBJECT_STORAGE_BEGIN
# ── Object storage (anexos/prints) ────────────────────────────────────────
# DISCOVERY_OBJECT_STORAGE_MODE: rustfs (instalado nesta maquina), external
# (S3-compativel externo) ou skip. O endpoint guardado no banco e apenas
# host[:porta]; o caminho do bucket e publicado pelo nginx no mesmo host.
DISCOVERY_OBJECT_STORAGE_MODE=${DISCOVERY_OBJECT_STORAGE_MODE:-skip}
DISCOVERY_OBJECT_STORAGE_BUCKET=${DISCOVERY_OBJECT_STORAGE_BUCKET:-discovery-files}
DISCOVERY_OBJECT_STORAGE_ENDPOINT=${DISCOVERY_OBJECT_STORAGE_ENDPOINT:-}
DISCOVERY_OBJECT_STORAGE_REGION=${DISCOVERY_OBJECT_STORAGE_REGION:-us-east-1}
DISCOVERY_OBJECT_STORAGE_ACCESS_KEY=${DISCOVERY_OBJECT_STORAGE_ACCESS_KEY:-}
DISCOVERY_OBJECT_STORAGE_SECRET_KEY=${DISCOVERY_OBJECT_STORAGE_SECRET_KEY:-}
DISCOVERY_OBJECT_STORAGE_USE_PATH_STYLE=${DISCOVERY_OBJECT_STORAGE_USE_PATH_STYLE:-true}
DISCOVERY_OBJECT_STORAGE_SSL_VERIFY=${DISCOVERY_OBJECT_STORAGE_SSL_VERIFY:-true}
DISCOVERY_OBJECT_STORAGE_URL_TTL_HOURS=${DISCOVERY_OBJECT_STORAGE_URL_TTL_HOURS:-24}
DISCOVERY_OBJECT_STORAGE_PORT=${DISCOVERY_OBJECT_STORAGE_PORT:-9000}
DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED=${DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED:-y}
DISCOVERY_OBJECT_STORAGE_MAX_UPLOAD=${DISCOVERY_OBJECT_STORAGE_MAX_UPLOAD:-64m}
RUSTFS_VERSION=${RUSTFS_VERSION:-1.0.1}
RUSTFS_ADDRESS=${RUSTFS_ADDRESS:-127.0.0.1:${DISCOVERY_OBJECT_STORAGE_PORT:-9000}}
RUSTFS_DATA_DIR=${RUSTFS_DATA_DIR:-/opt/rustfs/data}
# Modo interno (RustFS do servidor): o CLI --set-object-storage grava o flag no
# banco e a API usa os ObjectStorage__* abaixo. No modo interno o SERVIDOR opera
# por loopback e as URLs pre-assinadas sao assinadas com o endpoint publico (o
# host que o agent/navegador alcanca).
DISCOVERY_OBJECT_STORAGE_INTERNAL=$( [[ "${DISCOVERY_OBJECT_STORAGE_MODE:-skip}" == "rustfs" ]] && echo true || echo false )
ObjectStorage__Mode=$( [[ "${DISCOVERY_OBJECT_STORAGE_MODE:-skip}" == "rustfs" ]] && echo internal || echo database )
ObjectStorage__InternalEndpoint=http://127.0.0.1:${DISCOVERY_OBJECT_STORAGE_PORT:-9000}
ObjectStorage__PublicEndpoint=${DISCOVERY_OBJECT_STORAGE_ENDPOINT:-}
ObjectStorage__Bucket=${DISCOVERY_OBJECT_STORAGE_BUCKET:-discovery-files}
ObjectStorage__Region=${DISCOVERY_OBJECT_STORAGE_REGION:-us-east-1}
ObjectStorage__AccessKey=${DISCOVERY_OBJECT_STORAGE_ACCESS_KEY:-}
ObjectStorage__SecretKey=${DISCOVERY_OBJECT_STORAGE_SECRET_KEY:-}
ObjectStorage__UsePathStyle=${DISCOVERY_OBJECT_STORAGE_USE_PATH_STYLE:-true}
ObjectStorage__SslVerify=${DISCOVERY_OBJECT_STORAGE_SSL_VERIFY:-true}
ObjectStorage__UrlTtlHours=${DISCOVERY_OBJECT_STORAGE_URL_TTL_HOURS:-24}
# <<< DISCOVERY_OBJECT_STORAGE_END
EOF

  # Idempotencia: se o bloco gerado e byte-identico ao arquivo atual, nao
  # regrava (o update chama esta funcao em toda execucao). `cmp` e coreutils;
  # se faltar, cai no install normal. --force ignora a checagem.
  if [[ "${DISCOVERY_OBJECT_STORAGE_FORCE:-0}" != "1" ]] && sudo cmp -s "$tmp_file" "$env_file" 2>/dev/null; then
    rm -f "$tmp_file"
    log "Variaveis de object storage ja estao iguais em $env_file; mantendo sem regravar (use --force ou a opcao de manutencao para forcar)."
    return 0
  fi

  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
  if [[ "${DISCOVERY_OBJECT_STORAGE_FORCE:-0}" == "1" ]]; then
    log "Variaveis de object storage regravadas (--force) no $env_file"
  else
    log "Variaveis de object storage atualizadas no $env_file"
  fi
}

# Grava a configuracao do storage no banco via CLI da API
# (Discovery.Api --set-object-storage). Vantagens sobre SQL direto: o segredo e
# criptografado pelo SecretProtector (funciona com SecretEncryption on/off), os
# campos sao validados e o audit registra updated_by=installer.
configure_object_storage_in_database() {
  local mode="${DISCOVERY_OBJECT_STORAGE_MODE:-skip}"
  if [[ "$mode" == "skip" ]]; then
    log "Storage de objetos nao configurado (skip); nada a gravar no banco."
    return 0
  fi

  local api_env_file="${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}"
  local api_current="${DISCOVERY_API_CURRENT:-/opt/discovery-api/current}"
  if ! sudo -u discovery-api test -x "$api_current/Discovery.Api"; then
    fail "Binario da API nao encontrado em $api_current/Discovery.Api; rode publish_api antes."
  fi
  if ! sudo -u discovery-api test -r "$api_env_file"; then
    fail "Arquivo de ambiente da API inacessivel: $api_env_file"
  fi

  local flags="--set-object-storage"
  if [[ "${DISCOVERY_OBJECT_STORAGE_TEST:-1}" != "0" ]]; then
    flags="--set-object-storage --test-object-storage"
  fi
  if [[ "${DISCOVERY_OBJECT_STORAGE_FORCE:-0}" == "1" ]]; then
    flags="$flags --force"
  fi

  if [[ "${DISCOVERY_OBJECT_STORAGE_FORCE:-0}" == "1" ]]; then
    log "Regravando a configuracao do object storage no banco (CLI da API, --force)"
  else
    log "Sincronizando a configuracao do object storage no banco (CLI da API; so grava se mudou)"
  fi
  local output
  if ! output="$(sudo -u discovery-api env \
      DISCOVERY_API_MAINTENANCE_ENV_FILE="$api_env_file" \
      DISCOVERY_API_MAINTENANCE_CURRENT="$api_current" \
      DISCOVERY_API_MAINTENANCE_FLAGS="$flags" \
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
        ./Discovery.Api $DISCOVERY_API_MAINTENANCE_FLAGS
      ' 2>&1)"; then
    fail "Falha ao configurar o object storage:\n${output}"
  fi
  printf '%s\n' "$output"
}

update_nats_environment_file() {
  local env_file="/etc/discovery-api/discovery.env"
  if ! sudo test -f "$env_file"; then
    log "Arquivo $env_file nao encontrado. Pulando atualizacao de variaveis NATS da API."; return
  fi

  log "Atualizando variaveis NATS no /etc/discovery-api/discovery.env"
  local old_umask; old_umask="$(umask)"
  umask 077
  local tmp_file; tmp_file="$(mktemp)"
  umask "$old_umask"
  trap 'rm -f "${tmp_file:-}" 2>/dev/null || true' RETURN

  if ! sudo awk '
    !/^Nats__Url=/ &&
    !/^Nats__AuthUser=/ &&
    !/^Nats__AuthPassword=/ &&
    !/^Nats__ServerHostExternal=/ &&
    !/^Nats__ServerHostInternal=/ &&
    !/^Nats__UseWssExternal=/ &&
    !/^Nats__WebSocketExternalUrl=/ &&
    !/^Nats__AuthCallout__Enabled=/ &&
    !/^Nats__AuthCallout__Subject=/ &&
    !/^Nats__AccountSeed=/ &&
    !/^Nats__XKeySeed=/ &&
    !/^Nats__AccountPublicKey=/ &&
    !/^Nats__XKeyPublicKey=/ &&
    !/^NATS_JS_ENABLED=/ &&
    !/^NATS_JS_STORE_DIR=/ &&
    !/^NATS_JS_MAX_MEMORY_STORE=/ &&
    !/^NATS_JS_MAX_FILE_STORE=/ &&
    !/^NATS_JS_FANOUT_STREAM_ENABLED=/ &&
    !/^NATS_JS_FANOUT_STREAM_NAME=/ &&
    !/^NATS_JS_FANOUT_STREAM_SUBJECTS=/ &&
    !/^NATS_JS_FANOUT_STREAM_MAX_AGE=/ &&
    !/^NATS_JS_FANOUT_STREAM_MAX_BYTES=/ &&
    !/^NATS_JS_FANOUT_STREAM_DUPE_WINDOW=/ &&
    !/^Nats__FanoutStream__/ &&
    !/^NATS_WS_PORT=/ &&
    !/^NATS_WS_HOST=/ &&
    !/^NATS_WS_TLS_ENABLED=/
  ' "$env_file" > "$tmp_file"; then
    rm -f "$tmp_file" 2>/dev/null || true
    fail "Falha ao filtrar $env_file durante atualizacao NATS."
  fi

  local nats_server_external_host
  nats_server_external_host="$(normalize_host_without_scheme "${NATS_SERVER_HOST_EXTERNAL:-${EXTERNAL_API_HOST:-${INTERNAL_API_HOST:-}}}")"
  # URL WSS externa devolvida aos viewers (ver NatsWebSocketUrlNormalizer.Resolve).
  local nats_ws_external_url="${NATS_WEBSOCKET_EXTERNAL_URL:-}"
  if [[ -z "$nats_ws_external_url" && "${NATS_USE_WSS_EXTERNAL:-false}" == "true" && -n "$nats_server_external_host" ]]; then
    nats_ws_external_url="wss://${nats_server_external_host}/nats/"
  fi
  local callout_subject
  callout_subject="$(printf '%s' "${NATS_AUTH_CALLOUT_SUBJECT:-\$SYS.REQ.USER.AUTH}" | sed -E 's/\\+\$/$/g')"
  local fanout_subject_lines; fanout_subject_lines="$(build_fanout_subject_lines)"
  # O command substitution remove o \n final: sem re-adicionar, o ultimo
  # Subjects__N cola na linha seguinte (Nats__FanoutStream__MaxAge=...),
  # corrompendo o subject e perdendo o MaxAge no discovery.env.
  [[ -n "$fanout_subject_lines" ]] && fanout_subject_lines+=$'\n'

  local nats_server_public_key="${NATS_SERVER_PUBLIC_KEY:-}"
  if [[ -z "$nats_server_public_key" ]]; then
    nats_server_public_key="$(curl -fsS --max-time 2 http://127.0.0.1:8222/varz 2>/dev/null \
      | sed -n 's/.*"server_id"[[:space:]]*:[[:space:]]*"\([N][A-Z2-7]\{55\}\)".*/\1/p' | head -n 1 || true)"
  fi
  if [[ -z "$nats_server_public_key" ]] && sudo test -f /etc/discovery-api/discovery.env; then
    nats_server_public_key="$(sudo awk -F= '/^Nats__ServerPublicKey=/{sub("^[^=]*=",""); print; exit}' /etc/discovery-api/discovery.env 2>/dev/null || true)"
  fi

  cat >> "$tmp_file" <<EOF
# Credenciais ficam em Nats__AuthUser/Nats__AuthPassword — nunca na URL.
Nats__Url=nats://127.0.0.1:4222
Nats__AuthUser=${NATS_AUTH_USER:-}
Nats__AuthPassword=${NATS_AUTH_PASSWORD:-}
Nats__ServerHostExternal=${nats_server_external_host}
Nats__ServerHostInternal=${NATS_SERVER_HOST_INTERNAL:-127.0.0.1}
Nats__UseWssExternal=${NATS_USE_WSS_EXTERNAL:-false}
# Vazio = a API deriva wss://<host externo>/nats/ (NatsWebSocketUrlNormalizer).
Nats__WebSocketExternalUrl=${nats_ws_external_url}
Nats__AuthCallout__Enabled=$( [[ "${NATS_AUTH_CALLOUT_ENABLED:-0}" == "1" ]] && echo true || echo false )
Nats__AuthCallout__Subject=${callout_subject}
Nats__AccountSeed=${NATS_ACCOUNT_SEED:-}
Nats__XKeySeed=${NATS_XKEY_SEED:-}
Nats__AccountPublicKey=${NATS_ACCOUNT_PUBLIC_KEY:-}
Nats__XKeyPublicKey=${NATS_XKEY_PUBLIC_KEY:-}
Nats__ServerPublicKey=${nats_server_public_key:-}
NATS_JS_ENABLED=${NATS_JS_ENABLED:-1}
NATS_JS_STORE_DIR=${NATS_JS_STORE_DIR:-${DISCOVERY_OPS_DIR:-/opt/discovery-ops}/nats/jetstream}
NATS_JS_MAX_MEMORY_STORE=${NATS_JS_MAX_MEMORY_STORE:-64M}
NATS_JS_MAX_FILE_STORE=${NATS_JS_MAX_FILE_STORE:-1024M}
NATS_JS_FANOUT_STREAM_ENABLED=${NATS_JS_FANOUT_STREAM_ENABLED:-1}
NATS_JS_FANOUT_STREAM_NAME=${NATS_JS_FANOUT_STREAM_NAME:-DISCOVERY_FANOUT_COMMANDS}
NATS_JS_FANOUT_STREAM_SUBJECTS=${NATS_JS_FANOUT_STREAM_SUBJECTS:-tenant.*.site.*.agents.command,tenant.*.agents.command}
NATS_JS_FANOUT_STREAM_MAX_AGE=${NATS_JS_FANOUT_STREAM_MAX_AGE:-24h}
NATS_JS_FANOUT_STREAM_MAX_BYTES=${NATS_JS_FANOUT_STREAM_MAX_BYTES:-33554432}
NATS_JS_FANOUT_STREAM_DUPE_WINDOW=${NATS_JS_FANOUT_STREAM_DUPE_WINDOW:-2m}
# Lado da API: a API atualiza o stream de fan-out no startup.
Nats__FanoutStream__Enabled=$( [[ "${NATS_JS_FANOUT_STREAM_ENABLED:-1}" == "1" || "${NATS_JS_FANOUT_STREAM_ENABLED:-1}" == "true" ]] && echo true || echo false )
Nats__FanoutStream__Name=${NATS_JS_FANOUT_STREAM_NAME:-DISCOVERY_FANOUT_COMMANDS}
${fanout_subject_lines}Nats__FanoutStream__MaxAge=${NATS_JS_FANOUT_STREAM_MAX_AGE:-24h}
Nats__FanoutStream__MaxBytes=${NATS_JS_FANOUT_STREAM_MAX_BYTES:-33554432}
Nats__FanoutStream__DuplicateWindow=${NATS_JS_FANOUT_STREAM_DUPE_WINDOW:-2m}
NATS_WS_PORT=${NATS_WS_PORT:-8081}
NATS_WS_HOST=${NATS_WS_HOST:-127.0.0.1}
NATS_WS_TLS_ENABLED=${NATS_WS_TLS_ENABLED:-false}
EOF

  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
}

sanitize_nats_callout_subject_in_env() {
  local env_file="${1:-${DISCOVERY_ENV_FILE:-/etc/discovery-api/discovery.env}}"
  local run_cmd=()
  if [[ ! -w "$env_file" ]] && command -v sudo >/dev/null 2>&1; then
    run_cmd=(sudo)
  fi
  "${run_cmd[@]}" test -f "$env_file" || return 0
  if "${run_cmd[@]}" grep -Eq '^Nats__AuthCallout__Subject=.*\\\$' "$env_file" 2>/dev/null; then
    log "Corrigindo escape indevido em Nats__AuthCallout__Subject no ${env_file}"
    "${run_cmd[@]}" sed -i -E '/^Nats__AuthCallout__Subject=/ s/\\+\$/$/g' "$env_file"
  fi
}

update_site_realtime_environment_file() {
  local env_file="/etc/discovery-api/discovery.env"
  sudo test -f "$env_file" || return 0

  local tmp_file; tmp_file="$(mktemp)"
  sudo awk '
    !/^DISCOVERY_SITE_REALTIME_PROVIDER=/ &&
    !/^DISCOVERY_SITE_NATS_ENABLED=/ &&
    !/^DISCOVERY_SITE_NATS_URL=/ &&
    !/^DISCOVERY_SITE_NATS_AUTH_MODE=/ &&
    !/^DISCOVERY_SITE_AGENT_OFFLINE_FALLBACK_MS=/ &&
    !/^NATS_WS_PORT=/ &&
    !/^NATS_WS_HOST=/ &&
    !/^NATS_WS_TLS_ENABLED=/
  ' "$env_file" > "$tmp_file"

  cat >> "$tmp_file" <<EOF
DISCOVERY_SITE_REALTIME_PROVIDER=${DISCOVERY_SITE_REALTIME_PROVIDER}
DISCOVERY_SITE_NATS_ENABLED=${DISCOVERY_SITE_NATS_ENABLED}
DISCOVERY_SITE_NATS_URL=${DISCOVERY_SITE_NATS_URL}
DISCOVERY_SITE_NATS_AUTH_MODE=${DISCOVERY_SITE_NATS_AUTH_MODE:-jwt_credentials}
DISCOVERY_SITE_AGENT_OFFLINE_FALLBACK_MS=${DISCOVERY_SITE_AGENT_OFFLINE_FALLBACK_MS:-60000}
NATS_WS_PORT=${NATS_WS_PORT:-8081}
NATS_WS_HOST=${NATS_WS_HOST:-127.0.0.1}
NATS_WS_TLS_ENABLED=${NATS_WS_TLS_ENABLED:-false}
EOF

  sudo install -m 640 -o root -g discovery-api "$tmp_file" "$env_file"
  rm -f "$tmp_file"
}

# ── Summary ────────────────────────────────────────────────────────────────

show_summary() {
  log "Instalacao concluida"
  local internal_portal_host="" internal_portal_url="" primary_portal_host="" primary_portal_url=""

  internal_portal_host="$(resolve_internal_portal_domain)"
  internal_portal_url="$(build_portal_access_url "$internal_portal_host")"
  primary_portal_host="$(resolve_fido2_server_domain)"
  primary_portal_url="$(build_portal_access_url "$primary_portal_host")"

  echo
  echo "Resumo:"
  echo "- API base: $DISCOVERY_API_BASE"
  echo "- API current: $DISCOVERY_API_CURRENT"
  echo "- Site base: $DISCOVERY_SITE_BASE"
  echo "- Site current: $DISCOVERY_SITE_CURRENT"
  echo "- Agent source: $DISCOVERY_AGENT_SRC"
  echo "- Agent artifacts: $DISCOVERY_AGENT_ARTIFACTS"
  if [[ -n "${ADMIN_RECOVERY_LOGIN:-}" ]]; then echo "- Usuario administrador: $ADMIN_RECOVERY_LOGIN"
  elif [[ -n "${ADMIN_RECOVERY_OUTPUT:-}" ]]; then echo "- Usuario administrador: admin"
  else echo "- Usuario administrador: (nao gerado nesta execucao)"; fi
  echo "- Access mode: $ACCESS_MODE"
  if [[ "$ACCESS_MODE" == "internal" || "$ACCESS_MODE" == "hybrid" ]]; then
    echo "- Host interno: $INTERNAL_API_HOST"
    if [[ -n "$internal_portal_url" ]]; then echo "- Portal interno: $internal_portal_url"
    else echo "- Portal interno: https://$INTERNAL_API_HOST/"; fi
  fi
  if [[ "$ACCESS_MODE" == "external" || "$ACCESS_MODE" == "hybrid" ]]; then
    echo "- Host externo: $EXTERNAL_API_HOST"
    echo "- Portal externo: https://$EXTERNAL_API_HOST/"
  fi
  if [[ -n "$primary_portal_host" ]]; then echo "- Hostname MFA/portal: $primary_portal_host"; fi
  echo "- TLS: ${TLS_CERT_PROVIDER:-self-signed}"
  if [[ "$(resolve_apply_system_updates_value)" == "1" ]]; then
    echo "- Update do SO: habilitado nos updates manuais (apt-get update + upgrade)"
  else
    echo "- Update do SO: desabilitado nos updates manuais (DISCOVERY_APPLY_SYSTEM_UPDATES=0)"
  fi
  local summary_storage_mode="${DISCOVERY_OBJECT_STORAGE_MODE:-skip}"
  if [[ "$summary_storage_mode" != "skip" ]]; then
    echo "- Storage de objetos: ${summary_storage_mode}"
    [[ -n "${DISCOVERY_OBJECT_STORAGE_ENDPOINT:-}" ]] && echo "- Storage endpoint: ${DISCOVERY_OBJECT_STORAGE_ENDPOINT}"
    [[ -n "${DISCOVERY_OBJECT_STORAGE_BUCKET:-}" ]] && echo "- Storage bucket: ${DISCOVERY_OBJECT_STORAGE_BUCKET}"
    if [[ "$summary_storage_mode" == "rustfs" ]]; then
      echo "- RustFS: versao ${RUSTFS_VERSION:-} | servico rustfs | dados em ${RUSTFS_DATA_DIR:-/opt/rustfs/data}"
      if [[ "${DISCOVERY_OBJECT_STORAGE_NGINX_ENABLED:-y}" == "y" ]]; then
        echo "- Storage publicado no nginx: /${DISCOVERY_OBJECT_STORAGE_BUCKET:-}/ (mesmo host do portal, URLs pre-assinadas)"
      fi
    fi
  else
    echo "- Storage de objetos: nao configurado (ajuste pelo console ou por Discovery.Api --set-object-storage)"
  fi
  echo

  print_selected_configuration_summary
  echo

  if [[ -n "${ADMIN_RECOVERY_OUTPUT:-}" || -n "${ADMIN_RECOVERY_PASSWORD:-}" ]]; then
    echo "========================================"
    echo " CREDENCIAIS DE PRIMEIRO ACESSO"
    echo "----------------------------------------"
    # Senha em linha propria, sem indentacao e entre marcadores: o operador
    # copia exatamente o conteudo, sem espaco acidental (bug 2026-11-21 —
    # a versao com espaco a esquerda causava "Credenciais invalidas").
    if [[ -n "${ADMIN_RECOVERY_PASSWORD:-}" ]]; then
      printf "%s\n" "$ADMIN_RECOVERY_PASSWORD"
    fi
    echo "$ADMIN_RECOVERY_OUTPUT"
    echo "----------------------------------------"
    echo "Guarde a senha temporaria com seguranca."
    echo "Obrigatorio alterar login + senha no primeiro acesso."
    echo "========================================"
    echo
  fi

  echo "Verificacoes recomendadas:"
  echo "1) sudo systemctl status discovery-api --no-pager"
  echo "2) sudo systemctl status nginx --no-pager"
  echo "3) sudo systemctl status nats-server --no-pager"
  echo "4) sudo systemctl status postgresql --no-pager"
  echo "5) curl -k https://127.0.0.1/"
  if [[ "${OPENAPI_ENABLED:-0}" == "1" ]]; then echo "6) curl -k https://127.0.0.1/openapi/v1.json"
  else echo "6) sudo ss -ltnp '( sport = :8080 )'"; fi
}
