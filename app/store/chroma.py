"""Chroma 向量库封装：持久化、整库重建、相似度检索。"""

from __future__ import annotations

import logging

import chromadb

from app.config import Settings
from app.store.embedding import get_embedder
from app.store.kb import Chunk

logger = logging.getLogger(__name__)

BATCH_SIZE = 64


def _to_metadata(chunk: Chunk) -> dict:
    return {
        "chunk_id": chunk.chunk_id,
        "doc_id": chunk.doc_id,
        "title": chunk.title,
        "section_path": chunk.section_path,
        "category": chunk.category,
        "location": chunk.location,
        "source": chunk.source,
        "updated_at": chunk.updated_at,
        "text": chunk.text,
    }


def _to_chunk(metadata: dict) -> Chunk:
    return Chunk(
        chunk_id=metadata.get("chunk_id", ""),
        title=metadata.get("title", ""),
        text=metadata.get("text", ""),
        category=metadata.get("category", "概况"),
        location=metadata.get("location", ""),
        source=metadata.get("source", ""),
        updated_at=metadata.get("updated_at", ""),
        doc_id=metadata.get("doc_id", ""),
        section_path=metadata.get("section_path", ""),
    )


class VectorStore:
    def __init__(self, settings: Settings):
        self.settings = settings
        self.embedder = get_embedder(settings)
        self.client = chromadb.PersistentClient(
            path=str(settings.chroma_path),
            settings=chromadb.config.Settings(anonymized_telemetry=False),
        )
        self.collection = self.client.get_or_create_collection(
            name=settings.chroma_collection,
            metadata={"hnsw:space": "cosine", "embedding_model": self.embedder.name},
        )

    def count(self) -> int:
        return self.collection.count()

    def rebuild(self, chunks: list[Chunk]) -> int:
        """整库重建：先删旧 collection，再分批写入。"""
        try:
            self.client.delete_collection(self.settings.chroma_collection)
        except Exception:  # 首次创建时不存在
            pass
        self.collection = self.client.create_collection(
            name=self.settings.chroma_collection,
            metadata={"hnsw:space": "cosine", "embedding_model": self.embedder.name},
        )

        for start in range(0, len(chunks), BATCH_SIZE):
            batch = chunks[start : start + BATCH_SIZE]
            vectors = self.embedder.encode([chunk.context_text for chunk in batch])
            self.collection.add(
                ids=[chunk.chunk_id for chunk in batch],
                documents=[chunk.context_text for chunk in batch],
                metadatas=[_to_metadata(chunk) for chunk in batch],
                embeddings=vectors,
            )
        logger.info("向量库重建完成：%d 条，模型 %s", self.count(), self.embedder.name)
        return self.count()

    def search(self, query: str, top_k: int) -> list[tuple[Chunk, float]]:
        if self.count() == 0:
            return []
        query_vector = self.embedder.encode([query])[0]
        result = self.collection.query(
            query_embeddings=[query_vector],
            n_results=min(top_k, self.count()),
        )

        distances = result.get("distances") or [[]]
        metadatas = result.get("metadatas") or [[]]
        hits: list[tuple[Chunk, float]] = []
        for metadata, distance in zip(metadatas[0], distances[0]):
            hits.append((_to_chunk(metadata), 1.0 - float(distance)))
        return hits


_store: VectorStore | None = None


def get_vector_store(settings: Settings) -> VectorStore:
    global _store
    if _store is None:
        _store = VectorStore(settings)
    return _store
