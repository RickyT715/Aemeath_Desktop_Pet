# Third-Party Notices & Intellectual Property Disclaimer

## Unofficial Fan-Project Disclaimer

**Aemeath Desktop Pet** is an independent, non-commercial, community-driven open-source project. It is **not** affiliated with, endorsed by, sponsored by, or officially connected to **Kuro Games** or *Wuthering Waves* (*鸣潮*).

- The [MIT License](LICENSE) in this repository applies **strictly to original source code, scripts, and technical documentation** created for this project.
- All character names, likenesses, animations, voice references, and related intellectual property (including *Aemeath* / *爱弥斯*) belong exclusively to their respective copyright and trademark holders.
- If you are a rights holder and have concerns regarding any asset in this repository, please contact the maintainer (`@RickyT715`) for prompt review and removal.

---

## .NET Open-Source Dependencies

The WPF desktop application and test suites use the following NuGet packages (managed centrally in [`Directory.Packages.props`](Directory.Packages.props)):

| Package | License | Purpose |
|---|---|---|
| `Hardcodet.NotifyIcon.Wpf` | CPOL-1.02 / MIT (v1.1+) | Windows system tray icon & context menu |
| `Edge_tts_sharp` | MIT | Microsoft Edge neural TTS client |
| `NAudio` | MIT | Windows audio playback & microphone capture |
| `System.Drawing.Common` | MIT | Bitmap image handling & screenshot capture |
| `Microsoft.Data.Sqlite` | MIT | Embedded SQLite database provider |
| `SQLitePCLRaw.lib.e_sqlite3` | Apache-2.0 | Native SQLite3 library with FTS5 support |
| `Microsoft.Extensions.Hosting` | MIT | .NET Generic Host, DI, and background services |
| `System.Security.Cryptography.ProtectedData` | MIT | Windows DPAPI encryption for `secrets.vault` |
| `PdfPig` (`UglyToad.PdfPig`) | Apache-2.0 | Local offline PDF text extraction for RAG v3 |
| `xunit` / `xunit.runner.visualstudio` | Apache-2.0 | .NET unit & integration test framework |
| `Microsoft.NET.Test.Sdk` | MIT | .NET test host infrastructure |
| `coverlet.collector` | MIT | Cross-platform .NET code coverage collector |

---

## Python Sidecar Open-Source Dependencies (Optional)

The optional `python-backend/` package uses the following major open-source libraries (declared in [`python-backend/pyproject.toml`](python-backend/pyproject.toml)):

| Package | License | Purpose |
|---|---|---|
| `FastAPI` | MIT | Loopback HTTP API server |
| `Uvicorn` | BSD-3-Clause | ASGI server |
| `LangChain` / `LangGraph` / `langgraph-checkpoint-sqlite` | MIT | Agent orchestration & SQLite state checkpointing |
| `ChromaDB` | Apache-2.0 | Optional sidecar vector store |
| `aiosqlite` | MIT | Async SQLite bridge |
| `httpx` | BSD-3-Clause | Async HTTP client |
| `pydantic-settings` | MIT | Typed environment configuration |
| `pypdf` | BSD-3-Clause | PDF ingestion |
| `docx2txt` | MIT | DOCX ingestion |
| `rank-bm25` | Apache-2.0 | BM25 lexical scoring |
| `psutil` | BSD-3-Clause | Local system diagnostics |
| `pytest` / `ruff` | MIT | Python testing and linting |

---

## Optional Local AI Models & External Services

Aemeath does **not** bundle proprietary or open-weight AI model checkpoints inside this repository. Users who opt in to local inference or external APIs obtain those models/services separately under their respective licenses and terms of service:

- **Qwen3-Embedding-0.6B / Qwen3-Reranker-0.6B** (via Ollama) — Apache-2.0 License (Alibaba Qwen Team)
- **GPT-SoVITS** (optional local TTS server) — MIT License
- **Cloud LLM / TTS / STT / Collaboration Providers** (Google Gemini, Anthropic Claude, OpenAI, ElevenLabs, Fish Audio, Feishu/Lark, Tavily, OpenWeatherMap) — subject to each provider's own Terms of Service and Privacy Policy.
