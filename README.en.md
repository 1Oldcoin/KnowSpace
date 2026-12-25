<div align="center">

# KnowSpace · 知间

**A local-first personal knowledge base** — ingest your materials, retrieve with vectors, ask questions with citations, and expose the knowledge base to external AI tools over MCP.

[中文](README.md) · [English](README.en.md)

[![Release](https://img.shields.io/badge/release-1.0.6-2ea44f)](https://github.com/1Oldcoin/KnowSpace/releases/tag/v1.0.6)
[![.NET](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![Vue](https://img.shields.io/badge/Vue-3.5-42b883?logo=vuedotjs&logoColor=white)](https://vuejs.org/)
[![Tauri](https://img.shields.io/badge/Tauri-2-24C8DB?logo=tauri&logoColor=white)](https://tauri.app/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-17%20%2B%20pgvector-4169E1?logo=postgresql&logoColor=white)](https://www.postgresql.org/)
[![Platform](https://img.shields.io/badge/platform-Windows%20%7C%20Linux%20%7C%20Docker-lightgrey)]()

</div>

> **Naming**: the product is **知间 (KnowSpace)**; the GitHub repository is **KnowSpace**; internal code identifiers keep the historical name `MyFirstMafAgent` (assembly, executable, env-var prefix `MAF_`). They all refer to the same project.

---

## What it is

Collect the study material scattered across your disk (PDF, Word, Markdown, images, audio, video) into a local knowledge base. The app parses, chunks and embeds everything automatically, then answers natural-language questions with **citations back to the source text** — click a citation and jump to the exact passage.

How it differs from "upload your files to a cloud AI":

- **Your data stays yours.** Original files live on your disk; metadata, chunks and vectors live in a bundled PostgreSQL. Nothing passes through third-party storage.
- **Answers are traceable.** Every conclusion carries a quoted snippet and a similarity score; audio/video citations jump to the exact timestamp.
- **Capabilities can be shared — under control.** External AI tools connect over MCP with per-client capabilities, tool whitelists, knowledge-base scopes, rate limits and a full audit trail.

### How retrieval works (hybrid RAG)

The question is not "find similar sentences" but "understand the meaning **and** match the exact term". Retrieval therefore runs **two recall paths → RRF fusion → rerank → cited generation**:

```mermaid
graph LR
    Q["Question"] --> V["Vector recall<br/>pgvector cosine similarity"]
    Q --> L["Lexical recall<br/>pre-tokenization + PG full-text ts_rank"]
    V --> F["RRF fusion<br/>Σ 1/(k + rank)"]
    L --> F
    F --> R["Rerank<br/>lexical coverage + fused rank/cosine prior"]
    R --> C["Cited answer<br/>snippet · similarity · timestamp"]
```

| Stage | Implementation | Purpose |
| --- | --- | --- |
| **Vector recall** | pgvector `vector` column + cosine distance; query vectors come from an in-process BGE ONNX model (`bge-small-zh-v1.5`) or an external embedding API | Catches "similar meaning": paraphrases, synonyms, cross-lingual phrasing |
| **Lexical recall** | CJK tokenization written to `kb_chunks.lexical_tokens`, PostgreSQL `to_tsvector('simple', …)` + GIN expression index, ordered by `ts_rank` | Catches "the term must appear": product codes, error codes, names, rare terms |
| **Fusion (RRF)** | `score(d) = Σ 1 / (k + rank_i(d))`, default `k = 60`; a chunk recalled by both paths is kept once and flagged with its sources | Merges the two rankings regardless of score scale |
| **Rerank** | Adds "lexical coverage" on top of the fused result, weight `RerankLexicalWeight = 0.65`; candidate pool of 60 by default | Lifts chunks that rank low but actually answer the question |
| **Abstain** | `AbstainEnabled` is off by default; the prompt tells the model to answer "not in the material" | States a missing answer clearly instead of fabricating citations |

So "hybrid RAG" here means: **vector + lexical recall, fused into one ranking with RRF (Reciprocal Rank Fusion), reranked by lexical coverage, and finally the matched source snippets plus similarity are handed to the model for the answer.**

Two usage rules:

- **The retrieval mode is explicit**: `hybrid` (pure RRF), `vector`, `lexical`, `rerank` (fusion + rerank).
- **Vectors are never reused across models**: every index is bound to an embedding-model fingerprint and dimension; a mismatch fails fast instead of silently mixing vector spaces.

## Features

| Module | Capabilities |
| --- | --- |
| **My materials** | Upload PDF / DOCX / TXT / MD / HTML / common images / video / audio (MP3, WAV, M4A, AAC, OGG, OPUS, FLAC, WEBA, AMR); progress, summaries, failure reasons; image thumbnails and inline audio playback on cards |
| **Multiple knowledge bases** | Create, switch and delete knowledge bases (one click in the sidebar; deletion also cleans up documents, chunks, vectors, notes, topics, Q&A history and files on disk); a default knowledge base is the fallback target and cannot be deleted |
| **AI Q&A** | Hybrid retrieval (vector + lexical, RRF fusion) + rerank; cited answers; tool-augmented mode (web search, local file access); Q&A history with create/rename/bulk-delete/Markdown export |
| **Study notes** | Note CRUD, pinning, reverse lookup of citations by document, export; save a Q&A answer as a note in one click |
| **Topics** | Group materials by topic with sidebar filtering linked to the materials page; deleting a topic only removes the grouping, not the materials |
| **AI companion** | Import general chat logs (UTF-8 JSON/TXT), generate a style profile, and chat independently based on historical samples |
| **AI persona** | Feed diaries, chat logs, personality and appearance descriptions; distill reusable persona insights and answer "what would I do" in first person |
| **Job center** | Concurrent scheduling of long tasks, per-type quotas, leases and retries, event stream |
| **Todo reminders** | Global todos (not scoped to a knowledge base); three recurrence modes: none / daily / custom weekdays; lead time, mute, pause; desktop notification at due time; let AI draft todos from a sentence or a whole timetable, review, then create in bulk |
| **Plugin platform** | Separate subprocess + JSON-RPC over stdio; Windows AppContainer isolation; manifest signature checks, permission grants, call quotas, audit |
| **MCP** | Both a **server** (expose the knowledge base to Cursor / Claude / your own agents) and a **client** (let the chat model call external MCP tools). Integrations are managed in "Settings → Connected AI tools" — create clients, set capabilities and tool whitelists, scope visible knowledge bases, rotate keys, review call stats and audit logs, no curl needed |

## Architecture

```mermaid
graph TD
    A["Vue 3 + TypeScript + Vite<br/>Upload / materials / notes / Q&A / companion UI"]
    B["Tauri main process<br/>window · dedicated port · one-time token · sidecar lifecycle"]
    C["ASP.NET Core (.NET 10)<br/>API · validation · MAF agent · RAG orchestration"]
    D["Background jobs<br/>parse → chunk → embed · FFmpeg + Whisper transcription"]
    E["Local file system<br/>originals / uploads"]
    F["PostgreSQL 17 + pgvector<br/>metadata · chunks · vectors · notes · audit"]
    G["Model layer<br/>configurable online API or local service · in-process BGE ONNX inference"]

    A -->|HTTP / JSON| B
    B -->|spawn sidecar| C
    C --> D
    C --> E
    C --> F
    C --> G
```

**Key design decisions**

- **The backend is one unit**: API + native tools + embedding model ship as a single distributable (on Windows it bundles portable PostgreSQL and ffmpeg; on Linux those come from system packages, see "Option 3"). Install once, run immediately — users never install a database themselves.
- **Tauri is only a shell**: it handles the window, port allocation, token injection and subprocess lifecycle, with no business logic. The same backend also runs as a console app or a container. If the backend is lost (crash / killed by security software) it reconnects automatically; the frontend always talks to the shell's local reverse proxy, so a new backend port does not reload the page.
- **Single composition root**: the desktop host and the console host share the same startup flow and HTTP pipeline.
- **Fast startup path**: when the database schema is unchanged, DDL and catalog queries are skipped and the backend is ready within a second or two.

## Getting started

### Option 1: Windows installer (easiest)

Download `Zhijian-x.y.z-setup.exe` from [Releases](https://github.com/1Oldcoin/KnowSpace/releases) (installs as "知间-本地知识库") and double-click.

- Installs to `%LOCALAPPDATA%\Programs\Zhijian`; per-user, no administrator required
- User data lives in `%LOCALAPPDATA%\MyFirstMafAgentData` and survives uninstall
- First launch initializes the portable database in the background (~5–10 s); later launches take ~1.5 s

Each release ships the following artifacts:

| Artifact | For |
| --- | --- |
| `Zhijian-x.y.z-setup.exe` | Windows desktop (bundled portable PostgreSQL, double-click and go) |
| `Zhijian-linux-x64-x.y.z.tar.gz` | Full Linux build (self-contained API + web UI + `deploy/linux`; no .NET needed on the target; PostgreSQL installed by `install.sh`) |
| `Zhijian-linux-x64-x.y.z-minimal.tar.gz` | Minimal Linux build (API only, no web UI; for API-only / reverse-proxy deployments) |

`latest.json` (or the legacy `latest.yml`) and `.blockmap` are only used by desktop auto-update; manual deployments can ignore them.

### Option 2: Docker (Linux server, all-in-one)

```bash
# Get the source
git clone https://github.com/1Oldcoin/KnowSpace.git && cd KnowSpace

cp .env.example .env      # then edit: LLM_API_KEY (required) / MAF_SERVER_TOKEN (required, otherwise startup is refused) / PG_PASSWORD / PUBLIC_BASE_URL
docker compose up -d --build   # one container: API + web UI + PostgreSQL 17 + pgvector
```

First start runs `initdb` plus the full schema creation, about 30–90 s (`docker compose logs -f app` shows progress).

> **Browser UI**: with `MAF_SERVER_TOKEN` configured, opening the page first asks for that key to initialize the admin account (nickname, username, password). After that, sign in with the username and password; the key is no longer used for direct web login. (The desktop client needs no key because its local proxy injects a one-time token.) You can still create keys and call tools with curl ([`docs/MCP-ACCESS.md`](docs/MCP-ACCESS.md) §4.4) or inject `X-Api-Token` from a reverse proxy ([`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md) §3.1).

`LLM_API_KEY` is **required** (DeepSeek or any OpenAI-compatible endpoint). Upload, chunking and embedding still work without it; only Q&A and summarization fail with a 401 at call time. The startup log also prints a warning naming the missing setting.

Two deployment shapes, pick one:

| Command | Shape | Notes |
| --- | --- | --- |
| `docker compose up -d --build` | **All-in-one (default)** | API + web UI + PG17 + pgvector in one container, data in the `maf-app-data` volume |
| `docker compose --profile external up -d --build` | External DB | Two containers, `api` + `db` (pgvector image); suits independent backup / scaling |

The image is `zhijian-api:integrated`; the compose project name is fixed to `zhijian` (`name:` at the top of `docker-compose.yml`), so the volume is `zhijian_maf-app-data` regardless of the clone directory.

Switching between internal and external database needs no rebuild: change `PortablePostgres__Enabled` and `ConnectionStrings__KnowledgeBase` only.

Self-check (works inside the container or on bare metal, curl only):

```bash
docker compose exec app bash /app/scripts/Test-IntegratedStack.sh --pg-password "$PG_PASSWORD"
```

> Default binding is `127.0.0.1` only. **Read [`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md) before exposing it publicly** — you need a reverse proxy and TLS.

### Option 3: Linux bare metal (systemd, no Docker)

Linux ships **two** self-contained tar.gz builds (no .NET needed on the target):
`Zhijian-linux-x64-x.y.z.tar.gz` from [Releases](https://github.com/1Oldcoin/KnowSpace/releases)
is the full build (web UI + `deploy/linux`), and `Zhijian-linux-x64-x.y.z-minimal.tar.gz` is the minimal
build (API only, no frontend assets, for API-only / reverse-proxy deployments). No local packaging needed.

```bash
scp Zhijian-linux-x64-1.0.5.tar.gz user@host:/tmp/
ssh user@host
tar xzf /tmp/Zhijian-linux-x64-1.0.5.tar.gz -C /tmp/
sudo bash /tmp/Zhijian-linux-x64/deploy/linux/install.sh --source /tmp/Zhijian-linux-x64/app
```

Installs to `/opt/myfirstmafagent`, data in `/var/lib/myfirstmafagent`, configuration in `/etc/myfirstmafagent/myfirstmafagent.env`.
`deploy/linux/README-LINUX.md` is the full installation guide.

<details>
<summary>Repackaging from source (needs .NET 10 SDK + Node 22)</summary>

```powershell
.\scripts\Publish-Portable.ps1 -Target console -Runtime linux-x64
# output: publish\console-linux-x64\ (~310 MB, flat layout)
```

The release package additionally bundles `deploy/linux/` and `scripts/Test-IntegratedStack.sh` and places
the backend under an `app/` subdirectory, so `--source` differs between layouts: use
`--source /tmp/console-linux-x64` for a raw copy and `--source /tmp/Zhijian-linux-x64/app` for the release package.

</details>

> **The two Linux builds differ only in frontend static files**: the full build serves the frontend from `wwwroot/`;
> the minimal build keeps only the API and background capabilities. The Tauri shell only ships with the Windows installer.
>
> On bare metal, configure `MAF_SERVER_TOKEN` to initialize the admin account in the browser and then sign in with username and password; you can also use a reverse proxy that injects `X-Api-Token` (`docs/CLOUD-DEPLOYMENT.md` §3.1) or manage it with curl (`docs/MCP-ACCESS.md` §4.4).

The Linux database runtime is installed by `install.sh`:

1. **PostgreSQL / pgvector from system packages**: Linux builds do not bundle database binaries; `install.sh`
   installs `postgresql-17` + `postgresql-17-pgvector` with apt and points `PortablePostgres__BinDirectory`
   at `/usr/lib/postgresql/17/bin`.
2. **Manual startup needs explicit paths**: running `./Zhijian.Api` without `install.sh` requires the database
   binary directory and data root:

   ```bash
   export PortablePostgres__BinDirectory=/usr/lib/postgresql/17/bin
   export PortablePostgres__RootDirectory=/var/lib/myfirstmafagent
   ./Zhijian.Api --urls http://127.0.0.1:5056
   ```

   Or disable the built-in database and use an external PostgreSQL (`PortablePostgres__Enabled=false` + `ConnectionStrings__KnowledgeBase`).

### Option 4: Development from source

Prerequisites: **.NET 10 SDK**, **Node.js 22.18+ or 24.12+**

```bash
# Backend (first run performs initdb on the portable database)
dotnet run --project MyFirstMafAgent.Api
# → http://127.0.0.1:5056

# Frontend hot reload (separate terminal)
cd FrontEnd/myfist-agent
npm install
npm run dev
# → http://localhost:5173 (already in the CORS allowlist)
```

Build the frontend and let the backend serve it:

```bash
cd FrontEnd/myfist-agent && npm run build
# copy dist/{index.html,assets} into MyFirstMafAgent.Api/wwwroot
```

Desktop shell:

```bash
cd desktop-tauri
npm install
npm run dev        # Tauri + Vite dev shell
# build the NSIS installer from the repo root: scripts\Build-TauriInstaller.ps1
```

**Native tools**: ffmpeg / the embedding model / portable PostgreSQL under `MyFirstMafAgent.Api/ExternalTools/` **ship with the repository**, so a clone is ready to use:

- `ExternalTools/Embedding/` (bge-small-zh-v1.5, ~90 MB) and `ExternalTools/pgSQL/` (portable PostgreSQL, ~65 MB) are regular git objects — available right after clone.
- The three exes in `ExternalTools/ffmpeg/` (ffmpeg / ffplay / ffprobe, ~100 MB each) exceed GitHub's 100 MiB per-file limit and use **Git LFS**.

Install git-lfs before cloning, otherwise those three exes are only tiny pointer files:

```bash
winget install GitHub.GitLFS
git lfs install
git clone https://github.com/1Oldcoin/KnowSpace.git
```

Already cloned without LFS? Run `git lfs pull` inside the repo. To fetch only ffmpeg, you can also use the assembly script:

```powershell
powershell -ExecutionPolicy Bypass -File scripts\Download-ExternalTools.ps1 -Target ffmpeg
```

The two native tools cover different capabilities:

- **ffmpeg** handles video / audio parsing (bundled as a static binary in the container image; installed via apt on bare-metal Linux).
- **Portable PostgreSQL** is the default database; you can also point `PortablePostgres__BinDirectory` at a system install's `bin`, or set `PortablePostgres__Enabled=false` and use an external connection string.

Runtime data (`App_Data/pgdata`, `App_Data/uploads`) is not in the repository. First startup runs `initdb` and creates the schema, so `dotnet run` on a fresh clone gives you a clean, working database.

## Connecting the knowledge base to external AI (MCP)

Three steps. First create a key in the app under "Settings → AI tools & MCP → Manage connected clients" (the plaintext is shown once), or fine-tune capabilities / tool whitelists / visible knowledge bases under "Connected AI tools" in the left navigation:

```jsonc
// Cursor: ~/.cursor/mcp.json
{
  "mcpServers": {
    "knowspace": {
      "url": "https://knowspace.example.com/mcp",   // http://127.0.0.1:5056/mcp locally
      "headers": { "X-Api-Key": "maf_xxxxxxxxxxxxxxxx" }
    }
  }
}
```

```bash
# Or talk JSON-RPC directly
curl -X POST http://127.0.0.1:5056/mcp \
  -H "Content-Type: application/json" \
  -H "X-Api-Key: maf_xxxxxxxxxxxxxxxx" \
  -d '{"jsonrpc":"2.0","id":1,"method":"tools/list"}'
```

**The authorization model narrows in three levels:**

```
Capabilities (knowledge:read / knowledge:write / workspace:* / files:* / avatar:* / chat:read / todo:*)
  └→ Tool whitelist (optional, narrows to specific tool names)
      └→ Knowledge-base whitelist (optional, limits which bases can be touched)
```

On top of that: per-client token-bucket rate limiting, IP-based lockout after auth failures, and a full call audit.
**Tools not in the list are denied by default** — forgetting to register a new tool makes it unavailable, not open to everyone.

Besides the knowledge base, `todo:read` / `todo:write` let external AI read and write your **todos** (`todo_list` / `todo_create` /
`todo_update` / `todo_snooze`), so requests like "move my Wednesday 2 p.m. meeting to 4" can land directly.
It is deliberately separated from `knowledge:*`: a calendar reveals where you work and when you see a doctor, painting a clearer picture of what you do than your documents.

Full reference: [`docs/MCP-ACCESS.md`](docs/MCP-ACCESS.md) (quick reference) · [`docs/MCP-INTEGRATION-MANUAL.md`](docs/MCP-INTEGRATION-MANUAL.md) (complete manual)

## Todo reminders (desktop behavior)

Todos are **global**, not isolated per knowledge base — "what do I need to do today" should not be split into pieces.

**Closing the window no longer quits the app.** The × in the top-right collapses the main window to the system tray; double-click the tray icon to reopen it, and the context menu can pause reminders or really quit. If you prefer not to keep it resident, turn off "Minimize to tray on close" in "Settings → General" — then closing the window quits immediately (no reminders after quitting unless a scheduled task still holds the wake time).

**Notification delivery order at due time**: system notification (bottom-right) → tray balloon → log entry only.
This three-level fallback means notifications disabled by the OS or security software still produce a reaction.

**How does it remind me when the app is not running?** The desktop build maintains **one** Windows scheduled task (fixed name `Zhijian-TodoNext`) that does exactly one thing: at the time of the next reminder it starts the app with `--background` (tray only, no main window), and the app immediately delivers any due reminders. The task is re-armed after every todo change, deleted when there are no todos, and cleaned up on uninstall.

**Creating todos with AI**: click "AI create" in the top-right of the todo page, paste a sentence or a whole timetable, and click "Recognize" to get a **draft**. Edit and tick items one by one; nothing is written until you confirm. Nothing is persisted during recognition — fix whatever is inaccurate, then create. If no model key is configured, the page explains why; manual creation is unaffected.

**Export**: the "Export" button in the toolbar saves Markdown (for notes) or CSV (for spreadsheets). Files carry a UTF-8 BOM so Excel opens them without mojibake.

> On Linux bare metal and Docker deployments, todo capability is exposed through the API: data and the scheduler keep working, and reminder events can be consumed from
> `GET /api/todos/events` (SSE) or `GET /api/todos/due`.

## Desktop auto-update

The installer reads `latest.json` from this repository's GitHub Releases (the shell also accepts the legacy `latest.yml`). Full release flow:

```powershell
# 1. Bump version in desktop-tauri\tauri.conf.json (e.g. 1.0.5)
# 2. Build (builds under %TEMP% and copies back to publish\releases by default, see script comments)
powershell -ExecutionPolicy Bypass -File scripts\Build-TauriInstaller.ps1
# 3. Create a GitHub Release and upload latest.yml + installer + blockmap
powershell -ExecutionPolicy Bypass -File scripts\Publish-Release.ps1 -Version 1.0.5
```

The client checks once 20 seconds after startup and every 6 hours afterwards; you can also trigger it manually from "Settings → About/Update" or "Help → Check for updates".
The update source can be overridden (highest priority first): env var `MAF_UPDATE_URL` → `update-feed.json` in the user data directory (`{"url":"..."}`) → the GitHub address baked into the installer.

> **Mainland-China network note**: if `github.com` is unreachable on your network, start the client through a proxy
> with `MyFirstMafAgent.exe --proxy-server=http://127.0.0.1:7897`, or point `MAF_UPDATE_URL` at any reachable static
> directory (generic source: put latest.yml + installer there).

## Documentation

| Document | Contents |
| --- | --- |
| [`ARCHITECTURE.md`](ARCHITECTURE.md) | System architecture, module boundaries and key design decisions |
| [`PROJECT_DOCUMENTATION.md`](PROJECT_DOCUMENTATION.md) | Code-location index of implemented features, file by file |
| [`docs/DEPLOYMENT.md`](docs/DEPLOYMENT.md) | Cross-platform deployment: three delivery shapes, platform matrix, native-tool resolution |
| [`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md) | **Cloud deployment & MCP access**: security checklist, Docker/systemd/Windows shapes, key lifecycle |
| [`docs/MCP-REMOTE-DESIGN.md`](docs/MCP-REMOTE-DESIGN.md) | **Remote MCP and cloud security design**: Desktop/Server profiles, startup guards, `maf_`→`zjp_` migration, audit retention and partitioning, backup/restore, log redaction, multi-replica rate limiting |
| [`docs/MCP-ACCESS.md`](docs/MCP-ACCESS.md) | MCP quick reference: three-step access, capability vocabulary, troubleshooting |
| [`docs/MCP-INTEGRATION-MANUAL.md`](docs/MCP-INTEGRATION-MANUAL.md) | Complete manual for both MCP directions (server / client) |
| [`docs/JOBS.md`](docs/JOBS.md) | Job center: concurrency, quotas, leases, retries and event stream |
| [`docs/PLUGIN-DEVELOPER-MANUAL.md`](docs/PLUGIN-DEVELOPER-MANUAL.md) | Plugin developer manual: 15-minute start, manifest fields, capabilities, packaging |
| [`docs/PLUGIN-LIFECYCLE.md`](docs/PLUGIN-LIFECYCLE.md) | Plugin lifecycle and security model (how the core validates, isolates and audits) |
| [`desktop-tauri/README.md`](desktop-tauri/README.md) | Desktop shell: startup/exit sequence, local proxy, auto-update, data paths |

## Repository layout

```
MyFirstMafAgent.Api/          ASP.NET Core backend (composition root ApiHost + modular Hosting/)
  Hosting/                    startup order, middleware pipeline, DB initialization, MCP gate, security
  Domain/                     domain models and pure-function policies (exhaustively testable without a DB)
  Application/                use-case layer (client management, retrieval routing, index lifecycle…)
  Endpoints/                  REST endpoints (Minimal API)
  Mcp/                        MCP tool implementations (knowledge / files / persona / chat history)
  Plugins/                    plugin runtime and isolation
  Infrastructure/             SqlSugar persistence, portable PostgreSQL, embedding, logging
  ExternalTools/              native binaries (bundled with the repo, ffmpeg via Git LFS)
MyFirstMafAgent.Api.Tests/    xUnit tests
MyFirstMafAgent.Plugins.Sdk/  plugin SDK (referenced by third-party plugins)
FrontEnd/myfist-agent/        Vue 3 + TS + Vite frontend
desktop-tauri/                Tauri 2 shell (Rust) and NSIS packaging config
scripts/                      build, release and verification scripts
samples/                      sample plugins
docs/                         documentation
```

## Security model

| Surface | Used by | Credential | Notes |
| --- | --- | --- | --- |
| `/api` | UI | `X-Api-Token` or web login session cookie | Desktop: one-time token injected by the local proxy, never persisted; server: use the long-lived key once to initialize the admin account (nickname/username/password), then sign in with username and password for an HttpOnly session cookie; reverse-proxy `X-Api-Token` injection still works |
| `/mcp` | External agents | `X-Api-Key` / `Bearer` | Long-lived key; only the SHA-256 hash + prefix are stored, plaintext shown once at creation |
| Static assets | Browser | none | Landing page and `assets/*` |

Other security capabilities: plugin process isolation + manifest signature checks, SSRF protection (including cloud metadata ranges),
loopback restriction on `/api/desktop/*`, global security response headers, `Server` header hiding, request body limits.

See [`docs/CLOUD-DEPLOYMENT.md`](docs/CLOUD-DEPLOYMENT.md) for details and the deployment checklist.

## License

All rights reserved. For quoting or redistribution, please contact the author via an Issue first.
