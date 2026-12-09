"""文档解析：把 docx / pdf / md / txt / html 统一转成带标题路径的 Section。

阶段 1 只做「文档 -> 结构化段落」，不涉及向量化；解析结果交给 app/core/chunker.py 切块。
"""

from __future__ import annotations

import re
import unicodedata
from dataclasses import dataclass, field
from pathlib import Path

SUPPORTED_SUFFIXES = {".md", ".txt", ".docx", ".pdf", ".html", ".htm"}

_HEADING_RE = re.compile(r"^(#{1,6})\s+(.+)$")
_META_RE = re.compile(r"^[-*]\s*([A-Za-z_\u4e00-\u9fff]+)\s*[:：]\s*(.*)$")


@dataclass
class Section:
    """一个带层级路径的段落，如「图书馆 > 开放时间」。"""

    title: str
    section_path: str
    text: str
    meta: dict[str, str] = field(default_factory=dict)


@dataclass
class Document:
    doc_id: str
    title: str
    source: str = ""
    updated_at: str = ""
    sections: list[Section] = field(default_factory=list)


def clean_text(text: str) -> str:
    """去零宽/控制字符、全角空格、纯页码行，压缩空行；保留中文标点原样。"""
    text = text.replace("\u200b", "").replace("\ufeff", "").replace("\xa0", " ").replace("\u3000", " ")

    lines: list[str] = []
    for line in text.splitlines():
        line = "".join(ch for ch in line if ch == "\t" or unicodedata.category(ch) != "Cc")
        line = re.sub(r"[ \t]+", " ", line).strip()
        if re.fullmatch(r"\d{1,4}", line):  # 纯数字行多半是页码
            continue
        lines.append(line)

    text = "\n".join(lines)
    text = re.sub(r"\n{3,}", "\n\n", text)
    return text.strip()


def _strip_markdown(line: str) -> str:
    """去掉 Markdown 的引用、粗体、行内代码等标记，只留正文。"""
    line = re.sub(r"^\s*(>\s*)+", "", line)
    line = line.replace("**", "").replace("__", "").replace("`", "")
    return line.rstrip()


def _join_path(stack: list[tuple[int, str]]) -> str:
    return " > ".join(title for _, title in stack)


def _new_document(path: Path) -> Document:
    return Document(doc_id=path.stem, title=path.stem)


def parse_markdown(path: Path) -> Document:
    """按标题层级切段，标题下紧跟的 `- key: value` 视为元数据。"""
    doc = _new_document(path)
    lines = path.read_text(encoding="utf-8").splitlines()

    stack: list[tuple[int, str]] = []
    buffer: list[str] = []
    meta: dict[str, str] = {}
    title = doc.title

    def flush() -> None:
        text = clean_text("\n".join(buffer))
        if text:
            doc.sections.append(Section(title=title, section_path=_join_path(stack) or title, text=text, meta=dict(meta)))
        buffer.clear()
        meta.clear()

    index = 0
    while index < len(lines):
        line = lines[index]
        heading = _HEADING_RE.match(line.strip())
        if heading:
            flush()
            level = len(heading.group(1))
            title = heading.group(2).strip()
            while stack and stack[-1][0] >= level:
                stack.pop()
            stack.append((level, title))
            # 标题后连续的元数据行
            cursor = index + 1
            while cursor < len(lines):
                stripped = lines[cursor].strip()
                if not stripped:
                    cursor += 1
                    continue
                match = _META_RE.match(stripped)
                if not match:
                    break
                meta[match.group(1).lower()] = match.group(2).strip()
                cursor += 1
            index = cursor
            continue
        buffer.append(_strip_markdown(line))
        index += 1

    flush()
    if doc.sections:
        doc.source = doc.sections[0].meta.get("source", "")
        doc.updated_at = doc.sections[0].meta.get("updated_at", "")
    return doc


def parse_text(path: Path) -> Document:
    doc = _new_document(path)
    text = clean_text(path.read_text(encoding="utf-8", errors="ignore"))
    if text:
        doc.sections.append(Section(title=doc.title, section_path=doc.title, text=text))
    return doc


def parse_docx(path: Path) -> Document:
    from docx import Document as DocxDocument

    doc = _new_document(path)
    source = DocxDocument(str(path))

    stack: list[tuple[int, str]] = []
    buffer: list[str] = []
    title = doc.title

    def flush() -> None:
        text = clean_text("\n".join(buffer))
        if text:
            doc.sections.append(Section(title=title, section_path=_join_path(stack) or title, text=text))
        buffer.clear()

    try:
        blocks = list(source.iter_inner_content())
    except AttributeError:  # python-docx < 1.1
        blocks = list(source.paragraphs)

    for block in blocks:
        if hasattr(block, "rows"):  # 表格：整表转文本，保持行列对应
            rows = [" | ".join(cell.text.strip() for cell in row.cells) for row in block.rows]
            buffer.extend(row for row in rows if row.strip())
            continue

        text = block.text.strip()
        if not text:
            continue
        style = (block.style.name or "") if block.style else ""
        level_match = re.match(r"Heading (\d)", style)
        if level_match:
            flush()
            level = int(level_match.group(1))
            while stack and stack[-1][0] >= level:
                stack.pop()
            stack.append((level, text))
            title = text
            continue
        buffer.append(text)

    flush()
    return doc


def parse_pdf(path: Path) -> Document:
    import pdfplumber

    doc = _new_document(path)
    with pdfplumber.open(str(path)) as pdf:
        for page_no, page in enumerate(pdf.pages, start=1):
            text = clean_text(page.extract_text() or "")
            if not text:
                continue
            title = f"第{page_no}页"
            doc.sections.append(Section(title=title, section_path=f"{doc.title} > {title}", text=text))
    return doc


def parse_html(path: Path) -> Document:
    from bs4 import BeautifulSoup

    doc = _new_document(path)
    soup = BeautifulSoup(path.read_text(encoding="utf-8", errors="ignore"), "html.parser")
    for tag in soup(["script", "style", "nav", "footer", "header", "aside", "form", "noscript"]):
        tag.decompose()
    root = soup.body or soup

    stack: list[tuple[int, str]] = []
    buffer: list[str] = []
    title = doc.title

    def flush() -> None:
        text = clean_text("\n".join(buffer))
        if text:
            doc.sections.append(Section(title=title, section_path=_join_path(stack) or title, text=text))
        buffer.clear()

    for el in root.find_all(["h1", "h2", "h3", "h4", "h5", "h6", "p", "li", "table"]):
        if el.name.startswith("h") and len(el.name) == 2:
            text = el.get_text(" ", strip=True)
            if not text:
                continue
            flush()
            level = int(el.name[1])
            while stack and stack[-1][0] >= level:
                stack.pop()
            stack.append((level, text))
            title = text
            continue

        if el.find_parent("li"):  # 嵌套列表只取最外层
            continue

        if el.name == "table":
            rows = [
                " | ".join(cell.get_text(" ", strip=True) for cell in tr.find_all(["td", "th"]))
                for tr in el.find_all("tr")
            ]
            buffer.extend(row for row in rows if row.strip())
            continue

        text = el.get_text(" ", strip=True)
        if text:
            buffer.append(text)

    flush()
    return doc


_PARSERS = {
    ".md": parse_markdown,
    ".txt": parse_text,
    ".docx": parse_docx,
    ".pdf": parse_pdf,
    ".html": parse_html,
    ".htm": parse_html,
}


def parse_file(path: Path) -> Document:
    suffix = path.suffix.lower()
    if suffix not in _PARSERS:
        raise ValueError(f"不支持的格式：{path}")
    return _PARSERS[suffix](path)


def iter_files(src: Path):
    for path in sorted(src.rglob("*")):
        if path.is_file() and path.suffix.lower() in SUPPORTED_SUFFIXES:
            yield path
