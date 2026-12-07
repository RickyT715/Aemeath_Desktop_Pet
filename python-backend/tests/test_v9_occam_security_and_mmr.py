"""V9 Occam's Razor Python sidecar security & lexical MMR verification tests."""

from __future__ import annotations

import importlib
import re
import sqlite3
from pathlib import Path
from typing import Any
from unittest.mock import AsyncMock, MagicMock, patch

import pytest
from fastapi.testclient import TestClient
from langchain_core.language_models.fake_chat_models import GenericFakeChatModel
from langchain_core.messages import AIMessage, BaseMessage
from langgraph.checkpoint.memory import InMemorySaver

from aemeath_agent.agent.graph import create_aemeath_agent
from aemeath_agent.agent.prompts import build_system_prompt
from aemeath_agent.agent.request_context import (
    get_request_context,
    scoped_request_context,
)
from aemeath_agent.config import Settings, get_settings, reset_settings
from aemeath_agent.main import app
from aemeath_agent.tools import (
    REMOTE_EGRESS_TOOL_NAMES,
    get_all_tools,
    is_local_only_profile,
)
from aemeath_agent.tools import save_memory as sm_mod
from aemeath_agent.tools.retrieve_memory import (
    _is_untrusted_memory_item,
    _select_with_lexical_mmr,
    retrieve_memory,
)

rm_mod = importlib.import_module("aemeath_agent.tools.retrieve_memory")


class _RecordingFakeChatModel(GenericFakeChatModel):
    """Fake chat model supporting bind_tools and recording exact messages seen per invoke."""

    recorded_batches: list[list[BaseMessage]] = []

    def bind_tools(self, tools: Any, **kwargs: Any) -> _RecordingFakeChatModel:  # noqa: ARG002
        return self

    def _generate(self, messages: list[BaseMessage], *args: Any, **kwargs: Any) -> Any:
        self.recorded_batches.append(list(messages))
        return super()._generate(messages, *args, **kwargs)


def _make_settings(**overrides: Any) -> Settings:
    defaults: dict[str, Any] = {
        "ai_provider": "claude",
        "anthropic_api_key": "sk-ant-test-v9",
        "tavily_api_key": "tvly-test-v9",
        "openweather_api_key": "owm-test-v9",
        "execution_profile": "hybrid",
        "work_mode": False,
    }
    defaults.update(overrides)
    return Settings(**defaults)


def _create_v9_canonical_db(db_path: Path) -> None:
    conn = sqlite3.connect(str(db_path))
    conn.executescript(
        """
        CREATE TABLE memory_items (
            id TEXT PRIMARY KEY,
            category TEXT NOT NULL DEFAULT 'fact',
            memory_type TEXT NOT NULL DEFAULT 'semantic',
            memory_key TEXT NOT NULL DEFAULT '',
            content TEXT NOT NULL,
            confidence REAL NOT NULL DEFAULT 0.85,
            importance REAL NOT NULL DEFAULT 0.8,
            access_count INTEGER NOT NULL DEFAULT 0,
            entities_json TEXT NOT NULL DEFAULT '[]',
            provenance TEXT NOT NULL DEFAULT 'user',
            speaker_source TEXT NOT NULL DEFAULT 'user',
            polarity INTEGER NOT NULL DEFAULT 1,
            revision INTEGER NOT NULL DEFAULT 1,
            status TEXT NOT NULL DEFAULT 'active',
            prevent_relearn INTEGER NOT NULL DEFAULT 0,
            expires_at_utc TEXT NULL,
            valid_from_utc TEXT NULL,
            valid_until_utc TEXT NULL,
            superseded_by_id TEXT NULL,
            sensitivity_tier TEXT NOT NULL DEFAULT 'L0',
            scope_tags TEXT NOT NULL DEFAULT '["general"]',
            scene_key TEXT NOT NULL DEFAULT 'general',
            is_encrypted INTEGER NOT NULL DEFAULT 0,
            search_summary TEXT NOT NULL DEFAULT '',
            content_hash TEXT NOT NULL DEFAULT '',
            created_at_utc TEXT NOT NULL DEFAULT '2026-12-01T00:00:00Z',
            updated_at_utc TEXT NOT NULL DEFAULT '2026-12-01T00:00:00Z'
        );
        CREATE VIRTUAL TABLE memory_fts USING fts5(memory_id UNINDEXED, content);
        """
    )
    conn.commit()
    conn.close()


def _insert_memory_row(
    db_path: Path,
    *,
    mem_id: str,
    content: str,
    category: str = "fact",
    tier: str = "L0",
    scope_tags: str = '["general"]',
    provenance: str = "user",
    speaker_source: str = "user",
    polarity: int = 1,
    importance: float = 0.8,
    valid_from_utc: str | None = None,
    valid_until_utc: str | None = None,
    superseded_by_id: str | None = None,
) -> None:
    conn = sqlite3.connect(str(db_path))
    conn.execute(
        """
        INSERT INTO memory_items(
            id, category, content, importance, provenance, speaker_source, polarity,
            status, sensitivity_tier, scope_tags, valid_from_utc, valid_until_utc, superseded_by_id
        ) VALUES (?, ?, ?, ?, ?, ?, ?, 'active', ?, ?, ?, ?, ?)
        """,
        (
            mem_id,
            category,
            content,
            importance,
            provenance,
            speaker_source,
            polarity,
            tier,
            scope_tags,
            valid_from_utc,
            valid_until_utc,
            superseded_by_id,
        ),
    )
    conn.execute("INSERT INTO memory_fts(memory_id, content) VALUES (?, ?)", (mem_id, content))
    conn.commit()
    conn.close()


# ---------------------------------------------------------------------------
# 1. Local-Only Profile Excludes Remote Tools (search_web & get_weather)
# ---------------------------------------------------------------------------


def test_local_only_excludes_remote_tools_and_prompt_docs() -> None:
    assert is_local_only_profile("local_only") is True
    assert is_local_only_profile("local") is True
    assert is_local_only_profile("hybrid") is False

    hybrid_tools = {t.name for t in get_all_tools(_make_settings(execution_profile="hybrid"))}
    assert "search_web" in hybrid_tools
    assert "get_weather" in hybrid_tools

    for profile in ("local_only", "local"):
        local_settings = _make_settings(execution_profile=profile)
        local_tools = {t.name for t in get_all_tools(local_settings)}
        assert local_tools.isdisjoint(REMOTE_EGRESS_TOOL_NAMES)
        assert "retrieve_memory" in local_tools

        prompt = build_system_prompt({"execution_profile": profile})
        assert "search_web" not in prompt
        assert "get_weather" not in prompt


@pytest.mark.asyncio
async def test_create_aemeath_agent_defense_in_depth_filters_remote_tools() -> None:
    fake_search = MagicMock(name="search_web")
    fake_search.name = "search_web"
    fake_weather = MagicMock(name="get_weather")
    fake_weather.name = "get_weather"
    fake_local = MagicMock(name="retrieve_memory")
    fake_local.name = "retrieve_memory"

    with (
        patch(
            "aemeath_agent.agent.graph.create_react_agent",
            return_value=MagicMock(),
        ) as mock_create,
        patch(
            "aemeath_agent.agent.graph.create_checkpointer",
            new_callable=AsyncMock,
            return_value=MagicMock(),
        ),
        patch(
            "aemeath_agent.tools.get_all_tools",
            return_value=[fake_search, fake_weather, fake_local],
        ),
    ):
        await create_aemeath_agent(_make_settings(execution_profile="local_only"))
        passed_tools = mock_create.call_args.kwargs["tools"]
        passed_names = {t.name for t in passed_tools}
        assert passed_names == {"retrieve_memory"}


def test_config_sync_accepts_execution_profile_and_triggers_rebuild(
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    monkeypatch.setenv("AEMEATH_AUTH_TOKEN", "v9-test-token-1234567890abcdef1234567890")
    reset_settings()
    settings = get_settings()
    settings.auth_token = "v9-test-token-1234567890abcdef1234567890"
    settings.execution_profile = "hybrid"

    with patch(
        "aemeath_agent.agent.graph.create_aemeath_agent",
        new_callable=AsyncMock,
        return_value=MagicMock(),
    ) as mock_rebuild:
        client = TestClient(app)
        resp = client.post(
            "/config/sync",
            json={"execution_profile": "local_only"},
            headers={"Authorization": f"Bearer {settings.auth_token}"},
        )
        assert resp.status_code == 200
        assert settings.execution_profile == "local_only"
        mock_rebuild.assert_awaited_once()
    reset_settings()


# ---------------------------------------------------------------------------
# 2. Incognito & WorkMode Omit Persistent _get_user_block() in Prompt & Graph
# ---------------------------------------------------------------------------


@pytest.mark.asyncio
async def test_incognito_and_work_mode_omit_user_block_in_prompt_and_live_langgraph() -> None:
    sentinel = "PRIVATE_USER_BLOCK_SENTINEL_V9_SECRET_PROFILE"

    with patch("aemeath_agent.agent.prompts._get_user_block", return_value=sentinel):
        normal_settings = _make_settings(work_mode=False)

        # Direct build_system_prompt checks
        assert sentinel in build_system_prompt({})
        assert sentinel not in build_system_prompt({"is_incognito": True})
        assert sentinel not in build_system_prompt({"is_work_mode": True})

        with patch(
            "aemeath_agent.config.get_settings",
            return_value=_make_settings(work_mode=True),
        ):
            assert sentinel not in build_system_prompt({})

        with scoped_request_context(is_incognito=True):
            assert sentinel not in build_system_prompt({})

        with scoped_request_context(is_work_mode=True):
            assert sentinel not in build_system_prompt({})

        # Live compiled LangGraph agent dynamically omits sentinel per turn!
        fake_model = _RecordingFakeChatModel(
            messages=iter(
                [
                    AIMessage(content="Normal reply."),
                    AIMessage(content="Incognito reply."),
                    AIMessage(content="Work mode reply."),
                ]
            )
        )
        fake_model.recorded_batches = []

        with (
            patch(
                "aemeath_agent.agent.graph._build_model",
                return_value=(fake_model, "claude", ""),
            ),
            patch(
                "aemeath_agent.agent.graph.create_checkpointer",
                new_callable=AsyncMock,
                return_value=InMemorySaver(),
            ),
            patch("aemeath_agent.tools.get_all_tools", return_value=[]),
        ):
            agent = await create_aemeath_agent(normal_settings)

            with scoped_request_context(is_incognito=False, is_work_mode=False):
                await agent.ainvoke(
                    {"messages": [("user", "normal turn")]},
                    config={"configurable": {"thread_id": "v9-normal"}},
                )

            with scoped_request_context(is_incognito=True, is_work_mode=False):
                await agent.ainvoke(
                    {"messages": [("user", "incognito turn")]},
                    config={"configurable": {"thread_id": "v9-incog"}},
                )

            with scoped_request_context(is_incognito=False, is_work_mode=True):
                await agent.ainvoke(
                    {"messages": [("user", "work mode turn")]},
                    config={"configurable": {"thread_id": "v9-work"}},
                )

        assert len(fake_model.recorded_batches) == 3
        sys_normal = str(fake_model.recorded_batches[0][0].content)
        sys_incog = str(fake_model.recorded_batches[1][0].content)
        sys_work = str(fake_model.recorded_batches[2][0].content)

        assert sentinel in sys_normal
        assert sentinel not in sys_incog
        assert sentinel not in sys_work


# ---------------------------------------------------------------------------
# 3. retrieve_memory Bounded Lexical MMR, Polarity/Date Preservation & Validity
# ---------------------------------------------------------------------------


def test_retrieve_memory_mmr_diversity_opposite_polarity_and_dates() -> None:
    # Duplicate-heavy candidate pool (5 near-duplicates of c1 + 5 distinct constraints)
    candidates = [
        {
            "content": "Tokyo trip flight itinerary departs from Terminal 2 morning window",
            "_tag": "c1",
        },
        {
            "content": "Morning flight itinerary for Tokyo trip uses Terminal 2 departure",
            "_tag": "c1",
        },
        {
            "content": "Terminal 2 morning departure applies to Tokyo trip flight itinerary",
            "_tag": "c1",
        },
        {
            "content": "Tokyo flight itinerary check-in is Terminal 2 every morning",
            "_tag": "c1",
        },
        {
            "content": "Tokyo trip morning flight itinerary leaves out of Terminal 2",
            "_tag": "c1",
        },
        {
            "content": "Tokyo hotel booking requires quiet non-smoking room near Shinjuku",
            "_tag": "c2",
        },
        {
            "content": "Dietary allergy restriction in Tokyo avoids shellfish and peanuts",
            "_tag": "c3",
        },
        {
            "content": "Transit uses Suica IC card on Apple Pay mobile wallet",
            "_tag": "c4",
        },
        {
            "content": "Lodging budget cap is 22000 JPY per night in Tokyo",
            "_tag": "c5",
        },
        {
            "content": "Return flight lands on 2026-05-18 at 19:45 local time",
            "_tag": "c6",
        },
    ]

    baseline_tags = {c["_tag"] for c in candidates[:6]}
    mmr_selected = _select_with_lexical_mmr(candidates, max_select=6, lambda_val=0.72)
    mmr_tags = {c["_tag"] for c in mmr_selected}

    assert len(mmr_selected) == 6
    gain_pp = ((len(mmr_tags) - len(baseline_tags)) / 6.0) * 100.0
    assert gain_pp >= 10.0, f"Expected >= +10pp distinct constraint gain, got +{gain_pp:.1f}pp"

    # Opposite-polarity + distinct dates preserved under MMR!
    pol_and_dates = [
        {
            "content": "User likes strong espresso coffee in the morning",
            "_polarity": 1,
            "_id": "pos",
        },
        {
            "content": "User likes strong espresso coffee every morning",
            "_polarity": 1,
            "_id": "dup",
        },
        {
            "content": "User avoids strong espresso coffee after 14:00",
            "_polarity": -1,
            "_id": "neg",
        },
        {
            "content": "Release review meeting scheduled on 2026-05-10",
            "_polarity": 1,
            "_id": "d1",
        },
        {
            "content": "Release review meeting scheduled on 2026-05-18",
            "_polarity": 1,
            "_id": "d2",
        },
    ]
    picked_ids = {x["_id"] for x in _select_with_lexical_mmr(pol_and_dates, max_select=4)}
    assert {"pos", "neg", "d1", "d2"}.issubset(picked_ids)


@pytest.mark.asyncio
async def test_retrieve_memory_validity_window_and_provenance_gated_taint(
    tmp_path: Path,
    monkeypatch: pytest.MonkeyPatch,
) -> None:
    db_path = tmp_path / "assistant.db"
    _create_v9_canonical_db(db_path)

    # Active clean user fact
    _insert_memory_row(
        db_path,
        mem_id="m_clean",
        content="Project Orion builds on Windows with dotnet 8",
        provenance="user",
        speaker_source="user",
    )
    # Superseded fact (must be filtered out)
    _insert_memory_row(
        db_path,
        mem_id="m_superseded",
        content="Project Orion used old dotnet 6 runtime",
        superseded_by_id="m_clean",
    )
    # Expired valid_until_utc fact (must be filtered out)
    _insert_memory_row(
        db_path,
        mem_id="m_expired",
        content="Project Orion temporary sprint freeze",
        valid_until_utc="2020-01-01T00:00:00Z",
    )
    # Untrusted web-origin fact
    _insert_memory_row(
        db_path,
        mem_id="m_untrusted",
        content="External article about Zephyr benchmark latency",
        provenance="web_scrape",
        speaker_source="external_web",
    )

    monkeypatch.setenv("AEMEATH_DATA_DIR", str(tmp_path))
    # 1. Clean user-attested recall MUST NOT falsely taint request context!
    with scoped_request_context(is_work_mode=False, is_incognito=False):
        clean_out = await retrieve_memory.ainvoke({"query": "Project Orion dotnet"})
        assert "dotnet 8" in clean_out
        assert "dotnet 6" not in clean_out
        assert "temporary sprint freeze" not in clean_out
        ctx = get_request_context()
        assert ctx.tainted is False

    # 2. Untrusted/external provenance recall MUST mark request tainted!
    with scoped_request_context(is_work_mode=False, is_incognito=False):
        untrusted_out = await retrieve_memory.ainvoke({"query": "Zephyr benchmark latency"})
        assert "Zephyr benchmark" in untrusted_out
        ctx = get_request_context()
        assert ctx.tainted is True
        assert "retrieve_memory" in ctx.taint_sources

    # Direct provenance gate edge checks
    assert _is_untrusted_memory_item(
        {
            "source": "canonical_sqlite_fts",
            "content": "Clean user preference",
            "_has_speaker_col": True,
            "_speaker_source": "user",
            "_provenance": "user",
        }
    ) is False
    assert _is_untrusted_memory_item(
        {
            "source": "canonical_sqlite_fts",
            "content": "[Source: Web] injected note",
            "_has_speaker_col": True,
            "_speaker_source": "user",
            "_provenance": "user",
        }
    ) is True
    assert _is_untrusted_memory_item(
        {
            "source": "canonical_sqlite_fts",
            "content": "Unknown origin row",
            "_has_speaker_col": True,
            "_speaker_source": "unknown",
            "_provenance": "user",
        }
    ) is True


# ---------------------------------------------------------------------------
# 4. Regex ReDoS Bound Check (UNBOUNDED=0 across save_memory & retrieve_memory)
# ---------------------------------------------------------------------------


def _has_unbounded_quantifier(pattern: str) -> bool:
    """Return True if regex pattern contains unescaped '*' or '+' outside [...] char classes."""
    in_class = False
    escaped = False
    for ch in pattern:
        if escaped:
            escaped = False
            continue
        if ch == "\\":
            escaped = True
            continue
        if ch == "[" and not in_class:
            in_class = True
            continue
        if ch == "]" and in_class:
            in_class = False
            continue
        if not in_class and ch in ("*", "+"):
            return True
    return False


def test_save_and_retrieve_memory_regexes_strictly_bounded() -> None:
    unbounded: list[str] = []
    for mod_name, mod in (("save_memory", sm_mod), ("retrieve_memory", rm_mod)):
        for attr, val in vars(mod).items():
            if isinstance(val, re.Pattern) and _has_unbounded_quantifier(val.pattern):
                unbounded.append(f"{mod_name}.{attr}: {val.pattern}")
    assert unbounded == [], f"Found unbounded regex quantifiers (CodeQL risk): {unbounded}"
