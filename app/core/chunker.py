"""结构感知 + 长度约束的两级切分。

一级由 parser 按标题完成（Section），这里做二级：块内按句子累积到目标长度，
超过上限才断开，并保留 overlap 字的重叠；过短的块与相邻块合并。
"""

from __future__ import annotations

import re

from app.store.kb import Chunk
from app.store.parser import Document, Section

_SENT_RE = re.compile(r"[^。！？；!?;\n]*[。！？；!?;\n]?")


def _sentences(text: str) -> list[str]:
    parts = [part.strip() for part in _SENT_RE.findall(text)]
    return [part for part in parts if part]


def _hard_split(text: str, max_len: int, overlap: int) -> list[str]:
    """没有句末标点时按长度硬切，避免超长块进向量库。"""
    step = max(1, max_len - overlap)
    return [text[i : i + max_len] for i in range(0, len(text), step)]


def split_text(text: str, target: int, max_len: int, overlap: int) -> list[str]:
    sentences = _sentences(text)
    if not sentences:
        return []

    chunks: list[str] = []
    buffer: list[str] = []
    total = 0

    def flush() -> None:
        nonlocal buffer, total
        if buffer:
            chunks.append("".join(buffer).strip())
        # 用整句做重叠，避免从词语中间截断
        tail: list[str] = []
        tail_len = 0
        for sentence in reversed(buffer):
            if tail_len + len(sentence) > overlap:
                break
            tail.insert(0, sentence)
            tail_len += len(sentence)
        buffer = tail
        total = tail_len

    for sentence in sentences:
        if len(sentence) > max_len:  # 单句超长，先切开
            flush()
            chunks.extend(_hard_split(sentence, max_len, overlap))
            buffer, total = [], 0
            continue

        if total + len(sentence) > max_len and buffer:
            flush()

        buffer.append(sentence)
        total += len(sentence)
        if total >= target:
            flush()

    if buffer:
        chunks.append("".join(buffer).strip())

    return [chunk for chunk in chunks if chunk]


def _merge_short(chunks: list[str], min_len: int) -> list[str]:
    """过短块并入前一块，避免碎片化。"""
    merged: list[str] = []
    for text in chunks:
        if merged and len(text) < min_len:
            merged[-1] = f"{merged[-1]}\n{text}".strip()
        else:
            merged.append(text)
    return merged


def build_chunks(
    doc: Document,
    target: int = 400,
    max_len: int = 500,
    overlap: int = 60,
    min_len: int = 80,
) -> list[Chunk]:
    chunks: list[Chunk] = []
    for section_index, section in enumerate(doc.sections, start=1):
        pieces = split_text(section.text, target=target, max_len=max_len, overlap=overlap)
        pieces = _merge_short(pieces, min_len=min_len)
        for piece_index, piece in enumerate(pieces, start=1):
            chunks.append(_make_chunk(doc, section, piece, section_index, piece_index))
    return chunks


def _make_chunk(doc: Document, section: Section, text: str, section_index: int, piece_index: int) -> Chunk:
    meta = section.meta
    return Chunk(
        chunk_id=f"{doc.doc_id}#s{section_index}-{piece_index}",
        title=section.title,
        text=text,
        category=meta.get("category", "概况"),
        location=meta.get("location", ""),
        source=meta.get("source", doc.source),
        updated_at=meta.get("updated_at", doc.updated_at),
        doc_id=doc.doc_id,
        section_path=section.section_path,
    )
