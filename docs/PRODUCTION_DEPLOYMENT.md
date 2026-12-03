# DataForge 生产部署与持续更新手册

本文档适用于单台 Linux 服务器，使用 Docker Compose 运行 DataForge、CSP Paper Studio 内部服务与 PostgreSQL。代码固定放在 `/opt/dataforge/app`，数据库、生成文件、备份和密钥全部位于 Git 仓库之外，因此后续 `git pull` 不会覆盖生产数据。

> [!WARNING]
> HTTP 8080 是明文入口。启用下节网关后，8080 提供公开功能，账号和课堂管理使用 HTTPS 443。尚未启用 HTTPS 的旧部署应把 8080 限制到可信网络。PostgreSQL 5432 不得开放到公网。

## 教室 HTTPS 网关

阿里云 `8.148.185.99` 的一键发布先核对实例公网 IPv4。脚本从本机地址或 ECS IMDSv2 的 `eipv4`、`public-ipv4` 读取地址。明确匹配时自动启用内置网关，探测失败时会在停机前报错。其他服务器可在生产配置中填写经核实的 `DATAFORGE_MANAGED_HTTPS_HOST`，也可设为 `off` 沿用现有入口。已有外部 HTTPS 反向代理的部署可设置 `DATAFORGE_PUBLIC_HTTPS_ORIGIN`，并配套配置其专用可信代理地址。 [ECS 实例元数据](https://www.alibabacloud.com/help/en/ecs/user-guide/view-instance-metadata/)

首次部署前，在阿里云安全组和宿主机防火墙为该实例新增 TCP 443 入站，保留现有 8080 规则。证书由官方 Caddy 申请和续签，使用 Let's Encrypt `shortlived` IPv4 证书和 TLS-ALPN-01，入站只使用新增的 TCP 443。Caddy 及配置随已验证的应用镜像走既有 GHCR/ACR 发布，服务器无需新增镜像仓库。启用内置网关需要支持 `!reset` 的 Docker Compose v2.24.4 或更新版本。 [Let's Encrypt 短期证书](https://letsencrypt.org/2026/01/15/6day-and-ip-general-availability/) [Compose 合并规则](https://docs.docker.com/reference/compose-file/merge/)

网关接管 HTTP 和 HTTPS 两个对外端口。应用容器的 8080 仅在 Compose 网络内可达。网关覆盖请求的协议头，应用仅信任网关在专用网段 `172.30.73.0/29` 的固定地址 `172.30.73.2`。公网入口使用固定 HTTPS 登录跳转和安全会话 Cookie，并保留同一主机的 HTTP 8080 公共功能。TLS 私钥和 ACME 状态保存在 Docker 命名卷 `dataforge_gateway-state` 内。重启与镜像切换会复用该卷，清理容器时需保留它。

发布脚本保留现有停机备份流程。8080 公共端点、受信证书的 443 健康检查和转发隔离检查通过后才更新部署版本。若首次网关启动失败，会释放 8080 并恢复旧镜像的直接入口；若上一版已有网关，会尝试恢复旧镜像和网关。回退至不含 Caddy 的备份会停掉网关，再恢复原入口，证书卷继续保留。部署失败的自动回退恢复容器，数据库和运行目录的恢复由管理员确认后另行执行。

当签发失败时，从独立外部网络核对 `8.148.185.99:443` 是否可达，在服务器控制台查看网关容器日志，并检查安全组、宿主机防火墙和 443 端口归属。验证命令如下，`curl` 应按系统信任验证证书。

```bash
curl --fail https://8.148.185.99/actuator/health
curl --fail http://8.148.185.99:8080/tools.html
curl --silent --output /dev/null --write-out '%{http_code}\n' \
  -H 'X-Forwarded-Proto: https' -H 'Content-Type: application/json' \
  --data '{"version":"transport-check"}' http://8.148.185.99:8080/api/classroom/device/heartbeat
docker ps -a --filter label=com.docker.compose.service=gateway
```

伪造转发头的 HTTP 检查应返回 403。开课前从 `https://8.148.185.99/classroom.html` 登录，检查配对、下载和预览。

## 1. 目录与数据归属

| 路径 | 用途 | 能否被 Git 更新覆盖 |
|---|---|---|
| `/opt/dataforge/app` | Git 仓库和 Docker 构建文件 | 会更新 |
| `/etc/dataforge/dataforge.env` | 生产密码、密钥和路径 | 不会 |
| `/srv/dataforge/postgres` | PostgreSQL 数据文件 | 不会 |
| `/srv/dataforge/runtime` | 生成目录和 ZIP | 不会 |
| `/srv/dataforge/backups` | 数据库与 ZIP 备份 | 不会 |
| `/srv/dataforge/migration` | 首次 H2 迁移输入 | 不会 |
| `/srv/dataforge/deployed_commit` | 当前成功部署的 Git 提交 | 不会 |

用户、任务、文章和 AI 配置保存在 PostgreSQL；抢答题库 JSON 与卡片图片随 Git 发布；Session、打字房间和抢答房间仍在内存中，应用重启后会失效。

CSP Paper Studio 的 Markdown 和 Word 文件不持久化：解析只在内存中进行，导出临时文件会在下载完成后删除，因此不属于备份范围。Python 服务只在 Compose 内网暴露 8765，宿主机和公网均不发布该端口。

## 2. 服务器准备

推荐至少 4 核 CPU、8 GB 内存和 50 GB 可用磁盘。安装 Git、Docker Engine、Docker Compose v2 和 OpenSSL。Docker 应按[官方 Linux 安装文档](https://docs.docker.com/engine/install/)安装。

```bash
git --version
docker version
docker compose version
openssl version
```

创建专用账号和目录：

```bash
sudo useradd --system --uid 10001 --user-group --create-home --home-dir /opt/dataforge --shell /bin/bash dataforge
sudo usermod -aG docker dataforge

sudo install -d -o dataforge -g dataforge /opt/dataforge
sudo install -d -o dataforge -g dataforge /srv/dataforge
sudo install -d -o dataforge -g dataforge /srv/dataforge/backups
sudo install -d -o dataforge -g dataforge /srv/dataforge/migration
sudo install -d -o dataforge -g dataforge /srv/dataforge/runtime
sudo install -d /srv/dataforge/postgres
sudo install -d -o dataforge -g dataforge /etc/dataforge
```

宿主机 `dataforge` 账号和容器应用都使用 UID/GID `10001`，这使备份恢复后的 runtime 仍可写。如果服务器上 `10001` 已被占用，不要直接改用其他 UID，应先同步调整 Dockerfile 和宿主机目录所有者。

重新登录使 `docker` 组生效，然后拉取代码：

```bash
sudo -iu dataforge
git clone https://github.com/你的组织/你的仓库.git /opt/dataforge/app
cd /opt/dataforge/app
```

## 3. 创建生产配置

复制模板，权限必须是 `600`：

```bash
install -m 600 deploy/prod.env.example /etc/dataforge/dataforge.env
```

生成随机值。每个命令单独执行并把输出填入配置，不要直接把命令写入配置文件：

```bash
openssl rand -hex 32   # POSTGRES_PASSWORD
openssl rand -hex 24   # ADMIN_PASSWORD
openssl rand -hex 12   # INVITE_CODE
openssl rand -hex 32   # DATAFORGE_SECRET
```

编辑配置：

```bash
nano /etc/dataforge/dataforge.env
chmod 600 /etc/dataforge/dataforge.env
```

必须替换全部 `CHANGE_ME`。`DATAFORGE_SECRET` 上线后必须保持稳定；更换它会导致数据库中的 AI Key 无法解密。`ADMIN_PASSWORD` 仅在管理员账号不存在时用于初始化，已有管理员要通过 `reset-admin-password` 修改。

数据生成使用独立 `generation-runner` 服务，它负责创建无网络、非特权的临时容器执行 C++，网站进程不挂载 Docker 套接字。`DATAFORGE_EXECUTION_SECRET` 留空时，`prod.sh deploy` 会自动生成并写入 `/etc/dataforge/dataforge.env`；也可以事先填入 24～128 位由英文字母、数字、下划线或连字符组成的独立随机值。密钥只供网站与内部执行服务使用，不能复用示例值或发给学生。直接使用 `docker compose` 时必须自行配置密钥并预先构建或拉取生成沙箱镜像。

默认同时执行 1 个生成任务，每个沙箱的内存上限为 1 GB；2 核 2 GB 主机应先保持默认值，避免与 CSP 评测同时耗尽内存。服务失败时后台任务会显示失败，可在数据工坊沿用方案重试；不会回退到网站进程执行不可信代码。默认登录 Cookie 最多保留 7 天、会话闲置 7 天失效，可用 `DATAFORGE_SESSION_TIMEOUT` 修改；HTTPS 反向代理应正确传递原始协议并配置安全 Cookie。

如果确实需要把 `DATAFORGE_GENERATION_CONCURRENCY` 提高到 2～4，也必须同时增大 `DATAFORGE_RUNNER_TMP_SIZE` 与 `DATAFORGE_RUNNER_MEMORY_LIMIT`。每个并发任务的请求和结果合计最多约 160 MB，建议临时空间按并发数每个任务预留至少 160 MB，再给服务进程额外预留内存；另外还要为每个独立沙箱预留最高 1 GB。不要在 2 GB 服务器上直接提高并发数。

验证 Compose 配置。该命令只展开配置，不启动容器：

```bash
docker compose \
  --env-file /etc/dataforge/dataforge.env \
  -f compose.prod.yml config >/dev/null
```

如果生产服务器无法访问 Docker Hub，使用 GitHub Actions 构建成品镜像并从 GHCR 拉取。完整设置见 [使用 GHCR 部署生产镜像](GHCR_IMAGE_DEPLOYMENT.md)。配置完成后在生产环境文件中设置：

```text
DATAFORGE_IMAGE_SOURCE=registry
DATAFORGE_REGISTRY_PREFIX=ghcr.io/<GitHub 用户或组织>/
DATAFORGE_POSTGRES_IMAGE=ghcr.io/<GitHub 用户或组织>/dataforge-postgres:17.10-bookworm
```

## 4. 首次从 H2 全量迁移

先停止旧服务，确认没有 Java 进程占用 H2。只复制 `dataforge.mv.db`，不要复制 `dataforge.lock.db`。

在旧机器执行：

```bash
scp data/dataforge.mv.db dataforge@生产服务器:/srv/dataforge/migration/dataforge.mv.db
rsync -av --delete runtime/ dataforge@生产服务器:/srv/dataforge/migration/runtime/
```

如果旧环境曾设置 `DATAFORGE_SECRET`，把旧值填入 `LEGACY_DATAFORGE_SECRET`；如果从未设置，旧默认值为：

```text
change-this-secret-before-production
```

回到生产服务器执行：

```bash
cd /opt/dataforge/app
./scripts/prod.sh import-h2
```

导入器会完成以下检查：

1. Flyway 创建空 PostgreSQL 结构。
2. 确认目标业务表为空，按单事务导入用户、任务、AI 配置、打字文章、种子状态、AtCoder 排行榜配置、参赛者、Cookie 和题目翻译。
3. 保留 BCrypt 密码哈希与主键，重置 PostgreSQL 用户、AtCoder 参赛者和题目翻译的自增序列。
4. 使用旧密钥解密 AI Key 与 AtCoder Cookie，并使用新 `DATAFORGE_SECRET` 重新加密。
5. 把历史 ZIP 复制到生产 runtime，并把数据库绝对路径改为相对文件名。
6. 对每张表计算行数和逻辑 SHA-256；校验通过后才提交事务。

如果任务记录声明存在 ZIP、但迁移目录中找不到对应文件，导入会中止。优先找回文件；确实不需要历史下载时，可临时设置 `LEGACY_ALLOW_MISSING_ARTIFACTS=true`，对应任务将不再显示可下载文件。

相同 H2 文件再次执行时，导入器会根据源文件 SHA-256 安全退出，不会重复插入。

## 5. 首次验收

```bash
./scripts/prod.sh status
curl --fail http://127.0.0.1:8080/actuator/health
./scripts/prod.sh logs
```

验收以下场景：

- 使用原账号登录，管理员后台能看到用户、文章和任务。
- 新建普通账号、修改打字文章。
- 创建一项小规模生成任务并下载 ZIP。
- 历史存在 ZIP 的已完成任务仍可下载。
- 从“实用工具”进入 CSP Paper Studio，加载 2022j 示例并成功导出 Word。
- 服务器安全组仅允许指定来源访问 8080，5432 没有监听公网端口。

## 6. 日常命令

所有命令在 `/opt/dataforge/app` 下使用 `dataforge` 账号运行：

```bash
./scripts/prod.sh status
./scripts/prod.sh logs
./scripts/prod.sh backup
./scripts/prod.sh reset-admin-password admin
```

备份包含：

- PostgreSQL custom-format dump；
- runtime 文件归档，忽略尚未完成的 `.partial` 文件；
- Git 提交、镜像标签、Flyway 版本；
- `SHA256SUMS` 完整性清单。

安装每日 03:00 自动备份：

```bash
exit
sudo cp /opt/dataforge/app/deploy/dataforge-backup.service /etc/systemd/system/
sudo cp /opt/dataforge/app/deploy/dataforge-backup.timer /etc/systemd/system/
sudo systemctl daemon-reload
sudo systemctl enable --now dataforge-backup.timer
sudo systemctl list-timers dataforge-backup.timer
```

自动清理仅处理 `/srv/dataforge/backups` 下名称以日期开头且超过 14 天的目录。每月至少在测试服务器执行一次恢复演练。禁止把运行中的 `/srv/dataforge/postgres` 当作备份直接复制。

后台“运行与容量”显示磁盘空间、生成任务状态和最近成功备份提醒。备份完成后脚本会在 runtime 内写入仅记录时间的标记；升级后首次备份之前也会提示。该提醒无法替代实际恢复演练或异地备份。清理按钮先预览超过 `DATAFORGE_TEMP_RETENTION_DAYS` 的终态任务临时文件，确认后才删除；会保留数据包、质量报告和学生文件。`DATAFORGE_TEMP_CLEANUP_ENABLED=true` 可显式启用每日自动清理，默认关闭。

## 7. 从 GitHub 更新生产环境

更新前确认没有正在进行的打字比赛或抢答课堂；实时房间仍在内存中，更新会中断。升级到持久会话的首次更新需要用户重新登录一次，之后会话会随数据库保留；长任务会在服务恢复后重新领取。

```bash
sudo -iu dataforge
cd /opt/dataforge/app
git status --short
git pull --ff-only
./scripts/prod.sh deploy
```

`deploy` 会按顺序：

1. 拒绝有本地改动的工作区，记录当前成功提交。
2. 使用 `git pull --ff-only` 拉取 GitHub 更新。首次升级本版本务必先在命令行拉取，再执行脚本，确保使用的是包含新隔离服务的脚本。
3. `build` 模式以新提交号在服务器构建镜像；`registry` 模式从私有仓库拉取 GitHub Actions 已发布的成品镜像。准备失败时旧服务继续运行。
4. 停止应用，创建 `*-predeploy` 数据库和 runtime 备份。
5. 启动新镜像；Flyway 在 JPA 启动前应用新迁移并校验历史校验和。
6. 确保独立隔离执行服务就绪，等待 CSP Paper Studio 与 `/actuator/health` 都返回 `UP`，成功后写入 `deployed_commit`。
7. 健康检查失败时自动尝试恢复旧镜像。

生产配置和数据都在仓库外，因此 `git pull` 不会覆盖它们。以后新增数据库字段时，必须新建 `V2__...sql`、`V3__...sql` 等迁移；已在生产执行的 SQL 文件绝对不能修改或删除。

## 8. 恢复与回滚

列出备份：

```bash
ls -1 /srv/dataforge/backups
```

恢复会先确认目标版本镜像可用，再停止应用、校验 SHA-256、恢复 PostgreSQL 和 runtime，并切换到备份记录的 Git 提交。`build` 模式重新构建，`registry` 模式拉取对应提交的成品镜像：

```bash
./scripts/prod.sh restore 20260721T030000Z --confirm
```

恢复前的 runtime 不会删除，而会移动为：

```text
/srv/dataforge/runtime.before-restore-时间戳
```

恢复后仓库处于 detached HEAD，这是为了精确运行备份对应版本。确认问题处理完成后，返回主分支再更新：

```bash
git switch main
git pull --ff-only
./scripts/prod.sh deploy
```

Flyway Community 不提供自动 SQL 回滚。所有常规迁移应采用向后兼容的“先增加、后清理”方式；若旧代码无法运行在新结构上，必须恢复部署前数据库备份。

## 9. 常见故障

### 应用健康检查失败

```bash
./scripts/prod.sh logs
docker compose --env-file /etc/dataforge/dataforge.env -f compose.prod.yml ps
```

重点检查数据库密码、磁盘空间、Flyway 校验错误、CSP Paper Studio 容器健康状态和 `/srv/dataforge/runtime` 权限。`./scripts/prod.sh logs` 会同时显示 Java 与 CSP Paper Studio 日志，日志不包含用户 Markdown 正文。

### Flyway 报 checksum mismatch

说明已经执行的迁移文件被修改。不要执行 `repair` 掩盖问题；恢复该 SQL 文件原始内容，再用新的版本文件表达后续改动。

### AI Key 无法解密

确认 `/etc/dataforge/dataforge.env` 中的 `DATAFORGE_SECRET` 与首次生产导入后保持一致。不要通过修改数据库密文解决。

### 历史 ZIP 不存在

从最近备份恢复对应 `dataforge-<任务 UUID>.zip` 到 `/srv/dataforge/runtime`，所有者设为 UID/GID `10001:10001`。

### PostgreSQL 无法启动

检查磁盘、目录权限和日志：

```bash
df -h
docker compose --env-file /etc/dataforge/dataforge.env -f compose.prod.yml logs db
```

不要删除 PostgreSQL 数据目录或 lock 文件；优先从备份在独立目录恢复验证。
