"""FastAPI 入口。"""

import logging

from fastapi import FastAPI, Request
from fastapi.exceptions import RequestValidationError
from fastapi.responses import JSONResponse

from app.api import chat
from app.config import get_settings
from app.core.orchestrator import get_orchestrator

logging.basicConfig(
    level=get_settings().log_level.upper(),
    format="%(asctime)s | %(levelname)-7s | %(name)s | %(message)s",
)

app = FastAPI(title="校园导览问答模块", version="0.1.0")

# 首版同时保留 /api/v1 与 /api，避免联调时因前缀不同返工
app.include_router(chat.router, prefix="/api/v1")
app.include_router(chat.router, prefix="/api")


@app.exception_handler(RequestValidationError)
async def validation_handler(request: Request, exc: RequestValidationError) -> JSONResponse:
    return JSONResponse(
        status_code=400,
        content={"code": "INVALID_REQUEST", "message": "提问内容为空或过长，请重新输入。"},
    )


@app.on_event("startup")
async def on_startup() -> None:
    settings = get_settings()
    if settings.llm_provider != "mock" and not settings.llm_api_key:
        logging.warning("LLM_PROVIDER=%s 但未配置 LLM_API_KEY，调用会失败", settings.llm_provider)
    # 预热：加载知识库与检索器（向量模式下会加载 embedding 模型），避免首个请求超时
    get_orchestrator()
    logging.info("服务启动：http://%s:%s", settings.app_host, settings.app_port)
