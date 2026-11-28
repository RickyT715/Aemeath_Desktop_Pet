"""OpenAI Whisper API transcription provider."""

import base64
import io
import logging

import httpx

logger = logging.getLogger(__name__)

WHISPER_API_URL = "https://api.openai.com/v1/audio/transcriptions"


async def transcribe_whisper(
    audio_base64: str,
    api_key: str,
    language: str = "en",
    model: str = "whisper-1",
) -> str:
    """Transcribe audio using OpenAI's Whisper API (streams in-memory bytes, zero temp files)."""
    audio_bytes = base64.b64decode(audio_base64)
    audio_stream = io.BytesIO(audio_bytes)

    async with httpx.AsyncClient(timeout=30.0) as client:
        response = await client.post(
            WHISPER_API_URL,
            headers={"Authorization": f"Bearer {api_key}"},
            files={"file": ("audio.wav", audio_stream, "audio/wav")},
            data={"model": model, "language": language},
        )
        response.raise_for_status()
        return response.json().get("text", "")
