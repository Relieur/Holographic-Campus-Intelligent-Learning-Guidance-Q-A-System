"""大模型客户端：统一 OpenAI 兼容协议，支持 mock / 真实 provider 切换。"""

import json
import re
from typing import AsyncIterator, Protocol

import httpx

from app.config import Settings


class LLMClient(Protocol):
    name: str

    def stream_chat(
        self, messages: list[dict], context_chunks: list[str] | None = None
    ) -> AsyncIterator[str]: ...


class MockLLM:
    """不联网的假模型：从检索结果里抽一句拼成回答，用于验证全链路。"""

    name = "mock"

    async def stream_chat(
        self, messages: list[dict], context_chunks: list[str] | None = None
    ) -> AsyncIterator[str]:
        answer = self._compose(context_chunks or [])
        # 逐字吐出，模拟真实流式，便于验证句子聚合与 SSE 推送
        for char in answer:
            yield char

    @staticmethod
    def _compose(context_chunks: list[str]) -> str:
        if not context_chunks:
            return "这个问题我暂时没有查到准确的信息。建议咨询学院办公室，或者查看学校官网。"

        first = context_chunks[0].replace("\n", " ").strip()
        if first.startswith("【"):
            first = first.split("】", 1)[-1].strip()
        # 按句取，避免从数字或词中间截断
        snippet = re.split(r"(?<=[。！？])", first)[0].strip().rstrip("。")
        if len(snippet) > 80:
            # 过长时按逗号截断，保证不切碎数字与词语
            snippet = re.split(r"(?<=[，,])", snippet)[0].strip().rstrip("，,")
        return f"（Mock 模式）根据现有资料：{snippet}。如需更详细的信息，可以咨询学院办公室。"


class OpenAICompatLLM:
    """智谱 / 硅基流动 / 豆包方舟等 OpenAI 兼容接口。"""

    def __init__(self, settings: Settings):
        self.name = settings.llm_provider
        self._base_url = settings.llm_base_url.rstrip("/")
        self._api_key = settings.llm_api_key
        self._model = settings.llm_model
        self._temperature = settings.llm_temperature
        self._max_tokens = settings.llm_max_tokens
        self._timeout = settings.llm_timeout_s

    async def stream_chat(
        self, messages: list[dict], context_chunks: list[str] | None = None
    ) -> AsyncIterator[str]:
        url = f"{self._base_url}/chat/completions"
        payload = {
            "model": self._model,
            "messages": messages,
            "temperature": self._temperature,
            "max_tokens": self._max_tokens,
            "stream": True,
        }
        headers = {
            "Authorization": f"Bearer {self._api_key}",
            "Content-Type": "application/json",
        }
        timeout = httpx.Timeout(self._timeout, connect=5.0)

        async with httpx.AsyncClient(timeout=timeout) as client:
            async with client.stream("POST", url, json=payload, headers=headers) as response:
                response.raise_for_status()
                async for line in response.aiter_lines():
                    if not line.startswith("data:"):
                        continue
                    data = line[5:].strip()
                    if not data or data == "[DONE]":
                        continue
                    try:
                        obj = json.loads(data)
                        delta = obj["choices"][0].get("delta", {}).get("content")
                    except (json.JSONDecodeError, KeyError, IndexError):
                        continue
                    if delta:
                        yield delta


def create_llm(settings: Settings) -> LLMClient:
    if settings.llm_provider == "mock":
        return MockLLM()
    if not settings.llm_api_key:
        raise ValueError("LLM_API_KEY 未配置，无法使用真实模型；可先用 LLM_PROVIDER=mock 运行")
    return OpenAICompatLLM(settings)
