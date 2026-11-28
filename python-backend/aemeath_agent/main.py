"""FastAPI application entry point for Aemeath AI backend."""

import argparse
import asyncio
import logging
import os
import signal
from collections.abc import AsyncGenerator
from contextlib import asynccontextmanager
from typing import Any

from fastapi import Depends, FastAPI
from fastapi.middleware.cors import CORSMiddleware

from aemeath_agent.api.auth import require_auth
from aemeath_agent.config import get_settings

logging.basicConfig(
    level=logging.INFO,
    format="%(asctime)s [%(levelname)s] %(name)s: %(message)s",
)
logger = logging.getLogger(__name__)

# Active uvicorn.Server reference for graceful shutdown on Windows (runs FastAPI lifespan teardown)
_active_server: Any = None


def set_active_server(server: Any) -> None:
    """Register the active uvicorn Server instance for graceful shutdown."""
    global _active_server
    _active_server = server


@asynccontextmanager
async def lifespan(app: FastAPI) -> AsyncGenerator[None, None]:
    """Application lifespan: initialize agent on startup, cleanup on shutdown."""
    settings = get_settings()
    logger.info("Initializing Aemeath AI backend...")

    try:
        from aemeath_agent.agent.graph import create_aemeath_agent
        from aemeath_agent.api.routes_agent import set_agent

        agent = await create_aemeath_agent(settings)
        set_agent(agent, init_error="")
        logger.info("Agent initialized successfully")
    except Exception as exc:
        from aemeath_agent.api.routes_agent import set_agent

        set_agent(None, init_error=str(exc))
        logger.exception("Failed to initialize agent — running in degraded mode")

    # Signal to the WPF parent process that the backend is ready
    print(f"READY:{settings.port}", flush=True)

    yield

    logger.info("Shutting down Aemeath AI backend")
    try:
        from aemeath_agent.agent.checkpointer import close_checkpointer

        await close_checkpointer()
    except Exception:
        logger.exception("Error while closing checkpointer")


def create_app() -> FastAPI:
    """Create and configure the FastAPI application."""
    app = FastAPI(
        title="Aemeath AI Backend",
        version="0.2.0",
        lifespan=lifespan,
    )

    app.add_middleware(
        CORSMiddleware,
        allow_origins=[
            "http://localhost",
            "http://127.0.0.1",
        ],
        allow_credentials=False,
        allow_methods=["GET", "POST", "DELETE"],
        allow_headers=["Authorization", "Content-Type"],
    )

    from aemeath_agent.api.routes_agent import router as agent_router
    from aemeath_agent.api.routes_config import router as config_router
    from aemeath_agent.api.routes_health import router as health_router
    from aemeath_agent.api.routes_memory import router as memory_router
    from aemeath_agent.api.routes_rag import router as rag_router
    from aemeath_agent.api.routes_stt import router as stt_router
    from aemeath_agent.api.routes_vision import router as vision_router

    app.include_router(health_router)
    app.include_router(config_router)
    app.include_router(agent_router)
    app.include_router(stt_router)
    app.include_router(vision_router)
    app.include_router(rag_router)
    app.include_router(memory_router)

    @app.post("/v1/runtime/shutdown", dependencies=[Depends(require_auth)])
    async def runtime_shutdown() -> dict[str, str]:
        """Request graceful process shutdown from the WPF host (runs lifespan teardown cleanly)."""
        loop = asyncio.get_running_loop()

        def _trigger_shutdown() -> None:
            if _active_server is not None:
                _active_server.should_exit = True
            else:
                os.kill(os.getpid(), signal.SIGTERM)

        loop.call_later(0.05, _trigger_shutdown)
        return {"status": "shutting_down"}

    return app


app = create_app()


def cli() -> None:
    """CLI entry point: run uvicorn with configurable host/port and graceful Windows teardown."""
    settings = get_settings()
    parser = argparse.ArgumentParser(description="Aemeath AI Backend")
    parser.add_argument("--host", default=settings.host, help="Bind host (default: 127.0.0.1)")
    parser.add_argument(
        "--port", type=int, default=settings.port, help="Bind port (default: 18900)"
    )
    args = parser.parse_args()
    settings.host = args.host
    settings.port = args.port

    import uvicorn

    config = uvicorn.Config(
        app,
        host=args.host,
        port=args.port,
        log_level="info",
    )
    server = uvicorn.Server(config)
    set_active_server(server)
    server.run()


if __name__ == "__main__":
    cli()
