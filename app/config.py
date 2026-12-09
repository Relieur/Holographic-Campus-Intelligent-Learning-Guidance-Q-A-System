"""配置加载：从环境变量 / .env 读取，字段名与 docs/architecture.md 10.4 节一致。"""

from functools import lru_cache
from pathlib import Path

from pydantic_settings import BaseSettings, SettingsConfigDict

BASE_DIR = Path(__file__).resolve().parent.parent


class Settings(BaseSettings):
    model_config = SettingsConfigDict(
        env_file=str(BASE_DIR / ".env"),
        env_file_encoding="utf-8",
        extra="ignore",
    )

    app_host: str = "127.0.0.1"
    app_port: int = 8000
    log_level: str = "INFO"

    llm_provider: str = "mock"
    llm_base_url: str = ""
    llm_api_key: str = ""
    llm_model: str = "glm-4.5-flash"
    llm_temperature: float = 0.3
    llm_max_tokens: int = 300
    llm_timeout_s: float = 20.0

    retrieve_top_k: int = 5
    retrieve_min_score: float = 0.12
    vector_min_score: float = 0.45
    retriever: str = "auto"  # auto / keyword / vector
    max_context_chars: int = 2400

    embedding_model: str = "BAAI/bge-small-zh-v1.5"
    hf_endpoint: str = "https://hf-mirror.com"
    hf_home: str = ".cache/huggingface"
    chroma_dir: str = "knowledge/chroma_db"
    chroma_collection: str = "campus_kb_v1"

    session_ttl_min: int = 30
    history_turns: int = 5

    kb_dir: str = "knowledge/samples"
    kb_version: str = "v0.1-sample"

    @property
    def kb_path(self) -> Path:
        p = Path(self.kb_dir)
        return p if p.is_absolute() else BASE_DIR / p

    @property
    def chroma_path(self) -> Path:
        p = Path(self.chroma_dir)
        return p if p.is_absolute() else BASE_DIR / p

    @property
    def hf_home_path(self) -> Path:
        p = Path(self.hf_home)
        return p if p.is_absolute() else BASE_DIR / p


@lru_cache
def get_settings() -> Settings:
    return Settings()
