#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
REPO_ROOT=$(cd -- "$SCRIPT_DIR/.." && pwd)
COMPOSE_FILE="$REPO_ROOT/compose.prod.yml"
GATEWAY_COMPOSE_FILE="$REPO_ROOT/deploy/compose.gateway.yml"
CLASSROOM_PUBLIC_IP=8.148.185.99
ENV_FILE=${DATAFORGE_ENV_FILE:-/etc/dataforge/dataforge.env}

die() {
  echo "错误：$*" >&2
  exit 1
}

require_command() {
  command -v "$1" >/dev/null 2>&1 || die "缺少命令：$1"
}

load_environment() {
  [[ -f "$ENV_FILE" ]] || die "生产配置不存在：$ENV_FILE"
  # 配置文件由管理员维护，格式与 deploy/prod.env.example 一致。
  set -a
  # shellcheck disable=SC1090
  source "$ENV_FILE"
  set +a

  : "${POSTGRES_DB:?POSTGRES_DB 未配置}"
  : "${POSTGRES_USER:?POSTGRES_USER 未配置}"
  : "${POSTGRES_PASSWORD:?POSTGRES_PASSWORD 未配置}"
  : "${DATAFORGE_POSTGRES_DIR:?DATAFORGE_POSTGRES_DIR 未配置}"
  : "${DATAFORGE_RUNTIME_DIR_HOST:?DATAFORGE_RUNTIME_DIR_HOST 未配置}"
  : "${DATAFORGE_BACKUP_DIR:?DATAFORGE_BACKUP_DIR 未配置}"
  : "${DATAFORGE_MIGRATION_DIR:?DATAFORGE_MIGRATION_DIR 未配置}"
  : "${DATAFORGE_SECRET:?DATAFORGE_SECRET 未配置}"
  : "${ADMIN_USERNAME:?ADMIN_USERNAME 未配置}"
  : "${ADMIN_PASSWORD:?ADMIN_PASSWORD 未配置}"
  : "${INVITE_CODE:?INVITE_CODE 未配置}"

  PUBLIC_PORT=${PUBLIC_PORT:-8080}
  DATAFORGE_IMAGE_TAG=${DATAFORGE_IMAGE_TAG:-local}
  DATAFORGE_IMAGE_SOURCE=${DATAFORGE_IMAGE_SOURCE:-build}
  CSP_SIM_ENABLED=${CSP_SIM_ENABLED:-false}
  CSP_SIM_WORKER_SECRET=${CSP_SIM_WORKER_SECRET:-}
  if [[ "$CSP_SIM_ENABLED" == true ]]; then
    [[ ${#CSP_SIM_WORKER_SECRET} -ge 24 ]] || die "CSP_SIM_WORKER_SECRET 至少需要24字符"
  fi
  STATE_FILE=${DATAFORGE_STATE_FILE:-/srv/dataforge/deployed_commit}
  case "$DATAFORGE_IMAGE_SOURCE" in
    build) ;;
    registry)
      : "${DATAFORGE_REGISTRY_PREFIX:?registry 模式必须配置 DATAFORGE_REGISTRY_PREFIX}"
      : "${DATAFORGE_POSTGRES_IMAGE:?registry 模式必须配置 DATAFORGE_POSTGRES_IMAGE}"
      [[ "$DATAFORGE_REGISTRY_PREFIX" != http://* && "$DATAFORGE_REGISTRY_PREFIX" != https://* ]] ||
        die "DATAFORGE_REGISTRY_PREFIX 不能包含 http:// 或 https://"
      [[ "$DATAFORGE_REGISTRY_PREFIX" == */ ]] ||
        die "DATAFORGE_REGISTRY_PREFIX 必须以 / 结尾"
      [[ "$DATAFORGE_POSTGRES_IMAGE" == "$DATAFORGE_REGISTRY_PREFIX"* ]] ||
        die "registry 模式下 DATAFORGE_POSTGRES_IMAGE 必须位于 DATAFORGE_REGISTRY_PREFIX 下"
      ;;
    *) die "DATAFORGE_IMAGE_SOURCE 仅允许 build 或 registry" ;;
  esac
  validate_path "$DATAFORGE_POSTGRES_DIR"
  validate_path "$DATAFORGE_RUNTIME_DIR_HOST"
  validate_path "$DATAFORGE_BACKUP_DIR"
  validate_path "$DATAFORGE_MIGRATION_DIR"
  validate_path "$(dirname "$STATE_FILE")"
}

validate_path() {
  local path=$1
  [[ "$path" = /* ]] || die "生产目录必须是绝对路径：$path"
  [[ "$path" != "/" ]] || die "生产目录不能是根目录"
  [[ "$path" != "$REPO_ROOT" && "$path" != "$REPO_ROOT/"* ]] ||
    die "生产数据目录不能放在 Git 仓库中：$path"
}

prepare_directories() {
  mkdir -p -- "$DATAFORGE_POSTGRES_DIR" "$DATAFORGE_RUNTIME_DIR_HOST" \
    "$DATAFORGE_BACKUP_DIR" "$DATAFORGE_MIGRATION_DIR" "$(dirname "$STATE_FILE")"
  if [[ ${EUID:-$(id -u)} -eq 0 ]]; then
    chown -R 10001:10001 "$DATAFORGE_RUNTIME_DIR_HOST"
  fi
}

ensure_execution_secret() {
  if [[ -z ${DATAFORGE_EXECUTION_SECRET:-} ]]; then
    [[ -w "$ENV_FILE" ]] || die "请给 $ENV_FILE 写入 DATAFORGE_EXECUTION_SECRET（至少24个随机字符）"
    require_command od
    require_command head
    require_command tr
    DATAFORGE_EXECUTION_SECRET=$(head -c 32 /dev/urandom | od -An -tx1 | tr -d ' \n')
    [[ ${#DATAFORGE_EXECUTION_SECRET} -eq 64 ]] || die "无法生成隔离执行密钥"
    (umask 077; printf '\nDATAFORGE_EXECUTION_SECRET=%s\n' "$DATAFORGE_EXECUTION_SECRET" >> "$ENV_FILE")
    chmod 600 "$ENV_FILE"
    export DATAFORGE_EXECUTION_SECRET
    echo "已为隔离执行服务生成独立密钥并保存到生产配置。"
  fi
  [[ "$DATAFORGE_EXECUTION_SECRET" =~ ^[A-Za-z0-9_-]{24,128}$ && "$DATAFORGE_EXECUTION_SECRET" != CHANGE_ME* ]] ||
    die "DATAFORGE_EXECUTION_SECRET 需要24～128位字母、数字、下划线或连字符，不能使用示例占位值"
}

compose() {
  local files=(-f "$COMPOSE_FILE")
  if [[ -n ${DATAFORGE_GATEWAY_HOST:-} && -f "$GATEWAY_COMPOSE_FILE" ]]; then
    files+=(-f "$GATEWAY_COMPOSE_FILE")
  fi
  docker compose --env-file "$ENV_FILE" "${files[@]}" "$@"
}

compose_tagged() {
  local tag=$1
  shift
  DATAFORGE_IMAGE_TAG="$tag" compose "$@"
}

ipv4() {
  local octet octets
  [[ $1 =~ ^(0|[1-9][0-9]{0,2})(\.(0|[1-9][0-9]{0,2})){3}$ ]] || return 1
  IFS=. read -r -a octets <<< "$1"
  for octet in "${octets[@]}"; do (( octet <= 255 )) || return 1; done
}

detect_classroom_gateway() {
  local metadata=http://100.100.100.200/latest token path address known=false
  if command -v ip >/dev/null 2>&1 && [[ -n $(ip -4 -o addr show to "$CLASSROOM_PUBLIC_IP/32" 2>/dev/null) ]]; then
    printf '%s\n' "$CLASSROOM_PUBLIC_IP"
    return
  fi
  token=$(curl -q --fail --silent --noproxy '*' --max-time 3 --request PUT \
    --header 'X-aliyun-ecs-metadata-token-ttl-seconds: 30' "$metadata/api/token") || return 1
  [[ -n "$token" ]] || return 1
  for path in eipv4 public-ipv4; do
    address=$(curl -q --fail --silent --noproxy '*' --max-time 3 --header @- \
      "$metadata/meta-data/$path" <<< "X-aliyun-ecs-metadata-token: $token") || continue
    ipv4 "$address" || continue
    if [[ "$address" == "$CLASSROOM_PUBLIC_IP" ]]; then
      printf '%s\n' "$address"
      return
    fi
    known=true
  done
  [[ "$known" == true ]]
}

gateway_containers() {
  docker ps --filter "label=com.docker.compose.project=${COMPOSE_PROJECT_NAME:-dataforge}" \
    --filter 'label=com.docker.compose.service=gateway' "$@"
}

running_gateway_host() {
  gateway_containers --format '{{.Label "cn.datacraft.gateway.host"}}'
}

configure_gateway() {
  local pinned=$1 previous=$2 host=${DATAFORGE_MANAGED_HTTPS_HOST:-}
  if [[ -z "$host" ]]; then
    if [[ -n ${DATAFORGE_PUBLIC_HTTPS_ORIGIN:-} ]]; then
      echo "沿用配置中的外部 HTTPS 入口，不启动内置网关。"
    elif [[ -n "$pinned" ]]; then
      host=$(detect_classroom_gateway) ||
        die "无法确认本机公网地址是否为 $CLASSROOM_PUBLIC_IP，未启用 HTTPS 443。请核对 ECS 实例元数据或管理配置；旧服务仍在运行。"
      if [[ -z "$host" ]]; then echo "本机公网地址与课堂地址不符，沿用现有 HTTP 部署方式。"; fi
    else
      host=$previous
    fi
  elif [[ "$host" == off ]]; then
    host=''
    echo "已按配置停用内置 HTTPS 网关。"
  fi
  if [[ -n "$host" ]]; then
    ipv4 "$host" || die "DATAFORGE_MANAGED_HTTPS_HOST 必须是 IPv4 地址或 off"
    [[ "$PUBLIC_PORT" != 443 ]] || die 'HTTP 入口端口不能与 HTTPS 443 相同'
    echo "HTTPS 网关目标：https://$host，保留 HTTP $PUBLIC_PORT 公共入口。"
  fi
  export DATAFORGE_GATEWAY_HOST="$host"
}

prepare_gateway() {
  [[ -n ${DATAFORGE_GATEWAY_HOST:-} ]] || return 0
  local image="${DATAFORGE_REGISTRY_PREFIX:-}dataforge:$1"
  docker run --rm --network none --read-only --tmpfs /tmp --entrypoint /usr/local/bin/caddy \
    -e "DATAFORGE_GATEWAY_HOST=$DATAFORGE_GATEWAY_HOST" -e "DATAFORGE_GATEWAY_HTTP_PORT=$PUBLIC_PORT" \
    -e XDG_DATA_HOME=/tmp -e XDG_CONFIG_HOME=/tmp "$image" \
    adapt --config /etc/dataforge/Caddyfile --adapter caddyfile --validate >/dev/null
}

check_gateway_configuration() {
  [[ -n ${DATAFORGE_GATEWAY_HOST:-} ]] || return 0
  compose config --quiet || die 'HTTPS 网关需要支持 !reset 的 Docker Compose v2'
  if [[ -z "$1" ]] && command -v ss >/dev/null 2>&1 && [[ -n $(ss -H -ltn 'sport = :443' 2>/dev/null) ]]; then
    die '宿主机已有服务监听 443，旧服务仍在运行。请在服务器控制台核对端口归属。'
  fi
}

stop_gateway() {
  local running
  running=$(gateway_containers --quiet) || return 1
  [[ -n "$running" ]] || return 0
  local ids
  readarray -t ids <<< "$running"
  docker stop "${ids[@]}" >/dev/null
}

start_gateway() {
  [[ -n ${DATAFORGE_GATEWAY_HOST:-} ]] || return 0
  compose_tagged "$1" up -d --no-build --pull never --no-deps gateway
}

wait_for_gateway() {
  local host=${DATAFORGE_GATEWAY_HOST:-}
  [[ -n "$host" ]] || return 0
  local public="http://127.0.0.1:$PUBLIC_PORT" secure="https://$host" attempts=45 code phase='HTTP 公共入口未返回健康状态'
  local options=(--silent --noproxy '*' --max-time 5)
  local connection=(--connect-to "$host:443:127.0.0.1:443")
  local probe=(-o /dev/null -w '%{http_code}' -H 'Content-Type: application/json' --data '{"version":"transport-check"}')
  echo "等待 443 上可验证的公开证书及网关健康检查。"
  while (( attempts > 0 )); do
    if curl "${options[@]}" --fail "$public/actuator/health" | grep '"status":"UP"' >/dev/null; then
      phase='HTTPS 健康检查未通过，请检查公网 443 是否允许 TLS-ALPN 签发，以及宿主机和云防火墙'
      if curl "${options[@]}" "${connection[@]}" --fail "$secure/actuator/health" | grep '"status":"UP"' >/dev/null; then
        phase='HTTP/HTTPS 转发隔离检查未通过'
        code=$(curl "${options[@]}" "${probe[@]}" -H 'X-Forwarded-Proto: https' "$public/api/classroom/device/heartbeat") || code=''
        if [[ "$code" == 403 ]]; then
          code=$(curl "${options[@]}" "${connection[@]}" "${probe[@]}" "$secure/api/classroom/device/heartbeat") || code=''
          if [[ "$code" == 401 ]]; then return 0; fi
        fi
      fi
    fi
    sleep 3
    attempts=$((attempts - 1))
  done
  echo "$phase。请在服务器控制台查看网关日志。" >&2
  return 1
}

uses_registry_images() {
  [[ "$DATAFORGE_IMAGE_SOURCE" == "registry" ]]
}

compose_has_service() {
  local profile=$1 service=$2 services
  services=$(compose --profile "$profile" config --services) || die "无法读取 Compose 服务配置"
  # Consume the complete output; grep -q can SIGPIPE the Compose process under pipefail.
  grep -Fx -- "$service" <<< "$services" >/dev/null
}

prepare_release_images() {
  local tag=$1
  local services=(app csp-studio)
  if compose_has_service generation-build generation-runner; then
    services+=(generation-runner generation-sandbox-image)
  fi
  if [[ "$CSP_SIM_ENABLED" == true ]]; then
    services+=(csp-judge-worker csp-sandbox-image)
  fi
  if uses_registry_images; then
    echo "从私有镜像仓库拉取提交：$tag"
    compose_tagged "$tag" pull db "${services[@]}"
  else
    echo "在服务器构建提交：$tag"
    compose_tagged "$tag" build "${services[@]}"
  fi
}

cache_registry_images_with_local_tags() {
  local tag=$1
  local app_image="${DATAFORGE_REGISTRY_PREFIX}dataforge:${tag}"
  local csp_image="${DATAFORGE_REGISTRY_PREFIX}dataforge-csp-studio:${tag}"
  local historical_compose
  git -C "$REPO_ROOT" cat-file -e "${tag}^{commit}" 2>/dev/null ||
    die "本地 Git 仓库中不存在备份提交：$tag"
  historical_compose=$(git -C "$REPO_ROOT" show "${tag}:compose.prod.yml")
  docker pull "$app_image"
  docker tag "$app_image" "dataforge:${tag}"
  if [[ "$historical_compose" == *csp-studio* ]]; then
    docker pull "$csp_image"
    docker tag "$csp_image" "dataforge-csp-studio:${tag}"
  fi
  if [[ "$historical_compose" == *generation-runner* ]]; then
    docker pull "${DATAFORGE_REGISTRY_PREFIX}dataforge-generation-runner:${tag}"
    docker pull "${DATAFORGE_REGISTRY_PREFIX}dataforge-generation-sandbox:${tag}"
    docker tag "${DATAFORGE_REGISTRY_PREFIX}dataforge-generation-runner:${tag}" "dataforge-generation-runner:${tag}"
    docker tag "${DATAFORGE_REGISTRY_PREFIX}dataforge-generation-sandbox:${tag}" "dataforge-generation-sandbox:${tag}"
  fi
  docker pull "$DATAFORGE_POSTGRES_IMAGE"
  docker tag "$DATAFORGE_POSTGRES_IMAGE" "postgres:17.10-bookworm"
}

start_database() {
  if uses_registry_images; then
    compose up -d --no-build --pull never db
  else
    compose up -d db
  fi
}

start_tagged_service() {
  local tag=$1
  local service=$2
  compose_tagged "$tag" up -d --no-build --pull never "$service"
}

start_optional_judge() {
  local tag=$1
  if [[ "$CSP_SIM_ENABLED" == true ]] && compose_has_service csp-sim csp-judge-worker; then
    compose_tagged "$tag" --profile csp-sim up -d --no-build --pull never --no-deps csp-judge-worker
  fi
}

stop_optional_judge() {
  if compose_has_service csp-sim csp-judge-worker; then
    compose --profile csp-sim stop csp-judge-worker >/dev/null 2>&1 || true
  fi
}

wait_for_database() {
  local attempts=60
  while (( attempts > 0 )); do
    if compose exec -T db pg_isready -U "$POSTGRES_USER" -d "$POSTGRES_DB" >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
    attempts=$((attempts - 1))
  done
  die "PostgreSQL 未在规定时间内就绪"
}

wait_for_application() {
  local attempts=60
  while (( attempts > 0 )); do
    if application_health | grep '"status":"UP"' >/dev/null; then
      return 0
    fi
    sleep 2
    attempts=$((attempts - 1))
  done
  return 1
}

application_health() {
  local check=(curl --fail --silent --noproxy '*' --max-time 5)
  if [[ -n ${DATAFORGE_GATEWAY_HOST:-} ]]; then
    compose exec -T app "${check[@]}" http://127.0.0.1:8080/actuator/health
  else
    "${check[@]}" "http://127.0.0.1:${PUBLIC_PORT}/actuator/health"
  fi
}

wait_for_csp_studio() {
  local attempts=30
  while (( attempts > 0 )); do
    if compose exec -T csp-studio python -c \
      "import json,urllib.request; assert json.load(urllib.request.urlopen('http://127.0.0.1:8765/health', timeout=3))['status']=='UP'" \
      >/dev/null 2>&1; then
      return 0
    fi
    sleep 2
    attempts=$((attempts - 1))
  done
  return 1
}

compose_has_csp_studio() {
  compose_has_service generation-build csp-studio
}

database_has_schema() {
  local answer
  answer=$(compose exec -T -e PGPASSWORD="$POSTGRES_PASSWORD" db \
    psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atqc "SELECT to_regclass('public.user_accounts') IS NOT NULL")
  [[ "$answer" == "t" ]]
}

current_deployed_commit() {
  if [[ -f "$STATE_FILE" ]]; then
    tr -d '[:space:]' < "$STATE_FILE"
  else
    git -C "$REPO_ROOT" rev-parse HEAD
  fi
}

backup_database() {
  local backup_id=${1:-$(date -u +%Y%m%dT%H%M%SZ)}
  [[ "$backup_id" =~ ^[A-Za-z0-9._-]+$ ]] || die "备份编号包含非法字符"
  local destination="$DATAFORGE_BACKUP_DIR/$backup_id"
  [[ ! -e "$destination" ]] || die "备份已存在：$destination"
  mkdir -p -- "$destination" || return 1

  compose exec -T -e PGPASSWORD="$POSTGRES_PASSWORD" db \
    pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" --format=custom \
    > "$destination/database.dump" || return 1
  tar --exclude='*.partial' -czf "$destination/runtime.tar.gz" -C "$DATAFORGE_RUNTIME_DIR_HOST" . || return 1

  local deployed_commit flyway_version
  deployed_commit=$(current_deployed_commit)
  flyway_version=$(compose exec -T -e PGPASSWORD="$POSTGRES_PASSWORD" db \
    psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -Atqc \
    "SELECT COALESCE(MAX(version), 'none') FROM flyway_schema_history WHERE success" 2>/dev/null || echo none)
  {
    echo "backup_id=$backup_id"
    echo "created_at=$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    echo "git_commit=$deployed_commit"
    echo "image_tag=$deployed_commit"
    echo "flyway_version=$flyway_version"
  } > "$destination/manifest.env" || return 1
  (cd "$destination" && sha256sum database.dump runtime.tar.gz manifest.env > SHA256SUMS) || return 1
  touch "$DATAFORGE_RUNTIME_DIR_HOST/.backup-success" || return 1
  chmod 644 "$DATAFORGE_RUNTIME_DIR_HOST/.backup-success" || return 1
  echo "备份完成：$destination"
}

cleanup_old_backups() {
  [[ ${DATAFORGE_KEEP_OLD_BACKUPS:-false} == true ]] && return 0
  local candidate
  while IFS= read -r -d '' candidate; do
    [[ "$candidate" == "$DATAFORGE_BACKUP_DIR/"* ]] || die "拒绝清理意外路径：$candidate"
    rm -rf -- "$candidate"
  done < <(find "$DATAFORGE_BACKUP_DIR" -mindepth 1 -maxdepth 1 -type d -name '20*' -mtime +14 -print0)
}

deploy() {
  require_command git
  require_command curl
  [[ -z $(git -C "$REPO_ROOT" status --porcelain) ]] || die "Git 工作区有未提交改动，拒绝部署"
  local previous_commit next_commit previous_gateway pinned=${1:-}
  previous_commit=$(current_deployed_commit)

  if [[ -n "$pinned" ]]; then
    [[ "$pinned" =~ ^[0-9a-f]{40}$ && $(git -C "$REPO_ROOT" rev-parse HEAD) == "$pinned" ]] ||
      die "固定版本与服务器代码不一致，拒绝部署"
  else
    git -C "$REPO_ROOT" pull --ff-only
  fi
  previous_gateway=$(running_gateway_host) || die '无法读取当前网关状态'
  configure_gateway "$pinned" "$previous_gateway"
  check_gateway_configuration "$previous_gateway"
  ensure_execution_secret
  next_commit=$(git -C "$REPO_ROOT" rev-parse HEAD)
  prepare_release_images "$next_commit"
  prepare_gateway "$next_commit" || die 'HTTPS 网关镜像检查失败，旧服务仍在运行'
  start_database
  wait_for_database

  stop_optional_judge
  compose stop app csp-studio >/dev/null 2>&1 || true
  if backup_before_deploy "$pinned" \
      && { [[ -n ${DATAFORGE_GATEWAY_HOST:-} || -z "$previous_gateway" ]] || stop_gateway; } \
      && start_tagged_service "$next_commit" csp-studio \
      && wait_for_csp_studio \
      && start_tagged_service "$next_commit" generation-runner \
      && start_tagged_service "$next_commit" app \
      && wait_for_application \
      && start_gateway "$next_commit" \
      && wait_for_gateway \
      && start_optional_judge "$next_commit"; then
    printf '%s\n' "$next_commit" > "$STATE_FILE"
    cleanup_old_backups
    echo "部署成功：$next_commit"
    return 0
  fi

  echo "新版本启动失败，尝试恢复旧镜像：$previous_commit" >&2
  stop_optional_judge
  if [[ -z "$previous_gateway" && -n ${DATAFORGE_GATEWAY_HOST:-} ]]; then
    stop_gateway || true
  fi
  export DATAFORGE_GATEWAY_HOST="$previous_gateway"
  if uses_registry_images; then
    compose_tagged "$previous_commit" pull app || true
  fi
  # A failed backup occurs before replacements are started; resume the existing services.
  compose start csp-studio generation-runner || true
  # 首次引入 CSP 服务时，旧提交没有对应的 Python 镜像。旧版 Java 应用
  # 也不会访问该服务，因此保留当前 CSP 容器，仅恢复旧版 app 镜像。
  compose_tagged "$previous_commit" up -d --no-build --pull never --no-deps app || true
  start_gateway "$previous_commit" || true
  # Restart the existing judge container even if failure happened before its upgrade.
  if [[ "$CSP_SIM_ENABLED" == true ]]; then
    compose --profile csp-sim start csp-judge-worker || true
  fi
  wait_for_application || true
  wait_for_gateway || true
  die "部署失败。数据库若已执行不兼容迁移，请使用部署前备份执行 restore"
}

backup_before_deploy() {
  if database_has_schema; then
    backup_database "$(date -u +%Y%m%dT%H%M%SZ)-predeploy"
  elif [[ -n ${1:-} ]]; then
    echo "无法确认现有数据库结构，停止一键部署" >&2
    return 1
  fi
}

restore_backup() {
  local backup_id=${1:-}
  local confirmation=${2:-}
  [[ -n "$backup_id" && "$confirmation" == "--confirm" ]] ||
    die "用法：prod.sh restore <backup-id> --confirm"
  [[ "$backup_id" =~ ^[A-Za-z0-9._-]+$ ]] || die "备份编号包含非法字符"
  local source="$DATAFORGE_BACKUP_DIR/$backup_id"
  [[ -d "$source" ]] || die "备份不存在：$source"
  (cd "$source" && sha256sum -c SHA256SUMS)
  # shellcheck disable=SC1090
  source "$source/manifest.env"
  [[ -n ${git_commit:-} ]] || die "备份清单缺少 git_commit"
  [[ -z $(git -C "$REPO_ROOT" status --porcelain) ]] || die "Git 工作区有未提交改动，拒绝恢复"

  local previous_gateway
  previous_gateway=$(running_gateway_host) || die '无法读取当前网关状态'
  if git -C "$REPO_ROOT" cat-file -e "${git_commit}:deploy/compose.gateway.yml" 2>/dev/null; then
    configure_gateway '' "$previous_gateway"
    check_gateway_configuration "$previous_gateway"
  else
    export DATAFORGE_GATEWAY_HOST=''
  fi

  # 先确认目标版本镜像可用，再停止应用和恢复数据。额外的本地标签兼容
  # 尚未支持 DATAFORGE_REGISTRY_PREFIX 的历史 Compose 文件。
  if uses_registry_images; then
    cache_registry_images_with_local_tags "$git_commit"
    prepare_gateway "$git_commit" || die 'HTTPS 网关镜像检查失败，尚未恢复数据库'
  fi

  start_database
  wait_for_database
  stop_optional_judge
  compose stop app csp-studio >/dev/null 2>&1 || true
  if [[ -z ${DATAFORGE_GATEWAY_HOST:-} && -n "$previous_gateway" ]]; then stop_gateway; fi
  compose exec -T -e PGPASSWORD="$POSTGRES_PASSWORD" db \
    pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --no-owner --no-privileges \
    < "$source/database.dump"

  local safety_path="${DATAFORGE_RUNTIME_DIR_HOST}.before-restore-$(date -u +%Y%m%dT%H%M%SZ)"
  mv -- "$DATAFORGE_RUNTIME_DIR_HOST" "$safety_path"
  mkdir -p -- "$DATAFORGE_RUNTIME_DIR_HOST"
  tar -xzf "$source/runtime.tar.gz" -C "$DATAFORGE_RUNTIME_DIR_HOST"
  if [[ ${EUID:-$(id -u)} -eq 0 ]]; then
    chown -R 10001:10001 "$DATAFORGE_RUNTIME_DIR_HOST"
  fi

  git -C "$REPO_ROOT" switch --detach "$git_commit"
  if compose_has_service generation-build generation-runner; then
    ensure_execution_secret
    if ! uses_registry_images; then
      compose_tagged "$git_commit" build generation-runner generation-sandbox-image
    fi
    start_tagged_service "$git_commit" generation-runner
  fi
  if ! uses_registry_images; then
    compose_tagged "$git_commit" build app
    if compose_has_csp_studio; then
      compose_tagged "$git_commit" build csp-studio
    fi
    prepare_gateway "$git_commit" || die 'HTTPS 网关镜像检查失败'
  fi
  if compose_has_csp_studio; then
    start_tagged_service "$git_commit" csp-studio
    wait_for_csp_studio || die "数据已恢复，但对应 CSP Paper Studio 服务未通过健康检查"
  fi
  if [[ "$CSP_SIM_ENABLED" == true ]] && compose_has_service csp-sim csp-judge-worker; then
    if uses_registry_images; then
      compose_tagged "$git_commit" pull csp-judge-worker csp-sandbox-image
    else
      compose_tagged "$git_commit" build csp-judge-worker csp-sandbox-image
    fi
  fi
  start_tagged_service "$git_commit" app
  wait_for_application || die "数据已恢复，但对应应用版本未通过健康检查"
  start_gateway "$git_commit"
  wait_for_gateway || die '数据已恢复，HTTPS 网关尚未通过检查'
  start_optional_judge "$git_commit"
  printf '%s\n' "$git_commit" > "$STATE_FILE"
  echo "恢复完成：$backup_id；恢复前 runtime 保留在 $safety_path"
}

import_h2() {
  [[ -f "$DATAFORGE_MIGRATION_DIR/dataforge.mv.db" ]] ||
    die "请把旧 dataforge.mv.db 放到 $DATAFORGE_MIGRATION_DIR"
  [[ -d "$DATAFORGE_MIGRATION_DIR/runtime" ]] ||
    die "请把旧 runtime 目录放到 $DATAFORGE_MIGRATION_DIR/runtime"
  local tag previous_gateway
  tag=$(git -C "$REPO_ROOT" rev-parse HEAD)
  previous_gateway=$(running_gateway_host) || die '无法读取当前网关状态'
  configure_gateway '' "$previous_gateway"
  check_gateway_configuration "$previous_gateway"
  if compose_has_service generation-build generation-runner; then
    ensure_execution_secret
  fi
  prepare_release_images "$tag"
  prepare_gateway "$tag" || die 'HTTPS 网关镜像检查失败'
  start_database
  wait_for_database
  stop_optional_judge
  compose stop app csp-studio >/dev/null 2>&1 || true
  if [[ -z ${DATAFORGE_GATEWAY_HOST:-} && -n "$previous_gateway" ]]; then stop_gateway; fi
  DATAFORGE_IMAGE_TAG="$tag" compose --profile tools run --rm importer
  start_tagged_service "$tag" csp-studio
  wait_for_csp_studio || die "迁移完成，但 CSP Paper Studio 服务未通过健康检查"
  if compose_has_service generation-build generation-runner; then
    start_tagged_service "$tag" generation-runner
  fi
  start_tagged_service "$tag" app
  wait_for_application || die "迁移完成，但应用未通过健康检查"
  start_gateway "$tag"
  wait_for_gateway || die '迁移完成，HTTPS 网关尚未通过检查'
  start_optional_judge "$tag"
  printf '%s\n' "$tag" > "$STATE_FILE"
  echo "H2 数据迁移及应用启动完成"
}

reset_admin_password() {
  local username=${1:-$ADMIN_USERNAME}
  local password confirmation tag
  read -r -s -p "请输入管理员新密码（12～72 位）：" password
  echo
  read -r -s -p "请再次输入：" confirmation
  echo
  [[ "$password" == "$confirmation" ]] || die "两次密码不一致"
  (( ${#password} >= 12 && ${#password} <= 72 )) || die "密码长度必须是 12～72 位"
  tag=$(current_deployed_commit)
  DATAFORGE_ADMIN_RESET_USERNAME="$username" DATAFORGE_ADMIN_RESET_PASSWORD="$password" \
    DATAFORGE_IMAGE_TAG="$tag" compose --profile tools run --rm admin-reset
  unset password confirmation DATAFORGE_ADMIN_RESET_PASSWORD
}

show_status() {
  DATAFORGE_GATEWAY_HOST=$(running_gateway_host)
  export DATAFORGE_GATEWAY_HOST
  compose ps
  echo "部署提交：$(current_deployed_commit)"
  curl --fail --silent "http://127.0.0.1:${PUBLIC_PORT}/actuator/health" || true
  echo
}

usage() {
  cat <<'USAGE'
用法：./scripts/prod.sh <command>

  deploy                         拉取代码，构建或拉取镜像并部署最新版
  deploy-release <sha>           部署已检出且通过检查的固定版本（不再次拉取 main）
  backup [backup-id]             备份 PostgreSQL、runtime 和版本清单
  restore <backup-id> --confirm  恢复数据库、runtime 和对应代码版本
  import-h2                      从迁移目录导入旧 H2 与历史 ZIP
  reset-admin-password [user]    离线重置管理员密码
  status                         查看容器与健康状态
  logs                           持续查看应用日志
USAGE
}

main() {
  require_command docker
  require_command sha256sum
  require_command tar
  docker compose version >/dev/null 2>&1 || die "需要 Docker Compose v2"
  load_environment
  prepare_directories
  cd "$REPO_ROOT"

  case ${1:-} in
    deploy|deploy-release|backup|restore|import-h2)
      require_command flock
      if [[ ${DATAFORGE_DEPLOY_LOCK_FD:-} == 9 ]]; then
        [[ /proc/self/fd/9 -ef "${STATE_FILE}.lock" ]] || die "部署锁描述符无效"
      else
        exec 9>"${STATE_FILE}.lock"
      fi
      flock -n 9 || die "已有部署或备份正在执行，请稍后重试"
      ;;
  esac

  case ${1:-} in
    deploy) deploy ;;
    deploy-release)
      [[ $# -eq 2 && "$2" =~ ^[0-9a-f]{40}$ ]] || die "需要完整40位提交号"
      [[ "$DATAFORGE_IMAGE_SOURCE" == registry ]] || die "一键部署仅支持已发布镜像"
      DATAFORGE_KEEP_OLD_BACKUPS=true
      deploy "$2"
      ;;
    backup)
      start_database
      wait_for_database
      database_has_schema || die "数据库尚未初始化"
      backup_database "${2:-}"
      cleanup_old_backups
      ;;
    restore) restore_backup "${2:-}" "${3:-}" ;;
    import-h2) import_h2 ;;
    reset-admin-password) reset_admin_password "${2:-}" ;;
    status) show_status ;;
    logs) compose logs -f --tail=200 app csp-studio ;;
    *) usage; exit 2 ;;
  esac
}

if [[ "${BASH_SOURCE[0]}" == "$0" ]]; then main "$@"; fi
