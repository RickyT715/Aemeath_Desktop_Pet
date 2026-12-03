"""Update user block tool — MemGPT-style agent-editable user summary with V8.1 privacy gates."""

import json
import logging

from langchain_core.tools import tool

from aemeath_agent.agent.request_context import get_request_context
from aemeath_agent.tools.save_memory import (
    _classify_sensitivity,
    _sync_to_canonical_db_detailed,
)

logger = logging.getLogger(__name__)

_MAX_BLOCK_LENGTH = 1200


@tool
def update_user_block(new_content: str) -> str:
    """Rewrite the summary of what I know about the user.

    This text appears in my system prompt every turn so I never forget.
    Keep it concise (<1200 characters).
    Include: name, key facts, current interests, communication preferences.
    Call this when you learn something important about the user.

    Args:
        new_content: The new user summary text to save.
    """
    try:
        ctx = get_request_context()
        if ctx.is_incognito:
            return json.dumps(
                {
                    "status": "blocked",
                    "outcome": "blocked",
                    "message": "Blocked: incognito mode disables persistent user block updates.",
                }
            )
        if ctx.tainted:
            return json.dumps(
                {
                    "status": "blocked",
                    "outcome": "blocked",
                    "message": (
                        "Blocked: untrusted external context cannot modify the user profile block."
                    ),
                }
            )

        if len(new_content) > _MAX_BLOCK_LENGTH:
            new_content = new_content[:_MAX_BLOCK_LENGTH]

        tier = _classify_sensitivity(new_content, "profile")
        if tier == "L3":
            return json.dumps(
                {
                    "status": "blocked",
                    "outcome": "blocked",
                    "tier": "L3",
                    "message": "Blocked: L3 secrets cannot be stored in the user profile block.",
                }
            )
        if tier == "L2":
            res = _sync_to_canonical_db_detailed(
                new_content,
                "facts",
                source="user_block_proposal",
                ctx=ctx,
            )
            status = "pending_confirmation" if res.outcome == "queued" else res.outcome
            if status not in ("pending_confirmation", "blocked", "error"):
                status = "blocked"
            return json.dumps(
                {
                    "status": status,
                    "outcome": res.outcome,
                    "tier": "L2",
                    "message": res.message,
                }
            )
        if ctx.is_work_mode and tier != "L0":
            return json.dumps(
                {
                    "status": "blocked",
                    "outcome": "blocked",
                    "tier": tier,
                    "message": (
                        "Blocked: work mode forbids writing personal L1/L2 data to user block."
                    ),
                }
            )

        from aemeath_agent.agent.memory_store import get_memory_blocks

        blocks = get_memory_blocks()
        blocks.put("user", new_content)

        logger.info("User block updated (tier=%s, chars=%d)", tier, len(new_content))
        return json.dumps(
            {
                "status": "success",
                "outcome": "saved",
                "tier": tier,
                "message": f"User block updated ({len(new_content)} chars).",
            }
        )
    except Exception as e:
        logger.exception("Failed to update user block")
        return json.dumps({"status": "error", "outcome": "error", "message": str(e)})
