<div align="center">

# 知间 · KnowSpace

**本地优先的个人知识库** —— 资料入库、向量检索、带引用的问答，并把知识库通过 MCP 开放给外部 AI 工具。

[中文](README.md) · [English](README.en.md)

[![Release](https://img.shields.io/badge/release-1.0.6-2ea44f)](https://github.com/1Oldcoin/KnowSpace/releases/tag/v1.0.6)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Vue](https://img.shields.io/badge/Vue-3.5-42b883?logo=vuedotjs&logoColor=white)](https://vuejs.org/)
[![Tauri](https://img.shields.io/badge/Tauri-2-24C8DB?logo=tauri&logoColor=white)](https://tauri.app/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17%20%2B%20pgvector-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Docker-lightgrey)]()

</div>

> **命名说明**：产品名是**知间**，GitHub 仓库名是 **KnowSpace**，代码内部标识沿用 `MyFirstMafAgent`（程序集、exe、环境变量前缀 `MAF_`）。三者指同一个项目。

---

## 这是什么

把散落在硬盘里的学习资料（PDF、Word、Markdown、图片、音视频）收进一个本地知识库，自动解析、切分、向量化，然后用自然语言提问 —— 回答**带原文引用**，可以点回出处。

与「把文件丢给云端 AI」的关键区别：

- **数据在你手里**。原始文件存在本地磁盘，元数据/切片/向量存在随包分发的 PostgreSQL，不经过任何第三方存储。
- **回答可追溯**。每条结论都附引用片段与相似度，音视频引用能直接跳到「第几分几秒」。
- **能力可对外开放但受控**。外部 AI 工具通过 MCP 接入时，能精确限定「读哪些库、调哪些工具、每分钟几次」，并全量审计。

### 检索是怎么做的（混合 RAG）

问题不是「找相似的句子」，而是「既要看懂意思，也要一字不差地命中」。所以检索走的是**两路召回 → RRF 融合 → 重排 → 带引用生成**：

```mermaid
graph LR
    Q["用户问题"] --> V["向量召回<br/>pgvector 余弦相似度"]
    Q --> L["词法召回<br/>预分词 + PG 全文 ts_rank"]
    V --> F["RRF 融合<br/>Σ 1/(k + rank)"]
    L --> F
    F --> R["重排<br/>词面覆盖率 + 融合名次/余弦先验"]
    R --> C["带引用的回答<br/>片段 · 相似度 · 时间戳"]
```

| 环节 | 实现 | 作用 |
| --- | --- | --- |
| **向量召回** | pgvector 的 `vector` 列 + 余弦距离，查询向量由进程内 BGE ONNX 模型（`bge-small-zh-v1.5`）或外部 embedding 接口生成 | 命中「意思相近」的内容：换个说法、同义词、跨语言表述也能召回 |
| **词法召回** | CJK 分词写入 `kb_chunks.lexical_tokens`，PostgreSQL `to_tsvector('simple', …)` + GIN 表达式索引，按 `ts_rank` 排序 | 命中「字面必须出现」的内容：产品编号、报错码、人名、罕见术语 |
| **融合（RRF）** | `score(d) = Σ 1 / (k + rank_i(d))`，默认 `k = 60`；同一片段被两路同时召回时只保留一条，并标记来源 | 把两路排名合成一个排名，与两路分数的量纲无关 |
| **重排** | 在融合结果上叠加「词面覆盖率」，权重 `RerankLexicalWeight = 0.65`；候选池默认 60 条 | 把「名次不靠前、但正文确实回答了问题」的片段提回前面 |
| **拒答** | `AbstainEnabled` 默认关闭，由提示词约束模型回答「资料里没有」 | 资料不足时明确说明，不编造引用 |

所以「混合 RAG」在这里具体指：**向量 + 词法双路召回，用 RRF（Reciprocal Rank Fusion）融合成一个排名，再按词面覆盖率重排，最后把命中的原文片段连相似度一起交给模型作答**。

两条使用约束：

- **检索模式可显式指定**：`hybrid`（纯 RRF）、`vector`、`lexical`、`rerank`（融合 + 重排）。
- **跨模型绝不复用向量**：每个索引绑定向量模型的指纹与维度，不一致时直接报错，避免不同向量空间混用导致「看起来能搜、结果全错」。

## 功能一览

| 模块 | 能力 |
| --- | --- |
| **我的资料** | 上传 PDF / DOCX / TXT / MD / HTML / 常见图片 / 视频 / 音频（MP3、WAV、M4A、AAC、OGG、OPUS、FLAC、WEBA、AMR）；处理进度、摘要、失败原因；卡片直接显示图片缩略图、内联播放音频 |
| **多知识库** | 新建、切换、删除知识库（侧栏一键，删除会连同资料/切片/向量/笔记/专题/问答历史与磁盘文件一起清理）；默认知识库是「未指定知识库」的兜底目标，不可删除 |
| **AI 知识问答** | 混合检索（向量 + 词法，RRF 融合）+ 重排；带引用回答；工具增强模式（联网搜索、本地文件访问）；问答历史新建/重命名/批量删除/Markdown 导出 |
| **学习笔记** | 笔记 CRUD、置顶、按资料反查引用、导出；可从问答回答一键存为笔记 |
| **我的专题** | 按专题归类资料，侧栏与资料页联动筛选；删除专题只解除归属，不删资料 |
| **AI 伴侣** | 导入通用聊天记录（UTF-8 JSON/TXT），生成表达风格描述，基于历史样本独立对话 |
| **我的分身** | 投喂日记、聊天记录、性格与形象描述，提炼可复用人格洞察，用第一人称回答「如果是我会怎么做」 |
| **任务中心** | 长任务并发调度、类型配额、租约与重试、事件流 |
| **待办提醒** | 全局待办（不按知识库隔离）；三条重复：不重复 / 每天 / 自定义周几；可设提前量、静音、暂停；到点在桌面右下角弹通知；可用一句话或整张课程表让 AI 生成草稿，确认后批量创建 |
| **插件平台** | 独立子进程 + JSON-RPC over stdio；Windows AppContainer 隔离；清单签名校验、权限授予、调用配额、审计 |
| **MCP** | 既是**服务端**（把知识库开放给 Cursor / Claude / 自研 Agent），也是**客户端**（让聊天模型调用外部 MCP 工具）。接入方（外部 Agent）在「设置 → 管理接入客户端」里新建、改能力与工具白名单、限定可见知识库、轮换密钥、看调用统计与审计，不需要 curl |

## 架构

```mermaid
graph TD
    A["Vue 3 + TypeScript + Vite<br/>上传 / 资料 / 笔记 / 问答 / 伴侣 UI"]
    B["Tauri 主进程<br/>窗口 · 专属端口 · 一次性令牌 · sidecar 生命周期"]
    C["ASP.NET Core (.NET 10)<br/>API · 校验 · MAF Agent · RAG 编排"]
    D["后台任务<br/>解析 → 分块 → Embedding · FFmpeg + Whisper 转写"]
    E["本地文件系统<br/>原始资料 / 上传件"]
    F["PostgreSQL 17 + pgvector<br/>元数据 · 切片 · 向量 · 笔记 · 审计"]
    G["模型层<br/>可配置在线 API 或本地服务 · BGE ONNX 进程内推理"]

    A -->|HTTP / JSON| B
    B -->|拉起 sidecar| C
    C --> D
    C --> E
    C --> F
    C --> G
```

**关键设计取舍**

- **后端是一体的**：API + 零部件 + Embedding 模型打成一个可分发单元（Windows 上含便携 PostgreSQL 与 ffmpeg；Linux 上这两个由系统包提供，见「方式三」）。装完即用，不需要用户自己装数据库。
- **Tauri 只是壳**：只负责窗口、端口分配、令牌注入与子进程生命周期，不含业务逻辑。同一份后端可以跑成桌面版、控制台版或容器。后端丢失（崩溃 / 被安全软件结束）后会自动重连；前端永远指向壳内的本地反向代理，后端换端口也不需要重新加载页面。
- **单一组合根**：桌面宿主与控制台宿主共用同一套启动流程与 HTTP 管线。
- **启动快路径**：数据库结构未变时跳过 DDL 与目录查询，后端在一两秒内就绪。

## 快速开始

### 方式一：Windows 安装包（最省事）

从 [Releases](https://github.com/1Oldcoin/KnowSpace/releases) 下载 `Zhijian-x.y.z-setup.exe`（安装后显示为「知间-本地知识库」），双击安装。

- 装到 `%LOCALAPPDATA%\Programs\Zhijian`，每用户安装、不需要管理员
- 用户数据在 `%LOCALAPPDATA%\MyFirstMafAgentData`，卸载不会删除
- 首次启动会在后台初始化便携数据库（约 5–10 秒），之后约 1.5 秒

每个 Release 附以下产物：

| 产物 | 给谁 |
| --- | --- |
| `Zhijian-x.y.z-setup.exe` | Windows 桌面版（自带便携 PostgreSQL，双击即用） |
| `Zhijian-linux-x64-x.y.z.tar.gz` | Linux 完整版（自包含 API + 前端界面 + `deploy/linux`，目标机不需要装 .NET；PostgreSQL 由 `install.sh` 装） |
| `Zhijian-linux-x64-x.y.z-minimal.tar.gz` | Linux 精简版（只有 API，不带前端界面，适合纯接口 / 反代部署） |

`latest.json`（或旧版 `latest.yml`）与 `.blockmap` 只服务于桌面自动更新，手工部署不用管。

### 方式二：Docker（Linux 服务器，一体包）

```bash
# 取源码
git clone https://github.com/1Oldcoin/KnowSpace.git && cd KnowSpace

cp .env.example .env      # 然后编辑：LLM_API_KEY（必填）/ MAF_SERVER_TOKEN（必填，否则拒绝启动）/ PG_PASSWORD / PUBLIC_BASE_URL
docker compose up -d --build   # 一个容器：API + 前端 + PostgreSQL 17 + pgvector
```

首启动要 `initdb` + 全量建表，约 30~90 秒（`docker compose logs -f app` 能看到进度）。

> **浏览器界面**：容器版配置 `MAF_SERVER_TOKEN` 后，打开页面首次会用该密钥初始化管理员账号（注册昵称、账号、密码），初始化完成后使用账号密码登录完整界面，密钥不再用于网页直接登录（桌面客户端由本地代理注入一次性令牌，无需填写）。也仍可用 curl 建密钥、调工具（[`docs/MCP-ACCESS.md`](docs/MCP-ACCESS.md) §4.4）或由反向代理注入 `X-Api-Token`（[`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md) §3.1）。

`LLM_API_KEY` **必须填**（DeepSeek 或任何 OpenAI 兼容端点）。留空时上传、切块、向量化都正常，只有问答与摘要会在调用时报 401 —— 启动日志里也会有一条 warning 直接点名缺哪个配置项。

两种形态，二选一：

| 命令 | 形态 | 说明 |
| --- | --- | --- |
| `docker compose up -d --build` | **一体（默认）** | API + 前端 + PG17 + pgvector 全在一个容器，数据在 `maf-app-data` 卷 |
| `docker compose --profile external up -d --build` | 外部库 | `api` + `db`（pgvector 镜像）两个容器，适合要独立备份/扩容的场景 |

镜像名是 `zhijian-api:integrated`；compose 项目名固定为 `zhijian`（`docker-compose.yml` 顶部的 `name:`），所以卷叫 `zhijian_maf-app-data`，与 clone 目录无关。

内部库 ⇄ 外部库切换不用重建镜像：只改 `PortablePostgres__Enabled` 与 `ConnectionStrings__KnowledgeBase` 两个环境变量。

自检（容器内或裸机都能跑，只依赖 curl）：

```bash
docker compose exec app bash /app/scripts/Test-IntegratedStack.sh --pg-password "$PG_PASSWORD"
```

> 默认只绑 `127.0.0.1`。**对外暴露前必读 [`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md)** —— 需要配反向代理与 TLS。

### 方式三：Linux 裸机（systemd，不用 Docker）

Linux 提供**两份**产物，都是自包含的 tar.gz（目标机不需要装 .NET）：
[Releases](https://github.com/1Oldcoin/KnowSpace/releases) 的 `Zhijian-linux-x64-x.y.z.tar.gz`
是完整版（带前端界面与 `deploy/linux`），`Zhijian-linux-x64-x.y.z-minimal.tar.gz` 是精简版
（只有 API，不含前端静态文件，适合纯接口 / 反代部署）。不需要自己打包。

```bash
scp Zhijian-linux-x64-1.0.5.tar.gz user@host:/tmp/
ssh user@host
tar xzf /tmp/Zhijian-linux-x64-1.0.5.tar.gz -C /tmp/
sudo bash /tmp/Zhijian-linux-x64/deploy/linux/install.sh --source /tmp/Zhijian-linux-x64/app
```

装到 `/opt/myfirstmafagent`，数据在 `/var/lib/myfirstmafagent`，配置在 `/etc/myfirstmafagent/myfirstmafagent.env`。
`deploy/linux/README-LINUX.md` 是完整安装说明书。

<details>
<summary>想自己从源码重打包（需要 .NET 10 SDK + Node 22）</summary>

```powershell
.\scripts\Publish-Portable.ps1 -Target console -Runtime linux-x64
# 产物：publish\console-linux-x64\（约 310 MB，扁平结构）
```

发布包额外把 `deploy/linux/` 与 `scripts/Test-IntegratedStack.sh` 收进去、并把后端放进 `app/`
子目录，所以两种目录布局的 `--source` 不同：直接拷 `console-linux-x64` 时用
`--source /tmp/console-linux-x64`，用 Release 包时用 `--source /tmp/Zhijian-linux-x64/app`。

</details>

> **Linux 两份产物只差前端静态文件**：完整版把前端放在 `wwwroot/`，由 API 自己托管；
> 精简版只保留接口与后台能力。Tauri 壳只服务 Windows 安装包。
>
> 裸机部署配置 `MAF_SERVER_TOKEN` 后可在浏览器首次用密钥初始化管理员账号，再以账号密码登录使用界面；也可通过反向代理注入 `X-Api-Token`（`docs/CLOUD-DEPLOYMENT.md` §3.1）或用 curl 管理（`docs/MCP-ACCESS.md` §4.4）。

Linux 上的数据库运行时由 `install.sh` 安装：

1. **PostgreSQL / pgvector 用系统包**：Linux 产物不带数据库二进制，`install.sh` 会用 apt 装
   `postgresql-17` + `postgresql-17-pgvector`，并把 `PortablePostgres__BinDirectory` 指到
   `/usr/lib/postgresql/17/bin`。
2. **手工启动需要显式指定路径**：不经 `install.sh` 直接运行 `./Zhijian.Api` 时，需给出数据库二进制目录与数据根：

   ```bash
   export PortablePostgres__BinDirectory=/usr/lib/postgresql/17/bin
   export PortablePostgres__RootDirectory=/var/lib/myfirstmafagent
   ./Zhijian.Api --urls http://127.0.0.1:5056
   ```

   或者干脆关掉内置库、改用外部 PostgreSQL（`PortablePostgres__Enabled=false` + `ConnectionStrings__KnowledgeBase`）。

### 方式四：从源码开发

前置：**.NET 10 SDK**、**Node.js 22.18+ 或 24.12+**

```bash
# 后端（首次会自动 initdb 便携数据库）
dotnet run --project MyFirstMafAgent.Api
# → http://127.0.0.1:5056

# 前端热重载（另开一个终端）
cd FrontEnd/myfist-agent
npm install
npm run dev
# → http://localhost:5173（已加入 CORS 白名单）
```

构建前端并交给后端托管：

```bash
cd FrontEnd/myfist-agent && npm run build
# 把 dist/{index.html,assets} 复制到 MyFirstMafAgent.Api/wwwroot
```

桌面壳：

```bash
cd desktop-tauri
npm install
npm run dev        # 开发运行（Tauri + Vite）
# 打包 NSIS 安装包：在仓库根运行 scripts\Build-TauriInstaller.ps1
```

**原生工具**：`MyFirstMafAgent.Api/ExternalTools/` 下的 ffmpeg / Embedding 模型 / 便携 PostgreSQL **随仓库分发**，克隆下来即可用：

- `ExternalTools/Embedding/`（bge-small-zh-v1.5，约 90 MB）与 `ExternalTools/pgSQL/`（便携 PostgreSQL，约 65 MB）是普通 git 对象，clone 即得。
- `ExternalTools/ffmpeg/` 三个 exe（ffmpeg / ffplay / ffprobe，各约 100 MB）超过 GitHub 单文件 100 MiB 上限，**走 Git LFS**。

因此克隆前先装 git-lfs，否则那三个 exe 只会是几十字节的指针文件：

```bash
winget install GitHub.GitLFS
git lfs install
git clone https://github.com/1Oldcoin/KnowSpace.git
```

已经克隆但漏了 LFS 的话，进仓库执行 `git lfs pull` 即可补回。只想补 ffmpeg，也可以继续用装配脚本：

```powershell
powershell -ExecutionPolicy Bypass -File scripts\Download-ExternalTools.ps1 -Target ffmpeg
```

两支原生工具分别负责两类能力：

- **ffmpeg** 负责视频 / 音频解析（容器镜像内置静态 ffmpeg；裸机 Linux 由 apt 提供）。
- **便携 PostgreSQL** 是默认数据库，也可以用 `PortablePostgres__BinDirectory` 指向系统安装的 `bin`，或置 `PortablePostgres__Enabled=false` 改用外部连接串。

运行时数据（`App_Data/pgdata`、`App_Data/uploads`）不在版本库中。首次启动会自动 `initdb` + 建表，clone 后直接 `dotnet run` 就是一个干净可用的库。

## 把知识库接给外部 AI（MCP）

三步。先在应用内「设置 → AI 工具与 MCP → 管理接入客户端」建一个密钥（明文只显示一次），
或直接在左侧导航「接入的 AI 工具」里更精细地设能力 / 工具白名单 / 可见知识库：

```jsonc
// Cursor: ~/.cursor/mcp.json
{
  "mcpServers": {
    "knowspace": {
      "url": "https://knowspace.example.com/mcp",   // 本机则 http://127.0.0.1:5056/mcp
      "headers": { "X-Api-Key": "maf_xxxxxxxxxxxxxxxx" }
    }
  }
}
```

```bash
# 或者直接 JSON-RPC
curl -X POST http://127.0.0.1:5056/mcp \
  -H "Content-Type: application/json" \
  -H "X-Api-Key: maf_xxxxxxxxxxxxxxxx" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```

**授权模型**是三级收窄：

```
能力（knowledge:read / knowledge:write / workspace:* / files:* / avatar:* / chat:read / todo:*）
  └→ 工具白名单（可选，进一步限定到具体工具名）
      └→ 知识库白名单（可选，限定能操作哪些库）
```

再加逐客户端令牌桶限流、按 IP 的鉴权失败封禁、全量调用审计。
**清单外的工具默认拒绝** —— 新增工具忘了登记是「不可用」，不是「对所有人开放」。

除了知识库，`todo:read` / `todo:write` 还能让外部 AI 读写你的**待办**（`todo_list` / `todo_create` /
`todo_update` / `todo_snooze`），所以「帮我把周三下午的会挪到四点」这类话能直接落地。
它刻意与 `knowledge:*` 分开：一张日程表能拼出你在哪上班、什么时候看病，比资料更能画出你在干什么。

完整说明：[`docs/MCP-ACCESS.md`](docs/MCP-ACCESS.md)（速查）· [`docs/MCP-INTEGRATION-MANUAL.md`](docs/MCP-INTEGRATION-MANUAL.md)（整合版）

## 待办提醒（桌面版行为说明）

待办是**全局**的，不按知识库隔离——「今天要做什么」不该被切成几份。

**关闭窗口不再退出应用。** 点右上角 × 只是把主窗口收进系统托盘；托盘图标双击可重新打开，
右键菜单可以暂停提醒或真正退出。不想要常驻就在「设置 → 通用」里关掉「关闭窗口时最小化到托盘」，
之后关窗即退出（退出后不再提醒，除非系统计划任务还握着唤醒时间）。

**到点提醒的投递顺序**：系统通知（右下角）→ 托盘气泡 → 只在日志里记一条。
三级降级是为了在通知被系统/安全软件禁用时也不至于毫无反应。

**应用没在运行时怎么提醒？** 桌面包会维护**一条** Windows 计划任务（固定名 `Zhijian-TodoNext`），
它只做一件事：到最近一条提醒的时间把应用以 `--background` 拉起（只有托盘，不弹主窗口），
应用起来后立刻补发已到点的提醒。这条任务在每次待办变动后重新武装，没有待办时删除，卸载时一并清理。

**AI 建待办**：待办页右上角「AI 创建」，贴一句话或整张课程表，点「识别」得到**草稿**，
逐条可改、可勾选，确认后才写库。识别阶段不写任何数据；识别不准就改，改完再建。
没配模型 Key 时这里会提示原因，手动新建完全不受影响。

**导出**：工具栏「导出」可以存成 Markdown（贴进笔记）或 CSV（进表格软件）。文件带 UTF-8 BOM，
Excel 直接打开不会乱码。

> Linux 裸机与 Docker 部署通过 API 提供待办能力：数据与调度器照常工作，提醒事件可从
> `GET /api/todos/events`（SSE）或 `GET /api/todos/due` 消费。

## 桌面版自动更新

安装包读取本仓库 GitHub Releases 的 `latest.json`（壳同时兼容旧版 `latest.yml`）。发新版的完整流程：

```powershell
# 1. 改 desktop-tauri\tauri.conf.json 的 version（例如 1.0.5）
# 2. 打包（默认在 %TEMP% 构建再拷回 publish\releases，见脚本注释）
powershell -ExecutionPolicy Bypass -File scripts\Build-TauriInstaller.ps1
# 3. 建 GitHub Release 并上传 latest.yml + 安装包 + blockmap
powershell -ExecutionPolicy Bypass -File scripts\Publish-Release.ps1 -Version 1.0.5
```

客户端启动 20 秒后自动查一次，之后每 6 小时复查；也可在「设置 → 关于/更新」或菜单「帮助 → 检查更新」手动触发。
更新源可覆盖（优先级从高到低）：环境变量 `MAF_UPDATE_URL` → 用户数据目录下的 `update-feed.json`（`{"url":"..."}`）→ 安装包内置的 GitHub 地址。

> **国内网络提示**：`github.com` 在部分网络下不可直连时，可让客户端走代理启动
> `MyFirstMafAgent.exe --proxy-server=http://127.0.0.1:7897`，或用 `MAF_UPDATE_URL` 指向任意可访问的静态目录
> （generic 源，放 latest.yml + 安装包即可）。

## 文档

| 文档 | 内容 |
| --- | --- |
| [`ARCHITECTURE.md`](ARCHITECTURE.md) | 系统架构、模块划分与关键设计决策 |
| [`PROJECT_DOCUMENTATION.md`](PROJECT_DOCUMENTATION.md) | 已实现功能的代码落点索引，按文件逐个说明职责 |
| [`docs/DEPLOYMENT.md`](docs/DEPLOYMENT.md) | 跨平台部署口径：三种交付形态、平台矩阵、原生工具解析规则 |
| [`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md) | **云服务器部署与 MCP 接入**：安全清单、Docker/systemd/Windows 三种形态、密钥生命周期 |
| [`docs/MCP-REMOTE-DESIGN.md`](docs/MCP-REMOTE-DESIGN.md) | **远程 MCP 与云端安全设计**：Desktop/Server 双形态、启动守卫、`maf_`→`zjp_` 迁移路径、审计保留与分区、备份恢复、日志脱敏、多副本限流 |
| [`docs/MCP-ACCESS.md`](docs/MCP-ACCESS.md) | MCP 接入速查：三步接入、能力词表、排错 |
| [`docs/MCP-INTEGRATION-MANUAL.md`](docs/MCP-INTEGRATION-MANUAL.md) | MCP 两个方向（服务端 / 客户端）的完整说明书 |
| [`docs/JOBS.md`](docs/JOBS.md) | 任务中心：并发、配额、租约、重试与事件流 |
| [`docs/PLUGIN-DEVELOPER-MANUAL.md`](docs/PLUGIN-DEVELOPER-MANUAL.md) | 插件开发说明书：15 分钟上手、manifest 字段、能力、打包发布 |
| [`docs/PLUGIN-LIFECYCLE.md`](docs/PLUGIN-LIFECYCLE.md) | 插件生命周期与安全口径（核心侧如何校验、隔离、审计） |
| [`desktop-tauri/README.md`](desktop-tauri/README.md) | 桌面壳：启动/退出时序、本地代理、自动更新与数据路径 |

## 仓库结构

```
MyFirstMafAgent.Api/          ASP.NET Core 后端（组合根 ApiHost + Hosting/ 模块化注册）
  Hosting/                    启动顺序、中间件管线、数据库初始化、MCP 准入闸门、安全
  Domain/                     领域模型与纯函数策略（可脱库穷举测试）
  Application/                用例层（客户端管理、检索路由、索引生命周期…）
  Endpoints/                  REST 端点（Minimal API）
  Mcp/                        MCP 工具实现（知识库 / 文件 / 分身 / 聊天历史）
  Plugins/                    插件运行时与隔离
  Infrastructure/             SqlSugar 持久化、便携 PostgreSQL、Embedding、日志
  ExternalTools/              原生二进制（随仓库分发，ffmpeg 走 Git LFS）
MyFirstMafAgent.Api.Tests/    xUnit 测试
MyFirstMafAgent.Plugins.Sdk/  插件 SDK（第三方插件引用）
FrontEnd/myfist-agent/        Vue 3 + TS + Vite 前端
desktop-tauri/                Tauri 2 壳（Rust）与 NSIS 打包配置
scripts/                      构建、发布与验证脚本
samples/                      示例插件
docs/                         文档
```

## 安全模型

| 面 | 使用者 | 凭据 | 说明 |
| --- | --- | --- | --- |
| `/api` | 界面 | `X-Api-Token` 或网页登录会话 Cookie | 桌面：一次性令牌由本地代理注入、不落盘；服务端：首次用长期密钥初始化管理员账号（昵称/账号/密码），之后账号密码登录换取 HttpOnly Cookie，也支持反向代理注入 `X-Api-Token` |
| `/mcp` | 外部 Agent | `X-Api-Key` / `Bearer` | 长期密钥，只存 SHA-256 哈希 + 前缀，明文仅创建时出现一次 |
| 静态资源 | 浏览器 | 无 | 首页与 `assets/*` |

其它安全能力：插件进程隔离 + 清单签名校验、SSRF 防护（含云元数据地址段）、
`/api/desktop/*` 回环限制、全局安全响应头、`Server` 头隐藏、请求体上限。

细节与部署清单见 [`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md)。

## 许可

本项目默认保留所有权利。如需引用或二次分发，请先通过 Issue 联系作者。
