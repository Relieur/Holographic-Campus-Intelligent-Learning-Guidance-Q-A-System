"""句子聚合：把 LLM 的 token 流切成完整句子，供 SSE 逐句推送。

判据：句末标点（。！？；!?;）或换行；超过 max_len 字强切，防止模型不吐标点导致长时间不出句。
"""

_SENT_END = set("。！？；!?;\n")
# 不含半角冒号：时间（8:00）与比例会被误判为分句点
_CLAUSE_END = set("，,、：")


class SentenceAggregator:
    def __init__(self, max_len: int = 60):
        self._buffer = ""
        self._max_len = max_len

    def feed(self, text: str) -> list[str]:
        """喂入一段增量文本，返回本次可推送的完整句子列表。"""
        self._buffer += text
        sentences: list[str] = []

        while True:
            cut = self._find_cut()
            if cut < 0:
                break
            sentence = self._buffer[: cut + 1].strip()
            self._buffer = self._buffer[cut + 1 :]
            if sentence:
                sentences.append(sentence)

        return sentences

    def flush(self) -> list[str]:
        """流结束时把剩下的半句吐出去。"""
        tail = self._buffer.strip()
        self._buffer = ""
        return [tail] if tail else []

    def _find_cut(self) -> int:
        for index, char in enumerate(self._buffer):
            if char in _SENT_END:
                return index

        if len(self._buffer) >= self._max_len:
            # 超长时优先在分句标点处断开，避免把数字或词语切成两半
            for index in range(self._max_len - 1, 0, -1):
                if self._buffer[index] in _CLAUSE_END:
                    return index
            return self._max_len - 1
        return -1
