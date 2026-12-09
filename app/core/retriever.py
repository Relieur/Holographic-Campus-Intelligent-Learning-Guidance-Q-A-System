"""检索：关键词（阶段 0）与 Chroma 向量检索（阶段 1）可切换。

对外只暴露 `Retriever.search(query) -> [(Chunk, score)]`，上层编排不关心实现。
"""

import logging
import re
from typing import Protocol

from app.config import Settings
from app.store.chroma import get_vector_store
from app.store.kb import Chunk

logger = logging.getLogger(__name__)

_ASCII_RE = re.compile(r"[A-Za-z0-9]+")
_CJK_RE = re.compile(r"[^\u4e00-\u9fff]+")

# 中文不分词，用「单字 + 相邻二字」近似词项，够用于样例语料
_STOP_CHARS = set("的了吗呢吧啊是在有和与及或我你他她它这那哪个怎么多少")


class Retriever(Protocol):
    def search(self, query: str) -> list[tuple[Chunk, float]]: ...


def _tokenize(text: str) -> tuple[set[str], set[str]]:
    """返回 (单字项, 二元词项)。二元词更能代表语义，打分时权重更高。"""
    lowered = text.lower()
    words = set(_ASCII_RE.findall(lowered))
    cjk = _CJK_RE.sub("", lowered)
    singles = {c for c in cjk if c not in _STOP_CHARS}
    bigrams = {cjk[i : i + 2] for i in range(len(cjk) - 1)}
    return singles | words, bigrams


class KeywordRetriever:
    def __init__(self, chunks: list[Chunk], top_k: int = 5, min_score: float = 0.12):
        self._chunks = chunks
        self._top_k = top_k
        self._min_score = min_score
        self._index = [
            (c, *_tokenize(f"{c.title} {c.location} {c.text}")) for c in chunks
        ]

    def search(self, query: str) -> list[tuple[Chunk, float]]:
        query_singles, query_bigrams = _tokenize(query)
        if not query_singles and not query_bigrams:
            return []

        total_weight = len(query_bigrams) * 2 + len(query_singles)
        scored: list[tuple[Chunk, float]] = []
        for chunk, singles, bigrams in self._index:
            overlap = len(query_bigrams & bigrams) * 2 + len(query_singles & singles)
            hit = overlap / total_weight if total_weight else 0.0
            # 地点精确命中加权，处理"图书馆几点关门"这类指向明确的问题
            if chunk.location and chunk.location in query:
                hit += 0.2
            if hit >= self._min_score:
                scored.append((chunk, min(hit, 1.0)))

        scored.sort(key=lambda item: item[1], reverse=True)
        return scored[: self._top_k]


class VectorRetriever:
    def __init__(self, settings: Settings, store):
        self._store = store
        self._top_k = settings.retrieve_top_k
        self._min_score = settings.vector_min_score

    def search(self, query: str) -> list[tuple[Chunk, float]]:
        hits = self._store.search(query, self._top_k)
        return [(chunk, score) for chunk, score in hits if score >= self._min_score]


def create_retriever(settings: Settings, chunks: list[Chunk]) -> Retriever:
    """auto：向量库有数据就用向量检索，否则回退关键词检索。"""
    if settings.retriever != "keyword":
        try:
            store = get_vector_store(settings)
            if store.count() > 0:
                logger.info("检索模式：向量（%s，%d 条）", store.embedder.name, store.count())
                return VectorRetriever(settings, store)
            logger.warning("向量库为空，回退关键词检索")
        except Exception as exc:  # 模型或索引不可用时保证服务能启动
            logger.warning("向量检索不可用（%s），回退关键词检索", exc)
    return KeywordRetriever(
        chunks,
        top_k=settings.retrieve_top_k,
        min_score=settings.retrieve_min_score,
    )
