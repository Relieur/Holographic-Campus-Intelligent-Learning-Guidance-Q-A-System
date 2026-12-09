"""知识库导入 CLI：解析 -> 清洗 -> 切分 -> 输出 chunks.jsonl。

阶段 1 只落地「可检查的切分结果」；向量化与 Chroma 入库在下一步接入。

用法：
    python scripts/ingest.py                       # 默认读 knowledge/raw，没有则读 samples
    python scripts/ingest.py --src knowledge/samples --out knowledge/build/chunks.jsonl
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

BASE_DIR = Path(__file__).resolve().parent.parent
sys.path.insert(0, str(BASE_DIR))

from app.core.chunker import build_chunks  # noqa: E402
from app.store.parser import iter_files, parse_file  # noqa: E402


def _default_src() -> Path:
    raw = BASE_DIR / "knowledge" / "raw"
    if raw.exists() and any(iter_files(raw)):
        return raw
    return BASE_DIR / "knowledge" / "samples"


def main() -> int:
    parser = argparse.ArgumentParser(description="校园知识库解析与切分")
    parser.add_argument("--src", default="", help="素材目录，默认 knowledge/raw（不存在则 samples）")
    parser.add_argument("--out", default="knowledge/build/chunks.jsonl", help="切分结果输出路径")
    parser.add_argument("--target", type=int, default=400, help="目标块长度（字）")
    parser.add_argument("--max", dest="max_len", type=int, default=500, help="单块最大长度（字）")
    parser.add_argument("--overlap", type=int, default=60, help="相邻块重叠长度（字）")
    parser.add_argument("--min", dest="min_len", type=int, default=80, help="过短块合并阈值（字）")
    parser.add_argument("--preview", type=int, default=3, help="预览条数")
    parser.add_argument("--index", action="store_true", help="同时写入 Chroma 向量库")
    args = parser.parse_args()

    src = Path(args.src) if args.src else _default_src()
    if not src.is_absolute():
        src = BASE_DIR / src
    if not src.exists():
        print(f"[ERROR] 素材目录不存在：{src}")
        return 1

    files = list(iter_files(src))
    if not files:
        print(f"[ERROR] {src} 下没有可解析的文件")
        return 1

    out = Path(args.out)
    if not out.is_absolute():
        out = BASE_DIR / out
    out.parent.mkdir(parents=True, exist_ok=True)

    all_chunks = []
    print(f"来源：{src}")
    print(f"{'文件':<32}{'段落':>6}{'块数':>6}")
    print("-" * 46)

    with out.open("w", encoding="utf-8") as handle:
        for path in files:
            try:
                doc = parse_file(path)
            except Exception as exc:  # 单个文件失败不影响其余素材
                print(f"[WARN] 跳过 {path.name}：{exc}")
                continue
            chunks = build_chunks(
                doc,
                target=args.target,
                max_len=args.max_len,
                overlap=args.overlap,
                min_len=args.min_len,
            )
            if not chunks:
                print(f"[WARN] {path.name} 未解析出内容")
                continue
            print(f"{path.name:<32}{len(doc.sections):>6}{len(chunks):>6}")
            for chunk in chunks:
                handle.write(
                    json.dumps(
                        {
                            "chunk_id": chunk.chunk_id,
                            "doc_id": chunk.doc_id,
                            "title": chunk.title,
                            "section_path": chunk.section_path,
                            "text": chunk.text,
                            "context_text": chunk.context_text,
                            "category": chunk.category,
                            "location": chunk.location,
                            "source": chunk.source,
                            "updated_at": chunk.updated_at,
                        },
                        ensure_ascii=False,
                    )
                    + "\n"
                )
            all_chunks.extend(chunks)

    if not all_chunks:
        print("[ERROR] 没有生成任何 chunk")
        return 1

    lengths = [len(chunk.text) for chunk in all_chunks]
    print("-" * 46)
    print(f"文档 {len(files)} 个，chunk {len(all_chunks)} 个")
    print(f"长度：最小 {min(lengths)}，平均 {sum(lengths) // len(lengths)}，最大 {max(lengths)}")
    print(f"输出：{out}")

    if args.index:
        from app.config import get_settings
        from app.store.chroma import get_vector_store

        settings = get_settings()
        store = get_vector_store(settings)
        count = store.rebuild(all_chunks)
        print(f"向量库：{settings.chroma_path}（{count} 条，模型 {store.embedder.name}）")

    for index, chunk in enumerate(all_chunks[: args.preview], start=1):
        preview = chunk.text.replace("\n", " ")[:80]
        print(f"\n[{index}] {chunk.chunk_id}（{len(chunk.text)} 字）")
        print(f"    路径：{chunk.section_path}")
        print(f"    内容：{preview}…")

    return 0


if __name__ == "__main__":
    raise SystemExit(main())
