"""HTTP 接口：/chat、/chat/stream、/health。同时挂载 /api/v1 与 /api 两套前缀。"""

import json
import time

from fastapi import APIRouter
from fastapi.responses import StreamingResponse

from app.api.schemas import ChatRequest, ChatResponse, HealthResponse
from app.config import get_settings
from app.core.orchestrator import get_orchestrator

router = APIRouter(tags=["chat"])

_started_at = time.monotonic()

SSE_HEADERS = {
    "Cache-Control": "no-cache",
    "Connection": "keep-alive",
    "X-Accel-Buffering": "no",  # 防止反向代理缓冲，保证逐句到达
}


def _format_sse(event: dict) -> str:
    event_type = event.get("type", "message")
    payload = {k: v for k, v in event.items() if k != "type"}
    # 同时写 event 行与 type 字段，兼容两种解析方式的客户端
    return f"event: {event_type}\ndata: {json.dumps(payload, ensure_ascii=False)}\n\n"


@router.post("/chat", response_model=ChatResponse)
async def chat(request: ChatRequest) -> ChatResponse:
    return await get_orchestrator().answer(request)


@router.post("/chat/stream")
async def chat_stream(request: ChatRequest) -> StreamingResponse:
    async def event_source():
        async for event in get_orchestrator().stream(request):
            yield _format_sse(event)

    return StreamingResponse(event_source(), media_type="text/event-stream", headers=SSE_HEADERS)


@router.get("/health", response_model=HealthResponse)
async def health() -> HealthResponse:
    settings = get_settings()
    orchestrator = get_orchestrator()
    return HealthResponse(
        status="ok",
        llm=orchestrator.llm.name,
        kb_version=settings.kb_version,
        kb_chunks=orchestrator.kb_chunks,
        uptime_s=int(time.monotonic() - _started_at),
    )
