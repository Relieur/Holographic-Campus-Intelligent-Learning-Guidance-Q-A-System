"""本地 Mock SSE 服务，供交互层 C 在脱离真实后端与大模型时验证流式接入与边界异常。

启动示例:
    python scripts/mock_sse.py
    python scripts/mock_sse.py --port 8000 --delay 0.5
"""

from __future__ import annotations

import argparse
import json
import time
import uuid
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any
from urllib.parse import parse_qs, urlparse

STARTED_AT = time.monotonic()


def _format_sse(event_type: str, payload: dict[str, Any], use_crlf: bool = False) -> bytes:
    newline = "\r\n" if use_crlf else "\n"
    data_json = json.dumps(payload, ensure_ascii=False)
    text = f"event: {event_type}{newline}data: {data_json}{newline}{newline}"
    return text.encode("utf-8")


def _build_sentences(question: str, user_type: str) -> tuple[list[str], list[dict[str, str]]]:
    if "图书馆" in question:
        sentences = [
            "天津市大学软件学院图书馆位于教学区中心位置。",
            "周一至周五开放时间为八点到二十二点。",
            "周末开放时间为九点到二十一点，请带好校园卡入馆。",
        ]
        sources = [{"title": "图书馆开放时间", "source": "mock-校园导览手册"}]
        return sentences, sources

    if user_type == "freshman" or "报到" in question or "新生" in question:
        sentences = [
            "新生报到请携带录取通知书、身份证和一寸照片。",
            "先到学院迎新接待点核验身份并领取校园卡。",
            "完成登记后可按指引前往对应宿舍楼办理入住。",
        ]
        sources = [{"title": "新生报到流程", "source": "mock-迎新指南"}]
        return sentences, sources

    sentences = [
        "你好，我是校园全息导览助手小导。",
        f"已收到你的问题：{question}。",
        "当前运行在本地模拟服务模式，可用于联调流式播报。",
    ]
    sources = [{"title": "校园导览概览", "source": "mock-默认语料"}]
    return sentences, sources


class MockSseHandler(BaseHTTPRequestHandler):
    protocol_version = "HTTP/1.1"
    server_delay: float = 0.5
    default_mode: str = "normal"
    _dropped_sessions: set[str] = set()

    def log_message(self, format: str, *args: Any) -> None:
        timestamp = time.strftime("%H:%M:%S")
        print(f"[{timestamp}] {self.address_string()} - {format % args}", flush=True)

    def _send_json(self, status: int, body: dict[str, Any]) -> None:
        raw = json.dumps(body, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.end_headers()
        self.wfile.write(raw)

    def _read_json_body(self) -> dict[str, Any]:
        length = int(self.headers.get("Content-Length", "0") or "0")
        if length <= 0:
            return {}
        raw = self.rfile.read(length)
        return json.loads(raw.decode("utf-8"))

    def do_OPTIONS(self) -> None:
        self.send_response(HTTPStatus.NO_CONTENT)
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET, POST, OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "Content-Type, Accept")
        self.send_header("Content-Length", "0")
        self.end_headers()

    def do_GET(self) -> None:
        parsed = urlparse(self.path)
        if parsed.path in ("/api/v1/health", "/api/health"):
            self._send_json(
                HTTPStatus.OK,
                {
                    "status": "ok",
                    "llm": "mock",
                    "kb_version": "mock-v1",
                    "kb_chunks": 3,
                    "uptime_s": int(time.monotonic() - STARTED_AT),
                },
            )
            return

        self._send_json(
            HTTPStatus.NOT_FOUND,
            {"code": "NOT_FOUND", "message": f"Unsupported path: {parsed.path}"},
        )

    def do_POST(self) -> None:
        parsed = urlparse(self.path)
        if parsed.path not in ("/api/v1/chat", "/api/chat", "/api/v1/chat/stream", "/api/chat/stream"):
            self._send_json(
                HTTPStatus.NOT_FOUND,
                {"code": "NOT_FOUND", "message": f"Unsupported path: {parsed.path}"},
            )
            return

        try:
            req = self._read_json_body()
        except Exception:
            self._send_json(
                HTTPStatus.BAD_REQUEST,
                {"code": "INVALID_REQUEST", "message": "请求体必须为合法 JSON"},
            )
            return

        question = str(req.get("question") or "").strip()
        if not question or len(question) > 200:
            self._send_json(
                HTTPStatus.BAD_REQUEST,
                {"code": "INVALID_REQUEST", "message": "question 长度需在 1 到 200 字之间"},
            )
            return

        user_type = str(req.get("user_type") or "visitor")
        if user_type not in ("visitor", "freshman"):
            user_type = "visitor"

        session_id = str(req.get("session_id") or f"s-{uuid.uuid4().hex[:12]}")
        trace_id = uuid.uuid4().hex[:8]
        query = parse_qs(parsed.query)
        mode = (query.get("mode", [None])[0] or self.default_mode).lower()

        if mode == "expired":
            self._send_json(
                HTTPStatus.NOT_FOUND,
                {"code": "SESSION_NOT_FOUND", "message": "会话已过期，请重建会话"},
            )
            return

        sentences, sources = _build_sentences(question, user_type)

        if parsed.path in ("/api/v1/chat", "/api/chat"):
            self._send_json(
                HTTPStatus.OK,
                {
                    "session_id": session_id,
                    "answer": "".join(sentences),
                    "intent": "campus_qa",
                    "sources": sources,
                    "trace_id": trace_id,
                    "elapsed_ms": 120,
                },
            )
            return

        self._handle_stream(session_id, trace_id, sentences, sources, mode)

    def _write_chunk(self, payload: bytes, split_utf8: bool = False) -> None:
        if not split_utf8:
            self.wfile.write(payload)
            self.wfile.flush()
            return

        # 刻意在多字节 UTF-8 字符中间拆包发送，用于验证客户端 Decoder 不会乱码
        step = 7
        for i in range(0, len(payload), step):
            self.wfile.write(payload[i : i + step])
            self.wfile.flush()
            time.sleep(0.02)

    def _handle_stream(
        self,
        session_id: str,
        trace_id: str,
        sentences: list[str],
        sources: list[dict[str, str]],
        mode: str,
    ) -> None:
        self.send_response(HTTPStatus.OK)
        self.send_header("Content-Type", "text/event-stream; charset=utf-8")
        self.send_header("Cache-Control", "no-cache")
        self.send_header("Connection", "close")
        self.send_header("X-Accel-Buffering", "no")
        self.send_header("Access-Control-Allow-Origin", "*")
        self.end_headers()

        start_ms = time.monotonic()
        use_crlf = mode == "split_utf8"
        split_utf8 = mode == "split_utf8"

        try:
            self._write_chunk(
                _format_sse(
                    "meta",
                    {"session_id": session_id, "trace_id": trace_id, "intent": "campus_qa"},
                    use_crlf=use_crlf,
                ),
                split_utf8=split_utf8,
            )

            if mode == "error":
                time.sleep(0.2)
                self._write_chunk(
                    _format_sse(
                        "error",
                        {
                            "code": "LLM_UNAVAILABLE",
                            "message": "模拟异常：当前回答服务暂时不可用，请稍后再试。",
                        },
                        use_crlf=use_crlf,
                    )
                )
                return

            if mode == "slow_first":
                time.sleep(6.0)

            for index, text in enumerate(sentences):
                time.sleep(self.server_delay)
                self._write_chunk(
                    _format_sse("sentence", {"text": text, "index": index}, use_crlf=use_crlf),
                    split_utf8=split_utf8,
                )
                if mode == "ping" and index == 0:
                    self._write_chunk(
                        _format_sse("ping", {"ts": int(time.time())}, use_crlf=use_crlf)
                    )
                if mode == "mid_drop" and index == 0 and session_id not in self._dropped_sessions:
                    # 首次在该会话推送第 0 句后故意断流，验证客户端指数退避重连
                    self._dropped_sessions.add(session_id)
                    return
                if mode == "total_timeout" and index == 0:
                    # 首句到达后长时间阻塞，触发客户端 20s 整轮超时
                    time.sleep(22.0)

            total_ms = int((time.monotonic() - start_ms) * 1000)
            self._write_chunk(
                _format_sse(
                    "done",
                    {"total_ms": total_ms, "sources": sources},
                    use_crlf=use_crlf,
                ),
                split_utf8=split_utf8,
            )
        except (BrokenPipeError, ConnectionResetError, ConnectionAbortedError):
            print(f"[SSE] client disconnected (trace_id={trace_id})", flush=True)


def main() -> None:
    parser = argparse.ArgumentParser(description="交互层 C 本地 Mock SSE 服务")
    parser.add_argument("--host", default="127.0.0.1", help="监听地址，默认 127.0.0.1")
    parser.add_argument("--port", type=int, default=8000, help="监听端口，默认 8000")
    parser.add_argument("--delay", type=float, default=0.5, help="每句推送间隔（秒），默认 0.5")
    parser.add_argument(
        "--mode",
        default="normal",
        choices=("normal", "ping", "slow_first", "error", "expired", "split_utf8", "mid_drop", "total_timeout"),
        help="默认响应模式，也可通过 ?mode=xxx 覆盖",
    )
    args = parser.parse_args()

    MockSseHandler.server_delay = max(0.0, args.delay)
    MockSseHandler.default_mode = args.mode

    server = ThreadingHTTPServer((args.host, args.port), MockSseHandler)
    print(
        f"Mock SSE server running at http://{args.host}:{args.port} "
        f"(mode={args.mode}, delay={args.delay}s)",
        flush=True,
    )
    print("Endpoints: GET /api/v1/health, POST /api/v1/chat, POST /api/v1/chat/stream", flush=True)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nMock SSE server stopped.")
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
