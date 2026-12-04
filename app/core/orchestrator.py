"""问答编排：检索 -> 组装提示词 -> 生成 -> 句子聚合 -> 事件输出。

一次性接口与流式接口共用同一套准备逻辑，保证两条路径结果一致。
"""

import logging
import time
import uuid
from dataclasses import dataclass, field
from datetime import datetime, timedelta
from typing import AsyncIterator

from app.api.schemas import ChatRequest, ChatResponse, Source
from app.config import Settings, get_settings
from app.core.llm import LLMClient, create_llm
from app.core.prompt import build_messages
from app.core.retriever import KeywordRetriever
from app.core.splitter import SentenceAggregator
from app.store.kb import Chunk, load_chunks

logger = logging.getLogger(__name__)

FALLBACK_ANSWER = "这个问题我暂时没有查到准确的信息。建议咨询学院办公室，或者查看学校官网。"
INTENT_CAMPUS_QA = "campus_qa"
INTENT_OUT_OF_SCOPE = "out_of_scope"


async def _single_token(text: str) -> AsyncIterator[str]:
    """把一段固定文本包装成可 await 的流，供无检索结果时复用同一套推送逻辑。"""
    yield text


@dataclass
class Session:
    session_id: str
    history: list[tuple[str, str]] = field(default_factory=list)
    updated_at: datetime = field(default_factory=datetime.now)


@dataclass
class Prepared:
    session: Session
    trace_id: str
    intent: str
    messages: list[dict]
    context_chunks: list[str]
    sources: list[Source]


class Orchestrator:
    def __init__(self, settings: Settings | None = None):
        self.settings = settings or get_settings()
        self.chunks: list[Chunk] = load_chunks(self.settings.kb_path)
        self.retriever = KeywordRetriever(
            self.chunks,
            top_k=self.settings.retrieve_top_k,
            min_score=self.settings.retrieve_min_score,
        )
        self.llm: LLMClient = create_llm(self.settings)
        self._sessions: dict[str, Session] = {}
        logger.info("知识库加载完成：%d 个片段，来源 %s", len(self.chunks), self.settings.kb_version)

    # ---------- 会话 ----------

    def _get_session(self, session_id: str | None) -> Session:
        self._evict_expired()
        if session_id and session_id in self._sessions:
            session = self._sessions[session_id]
            session.updated_at = datetime.now()
            return session
        new_id = session_id or f"s-{uuid.uuid4().hex[:12]}"
        session = Session(session_id=new_id)
        self._sessions[new_id] = session
        return session

    def _evict_expired(self) -> None:
        deadline = datetime.now() - timedelta(minutes=self.settings.session_ttl_min)
        expired = [sid for sid, s in self._sessions.items() if s.updated_at < deadline]
        for sid in expired:
            self._sessions.pop(sid, None)

    # ---------- 主流程 ----------

    def _prepare(self, request: ChatRequest) -> Prepared:
        session = self._get_session(request.session_id)
        trace_id = uuid.uuid4().hex[:8]

        hits = self.retriever.search(request.question)
        chunks = [chunk for chunk, _ in hits]
        context = [chunk.context_text for chunk in chunks]
        bullets = "\n\n".join(context)
        if len(bullets) > self.settings.max_context_chars:
            bullets = bullets[: self.settings.max_context_chars]

        messages = build_messages(
            question=request.question,
            context_chunks=[bullets] if bullets else [],
            history=session.history[-self.settings.history_turns :],
            user_type=request.user_type,
        )
        intent = INTENT_CAMPUS_QA if hits else INTENT_OUT_OF_SCOPE
        sources = [
            Source(title=chunk.title, source=chunk.source) for chunk in chunks
        ]

        logger.info(
            "trace=%s session=%s intent=%s hits=%d q=%s",
            trace_id,
            session.session_id,
            intent,
            len(hits),
            request.question,
        )
        return Prepared(
            session=session,
            trace_id=trace_id,
            intent=intent,
            messages=messages,
            context_chunks=[bullets] if bullets else [],
            sources=sources,
        )

    def _remember(self, session: Session, question: str, answer: str) -> None:
        session.history.append((question, answer))
        session.history = session.history[-self.settings.history_turns :]
        session.updated_at = datetime.now()

    async def answer(self, request: ChatRequest) -> ChatResponse:
        started = time.perf_counter()
        prepared = self._prepare(request)

        if not prepared.context_chunks:
            answer = FALLBACK_ANSWER
        else:
            parts: list[str] = []
            async for delta in self.llm.stream_chat(prepared.messages, prepared.context_chunks):
                parts.append(delta)
            answer = "".join(parts).strip() or FALLBACK_ANSWER

        self._remember(prepared.session, request.question, answer)
        elapsed_ms = int((time.perf_counter() - started) * 1000)
        return ChatResponse(
            session_id=prepared.session.session_id,
            answer=answer,
            intent=prepared.intent,
            sources=prepared.sources,
            trace_id=prepared.trace_id,
            elapsed_ms=elapsed_ms,
        )

    async def stream(self, request: ChatRequest) -> AsyncIterator[dict]:
        """产出事件字典：meta / sentence / done / error。"""
        started = time.perf_counter()
        prepared = self._prepare(request)

        yield {
            "type": "meta",
            "session_id": prepared.session.session_id,
            "trace_id": prepared.trace_id,
            "intent": prepared.intent,
        }

        aggregator = SentenceAggregator()
        answer_parts: list[str] = []
        index = 0

        try:
            if not prepared.context_chunks:
                token_stream = _single_token(FALLBACK_ANSWER)
            else:
                token_stream = self.llm.stream_chat(prepared.messages, prepared.context_chunks)

            async for delta in token_stream:
                answer_parts.append(delta)
                for sentence in aggregator.feed(delta):
                    yield {"type": "sentence", "text": sentence, "index": index}
                    index += 1

            for sentence in aggregator.flush():
                yield {"type": "sentence", "text": sentence, "index": index}
                index += 1

            answer = "".join(answer_parts).strip()
            self._remember(prepared.session, request.question, answer or FALLBACK_ANSWER)
            yield {
                "type": "done",
                "total_ms": int((time.perf_counter() - started) * 1000),
                "sources": [s.model_dump() for s in prepared.sources],
            }
        except Exception as exc:  # 兜底：不让异常穿透到客户端
            logger.exception("trace=%s 生成失败", prepared.trace_id)
            yield {
                "type": "error",
                "code": "LLM_UNAVAILABLE",
                "message": "我这边暂时连不上服务器，请稍后再试。",
            }
            logger.debug("错误详情：%s", exc)

    @property
    def kb_chunks(self) -> int:
        return len(self.chunks)


_orchestrator: Orchestrator | None = None


def get_orchestrator() -> Orchestrator:
    global _orchestrator
    if _orchestrator is None:
        _orchestrator = Orchestrator()
    return _orchestrator
