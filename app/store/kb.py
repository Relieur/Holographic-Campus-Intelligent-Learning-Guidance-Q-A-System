"""知识库加载：解析 Markdown 语料为带元数据的 chunk。

阶段 0 使用 knowledge/samples 下的样例语料；阶段 1 接入 Chroma 后，
本模块继续负责"文档 -> chunk"这一层，向量化与检索另由 app/store/ 承担。
"""

import re
from dataclasses import dataclass, field
from pathlib import Path

_META_RE = re.compile(r"^[-*]\s*([A-Za-z_\u4e00-\u9fff]+)\s*[:：]\s*(.*)$")


@dataclass
class Chunk:
    chunk_id: str
    title: str
    text: str
    category: str = "概况"
    location: str = ""
    source: str = ""
    updated_at: str = ""
    doc_id: str = ""
    section_path: str = ""
    is_table: bool = False

    @property
    def context_text(self) -> str:
        """拼进提示词的文本，带标题路径帮助模型定位。"""
        path = self.section_path or self.title
        head = f"【{path}】" if path else ""
        return f"{head}{self.text}"


def parse_markdown(path: Path) -> list[Chunk]:
    """按 `## 标题` 切块，标题下紧跟的 `- key: value` 视为元数据。"""
    raw = path.read_text(encoding="utf-8")
    blocks = re.split(r"^##\s+", raw, flags=re.MULTILINE)[1:]

    chunks: list[Chunk] = []
    for index, block in enumerate(blocks):
        lines = block.splitlines()
        if not lines:
            continue
        title = lines[0].strip()

        meta: dict[str, str] = {}
        cursor = 1
        while cursor < len(lines):
            stripped = lines[cursor].strip()
            match = _META_RE.match(stripped)
            if match:
                meta[match.group(1).lower()] = match.group(2).strip()
                cursor += 1
                continue
            if stripped:
                break
            cursor += 1

        text = "\n".join(lines[cursor:]).strip()
        if not text:
            continue

        chunks.append(
            Chunk(
                chunk_id=f"{path.stem}#{index}",
                title=title,
                text=text,
                category=meta.get("category", "概况"),
                location=meta.get("location", ""),
                source=meta.get("source", ""),
                updated_at=meta.get("updated_at", ""),
            )
        )
    return chunks


def load_chunks(kb_dir: Path) -> list[Chunk]:
    """递归加载目录下所有 .md 语料。"""
    chunks: list[Chunk] = []
    for path in sorted(kb_dir.rglob("*.md")):
        chunks.extend(parse_markdown(path))
    return chunks
