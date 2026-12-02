# Aemeath 桌面宠物与个人 AI 助手

[![CI](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/ci.yml/badge.svg?branch=main)](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/ci.yml)
[![Security & Supply Chain](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/security.yml/badge.svg?branch=main)](https://github.com/RickyT715/Aemeath_Desktop_Pet/actions/workflows/security.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 8](https://img.shields.io/badge/.NET-8.0-512BD4.svg)](https://dotnet.microsoft.com/download/dotnet/8.0)
[![Python 3.11+](https://img.shields.io/badge/Python-3.11%2B-3776AB.svg)](python-backend/pyproject.toml)

[English](README.md) | 中文

Aemeath 是一款以 Windows 为首要平台、坚持**本地优先与隐私可控**的个人 AI 助手与桌面陪伴应用，基于 **.NET 8 / WPF** 构建，并支持可选的 **FastAPI / LangGraph** Python 边车。它整合了可随时关闭的桌面宠物（支持一键切换**工作电脑模式 / 隐藏桌宠**）、六大功能标签页的 **Command Center 命令中心**、**V7 单轨统一向量与隐私分级记忆系统**（L0–L3 情境完整性 + AES-256-GCM 静态加密 + 云端可逆假名化）、本地离线知识库 RAG v3、AI 每日日程规划器、即插即用插件系统（飞书助手、内置活动追踪、番茄钟）、AES-256-GCM 跨机同步、Antigravity 上下文桥接以及多引擎语音合成/识别。

核心助手能力——每日简报、自然语言提醒、本地知识库检索、V7 统一记忆中心、审批制本地动作与离线回复——**无需安装 Python 或任何云端 API 密钥即可 100% 离线运行**。

> **图文版架构白皮书（PDF）**：关于当前 V7 记忆系统的五层全景架构、嵌入式向量库、四路 RRF 混合召回、L0–L3 隐私矩阵、选项 A 分级写入、选项 B 云端可逆假名化、Schema v7 数据字典与日常操作速查，请参阅 **[`docs/Aemeath_V7_Memory_System_Guide.pdf`](docs/Aemeath_V7_Memory_System_Guide.pdf)**。

## 目录

- [核心亮点](#核心亮点)
- [快速开始](#快速开始)
- [使用 Aemeath](#使用-aemeath)
- [V7 统一向量与隐私分级记忆系统](#v7-统一向量与隐私分级记忆系统)
- [系统架构](#系统架构)
- [功能与即插即用插件系统](#功能与即插即用插件系统)
- [Python AI 边车与 MCP](#python-ai-边车与-mcp)
- [数据存储、隐私与安全边界](#数据存储隐私与安全边界)
- [项目结构](#项目结构)
- [测试与 CI/CD](#测试与-cicd)
- [当前边界说明](#当前边界说明)
- [设计文档](#设计文档)
- [贡献、开源协议与版权声明](#贡献开源协议与版权声明)

## 核心亮点

| 模块 | 当前已落地能力 |
|---|---|
| **V7 统一记忆系统** | 单轨 SQLite `assistant.db`（Schema v7）、旧版 JSON 一次性自动无损迁移、嵌入式向量库（`qwen3-embedding:0.6b` MRL-512 SQ8 SIMD + 离线双语概念哈希）、4 路 RRF 混合召回、`L0–L3` 隐私分级、AES-256-GCM 静态加密、**选项 B** 云端可逆假名化、**选项 A** L2 待确认队列、MIRIX-2.0 **L3 极密保险库**、AutoDream 离线整理与 `MemScene` 主题聚类 |
| **命令中心（6 大标签页）** | `Today`（今日简报、提醒、AI 日程规划、飞书同步）、`Conversation`（多会话 SQLite 历史、KV-Cache 上下文预算表、`/compact` 锚点压缩、Antigravity 桥接、按键语音）、`Knowledge & Feeds`（本地 RAG v3 + 只读 `.ics`/`.eml`/`.mbox`）、`Tasks & Approvals`（R0–R4 风险审批、Diff 预览、撤销回执、主动自动化规则）、`Memory Center`（L0–L2 级别切换、待审批 L2 队列、L3 保险库、导出 `MEMORY.md`）、`Privacy & Diagnostics` |
| **统一人格与工作电脑模式** | `PersonaService` 统一人格源覆盖桌宠聊天、命令中心、屏幕感知与 Python 边车；一键**工作电脑模式（Pet-Off）**可关闭桌宠悬浮窗、截图感知、活动追踪与主动搭话，同时完整保留日程规划、提醒、知识库与飞书助手 |
| **即插即用插件系统** | 按设备隔离保存插件开关至本机 `device-profile.json`（内置活动追踪、飞书助手、番茄钟管道、配套程序启动器），家用电脑与工作电脑可启用不同插件组合 |
| **本地知识库 (RAG v3)** | 允许目录白名单监控，结合 FTS5（CJK 双字切片）+ `Qwen3-Embedding-0.6B` SQ8 + RRF + `Qwen3-Reranker-0.6B`，附精确行号引用并自动脱敏密钥 |
| **跨机多设备同步** | 基于任意云盘同步文件夹（OneDrive / iCloud / Syncthing / NAS）按设备写独立 JSONL 快照，零数据库锁冲突；支持 **PBKDF2 + AES-256-GCM 端到端加密**、跨机自动用目标设备 DPAPI 密钥重加密 L2、墓碑跨机必胜，且永不同步 L3 保险库 |
| **安全与外发治理** | `LocalOnly` / `Hybrid` / `Cloud` 三档执行策略、**Windows DPAPI `secrets.vault`**（`config.json` 零明文密钥）、`<untrusted_data>` 隔离与 CaMeL 防投毒守卫、本地回环 Bearer Token 鉴权 |

## 快速开始

### 环境要求

- Windows 10 或 11
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)
- 可选：[Ollama](https://ollama.com/)（推荐拉取 `qwen3-embedding:0.6b` / `qwen3-reranker:0.6b` / 本地对话模型），实现纯本地神经向量检索与零出网对话
- 可选：仅在启用 FastAPI / LangGraph 边车时需要 Python 3.11+

### 运行 WPF 应用

```powershell
git clone https://github.com/RickyT715/Aemeath_Desktop_Pet.git
cd Aemeath_Desktop_Pet
.\run.bat
```

或使用 .NET CLI 直接运行：

```powershell
dotnet run --project src/AemeathDesktopPet
```

首次启动会自动初始化 `%LOCALAPPDATA%\AemeathDesktopPet\assistant.db`（Schema v7）、Windows DPAPI `secrets.vault`、`config.json` 与 `device-profile.json`。若检测到旧版 JSON 记忆文件，系统会自动执行一次性无损迁移，并将旧文件安全备份为 `*.migrated.bak`。

### 可选：配置 Python AI 边车

```powershell
cd python-backend
py -3.11 -m venv .venv
.\.venv\Scripts\Activate.ps1
python -m pip install -e ".[dev]"
python -m aemeath_agent.main
```

`pyproject.toml` 已包含 `langgraph-checkpoint-sqlite`。由 WPF 宿主托管启动（`SidecarIntegrationService`）时，双向回环接口会自动启用随机 **Bearer 鉴权令牌**，并通过 `AEMEATH_DATA_DIR` 共享同一份权威 `assistant.db`。

> 验证边车启动时请勿只依赖 `/health`：未配置 LLM 凭证时 FastAPI 仍可能以降级模式返回健康，请同时测试 `/agent/invoke` 或运行 Python 测试套件。

## 使用 Aemeath

- **打开命令中心**：通过系统托盘图标、桌宠右键菜单或快捷输入唤起。
- **常用自然语言指令**：
  - 提醒：`"remind me in 20m to stretch"`、`"明天上午9点提醒我开项目复盘会"`
  - 今日简报与 AI 日程规划：`"daily brief"`、`"帮我规划今天的日程"`
  - 显式记忆管理：`"记住我对花生严重过敏"`、`"remember that I prefer dark mode"`、`"忘掉花生过敏"`
  - 可撤销动作（进入 **Tasks & Approvals** 审批后执行）：`"save note 标题: 正文"`、`"发飞书消息 ..."`
  - 上下文控制：`"/compact"`（无损锚点压缩）、`"/antigravity <消息>"`（携带上下文发送至 Antigravity）
- **桌面宠物交互**（开启桌宠时）：单击互动、悬停 2 秒开心、拖动定位、双击聊天、右键菜单；在公司电脑可在设置中一键切换 **Work Mode（关闭桌宠）**。

## V7 统一向量与隐私分级记忆系统

> 含 5 张全矢量架构图、数据字典与完整操作速查的 6 页白皮书见：**[`docs/Aemeath_V7_Memory_System_Guide.pdf`](docs/Aemeath_V7_Memory_System_Guide.pdf)**

所有入口——命令中心、桌宠对话（`MemoryBridgeService`）、Antigravity 桥接、跨机同步与 Python 边车（`save_memory.py` / `retrieve_memory.py` / `/memory/*`）——已完全收口到单一权威 **SQLite WAL 数据库（`assistant.db`，Schema v7）**：

1. **双轨一次性自动迁移（`LegacyMemoryMigrationService`）**：启动时自动检测 `migration_markers`，一次性将 `core_memory.json`、`procedural_memory.json`、`observation_buffer.json`、`memory_store.json`、`memory_blocks.json` 导入 `assistant.db` 并备份为 `*.migrated.bak`，重复启动严格幂等零重复。
2. **嵌入式向量数据库 + 四路 RRF 混合召回（`MemoryVectorIndexService`、`CanonicalMemoryManager`）**：
   - **通道 1 — 稠密向量检索（权重 `0.42`）**：在 `memory_vectors` 中使用 `Qwen3EmbeddingProvider`（`qwen3-embedding:0.6b`，MRL-512 SQ8 SIMD）；Ollama 离线时自动回退至零依赖双语概念锚点哈希嵌入 `local-semantic-hash-v1`（256 维 SQ8）。
   - **通道 2 — SQLite FTS5 BM25（权重 `0.28`）**：`memory_fts` 虚拟表配合 CJK 双字切片。
   - **通道 3 — Stanford 三元认知评分（权重 `0.22`）**：按类型区分遗忘半衰期（情景 14 天 / 语义 90 天 / 偏好信念 120 天 / 程序习惯 180 天）× 重要度 × 相关性 + 高频访问强化。
   - **通道 4 — 1-Hop 实体图谱 & SimpleMem 意图范围联查（权重 `0.08`）**：Zettelkasten `memory_links` 一跳联想 + 跨领域安全联动（例如询问“今晚聚餐点什么菜”自动联动 `health` 范围召回“花生过敏”）。
   - 支持可选 `Qwen3RerankerProvider` 交叉编码器精排。
3. **L0–L3 四级隐私门禁矩阵（`PrivacySensitivityClassifier`、`ContextualIntegrityGate`）**：

| 敏感级别 | 典型记忆示例 | 静态存储与索引 | Local Ollama | Cloud LLM / Antigravity | Work PC / 飞书 / MCP | 跨机同步 |
|---|---|---|---|---|---|---|
| **L0 通用工作** | 技术栈、项目进度、简洁回复风格 | 明文 + FTS5 + 向量 | 直出放行 | 直出放行 | 仅放行 `work`/`general` | 明文 / E2EE |
| **L1 个人偏好** | 口味忌口、咖啡偏好、爱好、作息 | 明文 + FTS5 + 向量 | 直出放行 | 按需放行 | **严格阻断** | 明文 / E2EE |
| **L2 🔒 敏感隐私** | 真实姓名、家庭住址、过敏/医疗、月薪/预算、家人 | **AES-256-GCM 密文**（DPAPI DEK）；仅脱敏 `search_summary` 建索引 | 同 Scope 本机解密 | **选项 B：端侧可逆假名化**（`[PERSON_1]` / `[ADDRESS_1]` / `[AMOUNT_1]`）→ 回复仅在本地 UI 还原 | **严格阻断** | 明文**阻断**；仅 E2EE 跨设备重加密 |
| **L3 🔐 极密保险库** | 密码、身份证/护照号、银行卡、私钥 | 独立 `knowledge_vault`（**零向量、零 FTS5**） | **永不召回** | **永不召回** | **永不召回** | **永不同步** |

4. **偏好写入选项 A（`PreferenceExtractionService`）**：
   - **CaMeL 污点守卫**：只要本轮对话包含 `<untrusted_data>`（网页/文档 RAG/OCR/邮件），立即阻断自动记忆提取，防止记忆投毒。
   - **SimpleMem 绝对时间归一化**：自动将“明天 / 后天 / yesterday”等相对日期锚定为绝对 ISO 日期（如 `明天 (2026-12-03)`）。
   - `L0` 与 `L1` 偏好自动提取入库并生成向量；对话中隐式识别的 `L2` 敏感隐私先**加密暂存 `pending_memory_proposals`**，等待用户在 Memory Center 一键 **Approve (L2 🔒)** 或 **Reject & Block**（加密擦除并写入 SHA-256 `content_hash` 防重学墓碑）。
5. **AutoDream 离线整理（`MemoryConsolidationService`）**：后台定期执行 TTL 过期归档、密文哈希去重、30 天低重要度情景衰减、实体图谱补全与 EverMemOS `memory_scenes` 主题聚类。

## 系统架构

```mermaid
flowchart TB
    subgraph UI["WPF 桌面宿主 (.NET 8)"]
        PET["桌宠悬浮层 (可关闭 / 工作模式)"]
        CC["Command Center 命令中心 (6 标签页 + 记忆管理 UI)"]
        CTX["ContextWindowManager (KV-Cache 稳定前缀 + 锚点压缩)"]
    end

    subgraph MEM["V7 统一记忆与本地知识库"]
        WRITE["PreferenceExtractionService (选项 A · SimpleMem · CaMeL)"]
        MIG["LegacyMemoryMigrationService (旧版 JSON 一次性迁移)"]
        DB[("assistant.db (Schema v7)\nmemory_items · memory_vectors · memory_fts\npending_proposals · knowledge_vault · memory_scenes")]
        VAULT[("Windows DPAPI\nsecrets.vault (DEK + API 密钥)")]
        RECALL["CanonicalMemoryManager (四路 RRF + Qwen3 SQ8 SIMD)"]
        GATE["ContextualIntegrityGate (L0-L3 + 选项 B 假名化)"]
        RAG["LocalKnowledgeService (本地 RAG v3 FTS5 + Qwen3 + 重排)"]
    end

    subgraph EXT["模型推理、插件与多端同步"]
        LOCAL["Local Ollama / 本地回环大模型"]
        CLOUD["云端模型 (Gemini / Claude / OpenAI-Compat / Antigravity)"]
        PLUGINS["即插即用插件 (飞书助手 · 活动追踪 · 番茄钟 · MCP)"]
        SYNC["CrossDeviceSyncService (JSONL / AES-256-GCM E2EE)"]
        PY["可选 FastAPI / LangGraph 边车 (Bearer 鉴权)"]
    end

    PET --> CC
    CC --> CTX
    CC --> WRITE
    MIG --> DB
    WRITE --> DB
    VAULT -. AES-256-GCM DEK .-> DB
    DB --> RECALL --> GATE
    RAG --> CTX
    GATE -->|"同 Scope 本机解密"| LOCAL
    GATE -->|"选项 B 假名化出站 -> UI 还原"| CLOUD
    GATE -->|"仅放行 L0 工作/通用"| PLUGINS
    DB <-->|"E2EE 跨机重加密 L2 · 绝不同步 L3"| SYNC
    PY <-->|"共享 assistant.db + Bearer HTTP"| DB
```

## 功能与即插即用插件系统

- **统一人格（`PersonaService`）**：内置 `companion`、`work_assistant`、`concise_coder` 与自定义人格，全端统一生效。
- **AI 每日日程规划（`DailyPlannerService`）**：综合待办提醒、`.ics`/飞书日历、近期活动记录与作息偏好生成每日计划，支持一键提交审批写入本地日程笔记或推送飞书卡片。
- **即插即用插件（`IntegrationPluginService` + `DeviceProfileService`）**：
  - **内置活动追踪插件**（`activity_sessions` Schema v6）：纯本地前台窗口统计、隐私黑名单、工作电脑可独立关闭。
  - **飞书助手插件**（`FeishuAssistantService`）：支持只读日历同步（R0）与 R3 审批制交互卡片发送。
  - **番茄钟 / 待办命名管道桥接** 与 **配套程序联动启动**。
- **语音与视觉**：
  - **TTS**：Edge TTS、GPT-SoVITS（支持 V4 / V2Pro 及爱弥斯推荐预设配置）、Fish Audio、ElevenLabs、OpenAI TTS。
  - **STT**：本地 Whisper（`local_whisper`）、直连 OpenAI Whisper、Gemini STT 与边车 STT（支持全局快捷键 `Ctrl+F2`）。
  - **屏幕感知**：默认可选开启（Ollama / Gemini / Claude / 混合视觉），具备黑名单、受保护窗口拦截、降采样与变化检测；默认不跳过全屏游戏/视频（可在设置中调整）。
- **Antigravity 桥接（`AntigravityChatService`）**：打包完整上下文（稳定前缀、技能、压缩摘要、RAG 片段与选项 B 假名化 L2 记忆）发送至 Antigravity，并在本地 UI 还原假名。

## Python AI 边车与 MCP

- **Python 边车（`python-backend/`）**：可选 FastAPI + LangGraph ReAct Agent，支持 SQLite 检查点持久化、全路由 Bearer Token 鉴权、配置实时同步、通过 WPF `InternalApiServer` 桥接本地 RAG，并与 C# 共享同一份 `assistant.db`。
- **MCP 生态**：
  - **MCP 客户端（`McpClientService` + `McpToolCapabilityHandler`）**：接入外部 MCP 工具并强制走审批流与 L0 隐私隔离。
  - **MCP 服务端（`AemeathDesktopPet.exe --mcp-server`）**：无头 JSON-RPC 2.0 stdio 服务，向外暴露桌宠与助手工具（`AemeathPetTools`）。

## 数据存储、隐私与安全边界

所有本地数据默认位于 `%LOCALAPPDATA%\AemeathDesktopPet\`（可通过 `AEMEATH_DATA_DIR` 指定独立隔离目录）：

| 文件 | 用途与安全保护 |
|---|---|
| `assistant.db` | 单轨规范 SQLite WAL 数据库（Schema v7）：提醒、多会话历史、压缩锚点、审批与撤销回执、本地知识库切片/向量、活动会话、以及 V7 统一记忆全套表（`memory_items`、`memory_vectors`、`memory_fts`、`pending_memory_proposals`、`knowledge_vault`、`memory_scenes`、`migration_markers`） |
| `secrets.vault` | Windows DPAPI 加密保险箱，封存全部 API 密钥、同步口令、飞书凭证与 256-bit 记忆主密钥 `memory.dek_b64`——**`config.json` 零明文密钥** |
| `config.json` | 非敏感应用配置、模型选择、人格设置与同步路径 |
| `device-profile.json` | 本机设备 ID、模式（`home`/`work`）与各插件启用状态（永不跨机同步） |
| `*.migrated.bak` | 旧版 JSON 记忆文件在一次性迁移后的自动无损备份 |

## 项目结构

```text
src/AemeathDesktopPet/
  Host/           .NET Generic Host 组合根与后台定时调度器
  Views/          WPF 窗口（PetWindow、CommandCenterWindow、SettingsWindow 等）
  ViewModels/     MVVM 展示层编排（PetViewModel、CommandCenterViewModel 等）
  Models/         配置、插件与 V7 记忆隐私模型
  Services/       V7 记忆、向量库、加密、RAG v3、跨机同步、飞书、日程规划、AI/TTS/STT
  Engine/         26 状态桌宠行为、动画、物理、粒子与窗口边缘吸附引擎
  Resources/      GIF 精灵素材与托盘图标
  Themes/         通过 WCAG 对比度审计的深色 WPF 主题资源
python-backend/
  aemeath_agent/  FastAPI、LangGraph Agent、工具、RAG、STT、视觉与 Bearer 鉴权
  tests/          Pytest 单元、契约、安全与 V7 单轨隐私测试
tests/
  AemeathDesktopPet.Tests/  xUnit 单元、集成、安全与压力测试（1,074 项）
  Aemeath.UiTests/          真实 WPF 窗口 WCAG 对比度、布局、无障碍与进程 E2E 测试（3 项）
  TtsIntegrationTest/       手动 TTS 服务商联调工具
docs/
  Aemeath_V7_Memory_System_Guide.pdf  6 页图文版 V7 记忆系统白皮书（PDF）
  architecture.md                     当前运行时架构权威说明
  memory_system_design.md             记忆系统历史设计台账与 V7 演进说明
  archive/                            归档的早期设计草稿与动画指南
Directory.Build.props / Directory.Packages.props  共享 .NET 构建配置与集中式 NuGet 包版本管理
```

## 测试与 CI/CD

在仓库根目录执行完整 .NET 验证：

```powershell
dotnet format AemeathDesktopPet.sln --verify-no-changes
dotnet build AemeathDesktopPet.sln -c Release
dotnet test tests/AemeathDesktopPet.Tests/ -c Release --no-build
dotnet test tests/Aemeath.UiTests/ -c Release --no-build
```

在 `python-backend/` 目录执行 Python 验证：

```powershell
ruff check .
pytest -v --cov=aemeath_agent
```

GitHub Actions 在每次 PR 与 `main` 推送上强制执行 **13 项检查**：Delivery Contract、Delivery Environment、Verification Contracts、Dependency Qualification、`.NET Release Build`（零编译/分析器警告）、`.NET Format, Unit & Stress Tests`、`Python Clean-Venv Lint & Tests`、`Live Sidecar E2E & Real WPF GUI Verification`、`CodeQL (C# & Python)`、`Dependency CVE, SBOM & Secret Hygiene Audit` 与 `PR Governance`（本地全套 **1,348 项测试 100% 通过**）。

## 当前边界说明

- **外部能力按需配置**：云端 AI/TTS/STT、飞书凭证与本机 Ollama 模型（`qwen3-embedding:0.6b`、`qwen3-reranker:0.6b`）均为用户可选依赖；未配置时本地核心功能与离线向量召回仍完整可用。
- **边车独立打包**：常规 `.NET` 发布产物不捆绑 Python 边车可执行文件，独立打包脚本见 [`python-backend/scripts/build_exe.py`](python-backend/scripts/build_exe.py)。
- **部分美术素材复用**：26 个桌宠状态中部分状态复用现有 GIF 素材，可选黑猫陪伴窗口使用轻量字形占位。

## 设计文档

- **[`docs/Aemeath_V7_Memory_System_Guide.pdf`](docs/Aemeath_V7_Memory_System_Guide.pdf)** — 当前 V7 统一向量与隐私分级记忆系统图文白皮书（6 页 PDF）
- [`docs/architecture.md`](docs/architecture.md) — 当前运行时架构说明
- [`docs/memory_system_design.md`](docs/memory_system_design.md) — 记忆系统历史设计台账与 V7 演进说明
- [`docs/archive/`](docs/archive/README.md) — 早期设计草稿与动画指南归档
- [`REQUIREMENTS.md`](REQUIREMENTS.md) — 产品范围与需求台账
- [`CHECKLIST.md`](CHECKLIST.md) — 基于证据的实现台账
- [`CHANGELOG.md`](CHANGELOG.md) — 版本变更记录
- [`AGENTS.md`](AGENTS.md) — 仓库工程与编码规范

## 贡献、开源协议与版权声明

- **参与贡献**：欢迎提交 Issue、功能建议与 Pull Request！提交前请参阅 [`CONTRIBUTING.md`](CONTRIBUTING.md)、[`CODE_OF_CONDUCT.md`](CODE_OF_CONDUCT.md) 与 [`.github/SUPPORT.md`](.github/SUPPORT.md)。
- **安全反馈**：如发现潜在安全或隐私漏洞，请按 [`SECURITY.md`](SECURITY.md) 指引负责任地披露。
- **源代码开源协议**：本仓库原创源代码采用 **[MIT License](LICENSE)** 开源；第三方 NuGet 包、Python 依赖及可选本地 AI 模型权重各自遵循其原始许可证，详见 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)。
- **非官方二创版权声明**：本项目为**非官方、非商业性质的同人技术项目**，与 **库洛游戏（Kuro Games）** 及 ***《鸣潮》（Wuthering Waves）*** 没有任何官方关联、授权或背书。相关角色名称、形象、美术与语音衍生素材的一切知识产权均归原著作权方所有。MIT 协议仅适用于本项目原创程序源代码，不涵盖且不授予任何第三方商标、角色 IP 或受版权保护的视听素材授权。完整声明与权利人联系渠道请参阅 [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md)。
