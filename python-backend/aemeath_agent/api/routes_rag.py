"""RAG ingestion, query, and status endpoints with path-boundary enforcement."""

import logging
from pathlib import Path

from fastapi import APIRouter, Depends, HTTPException, status

from aemeath_agent.api.auth import require_auth
from aemeath_agent.api.models import (
    RagIngestRequest,
    RagQueryRequest,
    RagQueryResult,
    RagStatusResponse,
)
from aemeath_agent.config import get_settings

router = APIRouter(prefix="/rag", tags=["rag"], dependencies=[Depends(require_auth)])
logger = logging.getLogger(__name__)

_rag_initialized = False


def _allowed_roots() -> list[Path]:
    settings = get_settings()
    roots: list[Path] = []
    if settings.data_dir:
        roots.append(Path(settings.data_dir).expanduser().resolve())
    if settings.allowed_rag_roots:
        for raw in settings.allowed_rag_roots.split(","):
            raw = raw.strip()
            if raw:
                roots.append(Path(raw).expanduser().resolve())
    return roots


def _validate_glob_pattern(glob_pattern: str) -> str:
    if not glob_pattern or not glob_pattern.strip():
        return "**/*.*"
    cleaned = glob_pattern.strip()
    if ".." in Path(cleaned).parts or cleaned.startswith(("/", "\\")) or ":" in cleaned:
        raise HTTPException(
            status_code=status.HTTP_403_FORBIDDEN,
            detail="Glob pattern traversal is not permitted.",
        )
    return cleaned


def _validate_ingest_path(raw_path: str) -> Path:
    if not raw_path or not raw_path.strip():
        raise HTTPException(status_code=status.HTTP_400_BAD_REQUEST, detail="Path is required.")

    # Reject explicit traversal segments before resolution
    parts = Path(raw_path).parts
    if ".." in parts:
        raise HTTPException(
            status_code=status.HTTP_403_FORBIDDEN,
            detail="Path traversal is not permitted.",
        )

    resolved = Path(raw_path).expanduser().resolve()
    roots = _allowed_roots()
    if not roots or not any(resolved == root or root in resolved.parents for root in roots):
        raise HTTPException(
            status_code=status.HTTP_403_FORBIDDEN,
            detail="Target path is outside allowed RAG directories.",
        )
    return resolved


@router.post("/ingest")
async def ingest_documents(request: RagIngestRequest) -> dict[str, str]:
    """Ingest documents into the RAG vector store within allowed roots."""
    safe_path = _validate_ingest_path(request.path)
    safe_glob = _validate_glob_pattern(request.glob_pattern)

    try:
        from aemeath_agent.rag.ingestion import (
            ingest_directory,
        )
        from aemeath_agent.rag.ingestion import (
            ingest_documents as _ingest,
        )

        if request.is_directory:
            count = await ingest_directory(str(safe_path), glob_pattern=safe_glob)
        else:
            count = await _ingest([str(safe_path)])

        from aemeath_agent.rag.retriever import reset_retriever

        reset_retriever()

        return {"status": "ok", "documents_ingested": str(count)}
    except HTTPException:
        raise
    except Exception:
        logger.exception("RAG ingestion error")
        return {"status": "error", "message": "Ingestion failed."}


@router.post("/query")
async def query_rag(request: RagQueryRequest) -> dict[str, list[RagQueryResult] | str]:
    """Query the RAG store for relevant documents."""
    try:
        from aemeath_agent.rag.retriever import get_retriever

        retriever = get_retriever()
        if retriever is None:
            return {"status": "error", "results": []}

        docs = await retriever.ainvoke(request.query)
        results = [
            RagQueryResult(
                content=doc.page_content,
                source=doc.metadata.get("source", ""),
                score=doc.metadata.get("score", 0.0),
            )
            for doc in docs[: request.top_k]
        ]
        return {"status": "ok", "results": results}
    except Exception:
        logger.exception("RAG query error")
        return {"status": "error", "results": []}


@router.get("/status", response_model=RagStatusResponse)
async def rag_status() -> RagStatusResponse:
    """Return the current status of the RAG store."""
    try:
        from aemeath_agent.rag.vectorstore import get_vectorstore

        vs = get_vectorstore()
        if vs is None:
            return RagStatusResponse(initialized=False)

        collection = vs._collection
        return RagStatusResponse(
            initialized=True,
            document_count=collection.count(),
            collection_name=collection.name,
        )
    except Exception:
        logger.exception("RAG status check error")
        return RagStatusResponse(initialized=False)
