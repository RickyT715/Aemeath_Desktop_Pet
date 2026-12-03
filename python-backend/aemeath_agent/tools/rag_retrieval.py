"""RAG retrieval tool — searches the user's personal knowledge base."""

import json
import logging

import httpx
from langchain_core.tools import tool

logger = logging.getLogger(__name__)

_retriever = None
_wpf_port: int = 0
_wpf_token: str = ""


def configure(retriever: object | None) -> None:
    """Set the RAG retriever instance (called once RAG module is initialized)."""
    global _retriever
    _retriever = retriever


def configure_wpf_bridge(wpf_port: int, auth_token: str = "") -> None:
    """Configure authenticated loopback bridge to C# LocalKnowledgeService."""
    global _wpf_port, _wpf_token
    _wpf_port = wpf_port
    _wpf_token = auth_token


def _query_wpf_knowledge_bridge(query: str, limit: int = 5) -> str | None:
    if _wpf_port <= 0:
        return None
    headers: dict[str, str] = {}
    if _wpf_token:
        headers["Authorization"] = f"Bearer {_wpf_token}"
    try:
        resp = httpx.post(
            f"http://127.0.0.1:{_wpf_port}/internal/rag/search",
            json={"query": query, "limit": limit},
            headers=headers,
            timeout=5.0,
        )
        if resp.status_code != 200:
            return None
        data = resp.json()
        hits = data.get("hits", [])
        results = [
            {
                "source": h.get("citation") or h.get("relative_path", "unknown"),
                "content": (h.get("snippet") or "")[:500],
            }
            for h in hits
        ]
        if not results:
            return json.dumps(
                {"status": "success", "message": "No relevant documents found.", "results": []}
            )
        from aemeath_agent.agent.request_context import mark_request_tainted

        mark_request_tainted("rag_retrieval")
        return json.dumps({"status": "success", "results": results})
    except Exception as exc:
        logger.debug("WPF RAG bridge query unavailable: %s", exc)
        return None


@tool
def rag_retrieve(query: str) -> str:
    """Search the user's personal knowledge base for relevant information.

    Use this when the user asks about their documents, notes, or saved content.
    Returns relevant passages from ingested documents.

    Args:
        query: The search query to find relevant documents.
    """
    if _retriever is None:
        bridged = _query_wpf_knowledge_bridge(query)
        if bridged is not None:
            return bridged
        return json.dumps(
            {
                "status": "error",
                "message": "RAG not initialized. No documents have been ingested yet.",
            }
        )

    try:
        docs = _retriever.invoke(query)
        results = []
        for doc in docs:
            results.append(
                {
                    "source": doc.metadata.get("source", "unknown"),
                    "content": doc.page_content[:500],
                }
            )

        if not results:
            return json.dumps(
                {"status": "success", "message": "No relevant documents found.", "results": []}
            )

        from aemeath_agent.agent.request_context import mark_request_tainted

        mark_request_tainted("rag_retrieval")
        return json.dumps({"status": "success", "results": results})
    except Exception as e:
        logger.exception("RAG retrieval failed")
        return json.dumps({"status": "error", "message": str(e)})
