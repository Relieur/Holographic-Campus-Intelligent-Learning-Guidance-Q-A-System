"""文本向量化：本地 sentence-transformers 实现，模型首次使用时自动下载。

与 LLM 解耦：embedding 只负责「文本 -> 向量」，用于检索；生成回答仍由 LLM 完成。
"""

from __future__ import annotations

import os
from pathlib import Path
from typing import Protocol

from app.config import Settings


def _prepare_env(model_name: str, hf_endpoint: str, hf_home: Path | None) -> None:
    """把模型缓存固定到指定目录；已缓存时强制离线，避免启动联网校验。"""
    if hf_home:
        os.environ["HF_HOME"] = str(hf_home)
    if hf_endpoint:
        os.environ.setdefault("HF_ENDPOINT", hf_endpoint)
    os.environ.setdefault("HF_HUB_DISABLE_SYMLINKS_WARNING", "1")
    try:
        from huggingface_hub.constants import HF_HUB_CACHE

        cache_dir = Path(HF_HUB_CACHE) / f"models--{model_name.replace('/', '--')}"
        if cache_dir.exists():
            os.environ["HF_HUB_OFFLINE"] = "1"
    except Exception:  # 路径判断失败不影响正常加载
        pass


def _resolve_local(model_name: str) -> str:
    """优先用本地快照路径加载，彻底避免启动时联网。"""
    try:
        from huggingface_hub import snapshot_download

        return snapshot_download(model_name, local_files_only=True)
    except Exception:
        return model_name


class Embedder(Protocol):
    name: str
    dim: int

    def encode(self, texts: list[str]) -> list[list[float]]: ...


class LocalEmbedder:
    def __init__(
        self,
        model_name: str,
        hf_endpoint: str = "",
        hf_home: Path | None = None,
        device: str = "cpu",
    ):
        _prepare_env(model_name, hf_endpoint, hf_home)
        from sentence_transformers import SentenceTransformer

        self._model = SentenceTransformer(_resolve_local(model_name), device=device)
        self.name = model_name
        try:
            self.dim = self._model.get_embedding_dimension()
        except AttributeError:  # 旧版本 sentence-transformers
            self.dim = self._model.get_sentence_embedding_dimension()

    def encode(self, texts: list[str]) -> list[list[float]]:
        vectors = self._model.encode(
            texts,
            normalize_embeddings=True,
            batch_size=32,
            show_progress_bar=False,
        )
        return vectors.tolist()


_embedder: LocalEmbedder | None = None


def get_embedder(settings: Settings) -> LocalEmbedder:
    global _embedder
    if _embedder is None:
        hf_home = settings.hf_home_path if settings.hf_home else None
        _embedder = LocalEmbedder(
            settings.embedding_model,
            hf_endpoint=settings.hf_endpoint,
            hf_home=hf_home,
        )
    return _embedder
