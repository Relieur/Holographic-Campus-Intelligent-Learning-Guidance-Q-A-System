# 交互层（Unity 交互）开发说明

> 这份文档是给**中间交互同学（C）**看的。你的代码在 Unity 工程里，负责把后端、语音服务、表现层三者串起来。

| 项目 | 内容 |
|---|---|
| 项目 | 基于大语言模型的校园智能导学问答系统（全息导览） |
| 你的角色 | 交互层：网络通信、语音接入、对话状态机 |
| 技术栈 | Unity 2022.3 LTS + C# |
| 文档版本 | v0.1 |
| 日期 | 2026-12-04 |
| 相关文档 | [架构设计文档](architecture.md) · [表现层开发说明](for-frontend.md) |

---

## 1. 你负责什么

**一句话：负责"听得见、传得通、接得上"——用户的话能进来，后端的答案能出去，状态不乱。**

负责：

- 网络请求与 SSE 流式接收（`ChatStreamClient`）
- 语音识别（ASR）接入与端点检测
- 语音合成（TTS）接入与口型时间轴生成
- 对话状态机（待机 / 聆听 / 识别 / 思考 / 播报）
- `DialogueBus` 事件总线，向表现层广播
- 超时、重试、断线重连、降级兜底
- 联调工具（Mock 服务、联调记录）

**不负责**：

- 不做 3D 模型、动画、材质、视觉风格（B 的活）
- 不解析业务语义（问题理解、答案生成都在后端 A）
- 不做知识库与提示词

---

## 2. 你在系统中的位置

```
      用户语音 / 点击
            │
            ▼
┌──────────────────────────────┐   HTTP / SSE   ┌──────────────┐
│  交互层 C（你）                │◄──────────────►│   后端 A      │
│  ASR → 请求 → SSE → TTS       │                │  LLM + 知识库 │
│  状态机 + DialogueBus          │                └──────────────┘
└───────────────┬──────────────┘
                │ 事件（文本 / 音频 / 口型 / 状态）
                ▼
┌──────────────────────────────┐
│  表现层 B：场景 / 虚拟人 / UI  │
└──────────────────────────────┘
```

---

## 3. 后端接口契约

> 完整定义以《架构设计文档》第 8 章为准，这里只列你必须实现的部分。

### 3.1 端点

| 接口 | 方法 | 用途 | 优先级 |
|---|---|---|---|
| `/api/v1/chat/stream` | POST | SSE 逐句推送，**主用** | P0 |
| `/api/v1/chat` | POST | 一次性返回，流式失败时降级 | P0 |
| `/api/v1/health` | GET | 健康检查，联调前先调 | P1 |

### 3.2 请求

```json
{
  "session_id": "可选，首次不传",
  "question": "图书馆几点关门？",
  "user_type": "visitor"
}
```

- `session_id`：首次不传，从 `meta` 事件里取，之后每轮都带上
- `user_type`：`visitor` 或 `freshman`，默认 `visitor`
- `question`：≤ 200 字，前端做长度限制

### 3.3 SSE 事件

| type | 字段 | 你的处理 |
|---|---|---|
| `meta` | session_id, trace_id, intent | 保存 session_id 与 trace_id |
| `sentence` | text, index | 转发给 B（`OnAnswerSentence`） |
| `done` | total_ms, sources | 结束本轮（`OnAnswerCompleted`） |
| `error` | code, message | 显示 `message`（`OnDialogueError`） |
| `ping` | ts | 刷新存活时间 |

### 3.4 超时与重试

| 项 | 值 | 处理 |
|---|---|---|
| 连接超时 | 3 s | 直接进入降级流程 |
| 首句超时 | 5 s | 中止本轮，走降级 |
| 整轮超时 | 20 s | 中止，提示"回答超时" |
| 重试 | 1 次 | 换 `/chat` 非流式 |
| 二次失败 | — | 本地兜底话术（预置文本） |

### 3.5 会话与追踪

- `session_id` 存在内存即可（Unity 生命周期内有效），换人 / 重启时清空
- 每次请求记录 `trace_id`，出问题截图给 A
- 后端会话 30 分钟过期，过期后返回 404，此时清空本地 `session_id` 重试一次

---

## 4. SSE 客户端实现要点

### 4.1 为什么不能用默认的 `UnityWebRequest`

`UnityWebRequest` 默认收完整响应才回调；流式必须用 `DownloadHandlerScript` 重写 `ReceiveData`，边收边处理。

### 4.2 关键细节

1. **按行解析**：数据以 `\n` 分隔，必须缓存"半行"，下次拼接
2. **UTF-8 半包**：中文一个字符 3 字节，可能被截断到两个包之间 → 用 `System.Text.Decoder` 保留状态，不要每包都 `Encoding.UTF8.GetString`
3. **事件格式**：`event: xxx\n` + `data: {...}\n\n`，空行表示一个事件结束
4. **心跳**：`ping` 每 15 s 一次；30 s 没有任何数据判定断线，发起重连
5. **超时设置**：`request.timeout = 0`，自己用计时器控制，不要依赖 UnityWebRequest 超时
6. **中断**：用户打断或场景切换时 `request.Abort()`，同时通知状态机

### 4.3 代码骨架

```csharp
using System;
using System.Collections.Concurrent;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

public class ChatStreamClient : DownloadHandlerScript
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _lineBuffer = new StringBuilder();
    private readonly ConcurrentQueue<string> _events = new ConcurrentQueue<string>();

    public event Action<string> OnRawEvent; // 主线程派发

    public ChatStreamClient() : base(new byte[4096]) { }

    // 网络线程回调：只做解码与切行，禁止碰 Unity API
    protected override bool ReceiveData(byte[] data, int dataLength)
    {
        char[] chars = new char[Encoding.UTF8.GetMaxCharCount(dataLength)];
        int count = _decoder.GetChars(data, 0, dataLength, chars, 0);
        _lineBuffer.Append(chars, 0, count);

        string all = _lineBuffer.ToString();
        int lastNewline = all.LastIndexOf('\n');
        if (lastNewline < 0) return true;

        string complete = all.Substring(0, lastNewline + 1);
        _lineBuffer.Clear();
        _lineBuffer.Append(all.Substring(lastNewline + 1));

        foreach (string line in complete.Split('\n'))
        {
            if (!string.IsNullOrWhiteSpace(line)) _events.Enqueue(line.TrimEnd('\r'));
        }
        return true;
    }

    // 主线程 Update 中调用
    public void Pump()
    {
        while (_events.TryDequeue(out string line))
            OnRawEvent?.Invoke(line);
    }
}
```

> 真正的 SSE 解析（`event:` / `data:` 配对、JSON 反序列化）建议放在主线程的 `Pump()` 里做，避免在回调线程里碰 Unity 对象。

---

## 5. 对话状态机

### 5.1 状态与转换

| 当前状态 | 事件 | 下一状态 | 动作 |
|---|---|---|---|
| Idle | 用户点麦克风 / 唤醒词 | Listening | 启动 ASR，广播 `OnListeningStarted` |
| Listening | 检测到静音 800 ms / 用户点结束 | Recognizing | 停止收音 |
| Listening | ASR 无结果 | Idle | 提示"没听清" |
| Recognizing | 收到最终文本 | Thinking | 发请求，广播 `OnThinkingStarted` |
| Recognizing | 5 s 无结果 | Idle | 提示重试 |
| Thinking | 收到 `meta` + 首句 | Speaking | 广播句子，请求 TTS |
| Thinking | 5 s 无首句 | Error | 降级话术 |
| Speaking | 所有句子播完 | Idle | 广播 `OnAnswerCompleted` |
| Speaking | 用户打断 | Listening | 停止播放，中止请求 |
| Error | 2 s 后 | Idle | 清理状态 |

### 5.2 打断规则

- `Speaking` 状态下收到 `NotifyRequestStartListening`：立即停止 `AudioSource`、清空待播队列、`Abort()` 未完成的请求、进入 `Listening`
- 打断响应时间要求 ≤ 300 ms

### 5.3 线程模型

- `UnityWebRequest` 的 `ReceiveData` 在**非主线程**回调：只做解码、切行、入队
- 语音 SDK 回调可能在子线程：同样入队
- 所有事件广播统一在主线程 `Update()` 中派发，避免 B 的代码在子线程操作 Transform

---

## 6. 语音接入

### 6.1 抽象接口

```csharp
public interface ISpeechRecognizer
{
    void StartListening();
    void StopListening();
    event Action<string> OnPartial;
    event Action<string> OnFinal;
    event Action<string, string> OnError;
}

public interface ISpeechSynthesizer
{
    IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError);
}
```

### 6.2 服务选型

| 服务 | 能力 | 免费额度 | 备注 |
|---|---|---|---|
| 讯飞开放平台 | ASR + TTS | 有免费额度 | 中文效果好，WebSocket 接入 |
| 腾讯云 | ASR + TTS | 有试用额度 | 文档完善，SDK 支持 Unity |
| 阿里云 | ASR + TTS | 有试用额度 | 与后端同生态 |
| Edge TTS（非官方） | 仅 TTS | 免费 | 只做演示兜底，稳定性无保障 |

**结论建议**：ASR 用讯飞或腾讯（选接入顺手的），TTS 用同一家，减少两套签名与鉴权。账号自行注册，额度消耗记录到项目文档。

### 6.3 口型数据

- 优先：TTS 若返回音素 / viseme 时间戳，转成 `VisemeFrame[]`
- 降级：不返回时，按 20 ms 采样音频振幅生成 `Amplitude[]`
- 两样都没有时，`Visemes` 传空数组，B 会退化为只播说话动画
- `SpeechClip` 结构定义见 [表现层开发说明](for-frontend.md) 第 3.3 节

### 6.4 音频播放归属

TTS 合成出的 `AudioClip` 交给 B 播放（B 的 `AvatarSpeechPlayer` 负责），C 只负责合成与时间轴生成。这样口型、表情、音量集中在表现层控制。

---

## 7. 与表现层的事件契约

通过 `DialogueBus` 单例广播（完整定义见 [表现层开发说明](for-frontend.md)）。

### 7.1 你发布（C → B）

| 事件 | 参数 |
|---|---|
| `OnListeningStarted` | — |
| `OnListeningStopped` | — |
| `OnAsrPartial` | text |
| `OnAsrFinal` | text |
| `OnThinkingStarted` | — |
| `OnAnswerSentence` | SentenceEvent |
| `OnSpeechClipReady` | SpeechClip |
| `OnAnswerCompleted` | — |
| `OnDialogueError` | code, userMessage |

### 7.2 你订阅（B → C）

| 事件 | 参数 |
|---|---|
| `OnRequestStartListening` | — |
| `OnRequestStopListening` | — |
| `OnPlaybackFinished` | sentenceIndex |
| `OnAvatarReady` | — |

### 7.3 约定

- 事件名、参数结构一旦冻结不要改；确需修改，先改两份文档再改代码
- `OnDialogueError` 的 `userMessage` 必须是用户能看懂的话，不要直接把 `code` 丢给 B
- `OnAnswerSentence` 与 `OnSpeechClipReady` 可能交替到达，B 按 `index` 对齐

---

## 8. 异常与降级

| 场景 | 检测 | 处理 | 用户感知 |
|---|---|---|---|
| 后端连接失败 | 3 s 超时 | 重试 1 次 → `/chat` → 本地兜底 | "网络有点问题，请稍后再试" |
| 首句超时 | 5 s 无 `sentence` | 中止，走兜底 | 立即给出兜底话术 |
| SSE 断流 | 30 s 无数据 | 指数退避重连（1/2/4 s，最多 3 次） | 重连成功则继续，失败则兜底 |
| 会话过期 | 404 | 清空 session_id 重发一次 | 无感 |
| ASR 失败 | 错误回调 / 5 s 无结果 | 提示重说 | "没听清，请再说一遍" |
| TTS 失败 | 超时 / 错误 | 只显示字幕，不播音频 | 有字幕无声音 |
| 用户打断 | 点击 / 检测到新语音 | 停止播放与请求 | 立即响应 |
| 弱网 | 延迟 > 5 s | 显示"网络较慢"提示 | 有预期 |

### 本地兜底话术（预置）

```csharp
private static readonly string FallbackText =
    "网络有点慢，我先简单说明：具体信息可以咨询学院办公室。";
```

---

## 9. 工程规范

### 9.1 分支与目录

- 分支：`feature/c-<主题>`，例如 `feature/c-sse-client`
- 你的代码放在 `Assets/Scripts/Interaction/`
- 语音 SDK 放 `Assets/Plugins/`
- `Assets/Scenes`、`Assets/Prefabs` 归 B，**你不要改场景**，需要挂组件时通知 B

### 9.2 工程设置

- 2022.3 LTS，`Asset Serialization` = Force Text，`Visible Meta Files`
- 提交前确认 `.gitignore` 已排除 `Library/`、`Temp/`、`Logs/` 等

### 9.3 代码约定

- 网络、语音、状态机分三个目录，互不直接引用，通过接口与事件通信
- 所有异步操作必须可取消（`Abort` / `CancellationToken`）
- 不允许在 `Update()` 里做字符串拼接大对象，注意 GC
- 关键路径打日志：请求开始、首句到达、每句到达、结束、异常

---

## 10. 你的阶段任务

| 阶段 | 时间 | 任务 | 交付物 |
|---|---|---|---|
| 阶段 0 | 12.14 ~ 1.10 | SSE 客户端 + 本地 Mock 服务、状态机骨架、语音服务调研 | 能接收假数据的 demo |
| 阶段 1 | 1.11 ~ 2.21 | 接真实后端、ASR 接入、TTS 原型、重连与超时 | 语音问答闭环 |
| 阶段 2 | 2.22 ~ 3.7 | 全链路联调、打断处理、状态机完善 | 稳定对话链路 |
| 阶段 3 | 3.8 ~ 4.25 | 弱网降级、稳定性、联调回归 | 联调通过报告 |
| 阶段 4 | 4.26 ~ 5.2 | 演示模式、异常演练 | 可演示版本 |
| 阶段 5 | 5.3 ~ 5.23 | 演示环境与网络预案 | 答辩环境清单 |

> 后端没就绪时，先写一个本地 Mock SSE 服务（Python 脚本即可），模拟逐句推送，把你的链路先跑通。

---

## 11. 验收标准

- [ ] `ChatStreamClient` 能稳定接收逐句数据，中文无乱码
- [ ] 连接 / 首句 / 整轮超时按约定触发
- [ ] 断网 3 s 内出现兜底提示，网络恢复后能重连
- [ ] 打断响应 ≤ 300 ms
- [ ] 状态机无卡死，任意状态都有超时出口
- [ ] 连续运行 30 分钟无内存泄漏、无崩溃
- [ ] 与 B 的事件对接完整，13 个事件全部联通

---

## 12. 第一周上手清单

1. 实现 `ChatStreamClient`（第 4 章骨架），用本地 Mock SSE 服务验证
2. 搭 `DialogueBus` 与状态机骨架（Idle / Listening / Thinking / Speaking）
3. 调研讯飞、腾讯的 ASR + TTS：免费额度、Unity 接入方式、是否返回 viseme，写一页选型结论
4. 用 Postman 跑通 A 的 `/health` 和 `/chat`（后端就绪后）
5. 把联调记录模板建起来（见第 13 章）

---

## 13. 联调记录规范

每次联调问题按下面格式记到 `docs/联调记录.md`（由你维护）：

```
时间：2026-03-02 15:20
问题：流式第三句丢失
trace_id：a1b2c3
复现步骤：连续问 5 轮，第 3 轮开始丢句
现象：Unity 只显示 2 句，后端日志显示 3 句
定位：ReceiveData 半行缓存未处理 '\r'
结论：已修复，提交 c-20260302
```

---

## 附录：常见问题

**Q：我能不能自己调 LLM？**
不能。所有语义与知识都在后端，你只负责传输。

**Q：TTS 的音频我播还是 B 播？**
B 播。你只负责合成并给出 `SpeechClip`，播放、口型、音量归表现层。

**Q：UnityWebRequest 能不能直接设 timeout？**
流式场景不能，设 0 并自己计时，否则会在后台被杀。

**Q：Mock 服务要不要入库？**
要，放 `scripts/mock_sse.py`，方便后端没起来时继续开发。
