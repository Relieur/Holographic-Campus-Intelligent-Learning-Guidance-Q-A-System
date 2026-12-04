"""检索：阶段 0 用字级倒排（关键词重合度），阶段 1 替换为 Chroma 向量检索。

对外只暴露 `Retriever.search(query) -> [(Chunk, score)]`，上层编排不关心实现。
"""

import re
from typing import Protocol

from app.store.kb import Chunk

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
