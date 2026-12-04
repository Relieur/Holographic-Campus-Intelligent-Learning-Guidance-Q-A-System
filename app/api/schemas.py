"""接口请求 / 响应模型，对应 docs/architecture.md 第 8 章。"""

from typing import Literal, Optional

from pydantic import BaseModel, Field


class ChatRequest(BaseModel):
    session_id: Optional[str] = None
    question: str = Field(min_length=1, max_length=200)
    user_type: Literal["visitor", "freshman"] = "visitor"


class Source(BaseModel):
    title: str
    source: str = ""


class ChatResponse(BaseModel):
    session_id: str
    answer: str
    intent: str
    sources: list[Source]
    trace_id: str
    elapsed_ms: int


class HealthResponse(BaseModel):
    status: str
    llm: str
    kb_version: str
    kb_chunks: int
    uptime_s: int
