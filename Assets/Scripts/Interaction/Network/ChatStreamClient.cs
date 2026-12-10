using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Text;
using System.Threading;
using CampusGuide.Core;
using CampusGuide.Interaction.Contracts;
using UnityEngine;
using UnityEngine.Networking;

namespace CampusGuide.Interaction.Network
{
    /// <summary>
    /// 基于 UnityWebRequest + DownloadHandlerScript 的 SSE 流式问答客户端。
    /// 支持 UTF-8 半包保护、空行事件分割、连接/首句/整轮超时自动降级 /api/v1/chat、404 重置会话及即时打断。
    /// </summary>
    public sealed class ChatStreamClient : MonoBehaviour, IChatStreamClient
    {
        [Header("后端服务地址")]
        [SerializeField] private string baseUrl = "http://127.0.0.1:8000";

        [Header("超时配置（秒，按交互层契约）")]
        [SerializeField] private float connectTimeoutSeconds = 3f;
        [SerializeField] private float firstSentenceTimeoutSeconds = 5f;
        [SerializeField] private float totalTurnTimeoutSeconds = 20f;
        [SerializeField] private float streamIdleTimeoutSeconds = 30f;

        private const int MaxQuestionLength = 200;

        public string CurrentSessionId { get; private set; }
        public string LastTraceId { get; private set; }
        public bool IsRequestActive => _activeGeneration > 0 && _requestRunning;

        public event Action<ChatMetaInfo> OnMeta;
        public event Action<SentenceEvent> OnSentence;
        public event Action<ChatDoneInfo> OnDone;
        public event Action<string, string> OnError;

        private UnityWebRequest _activeRequest;
        private SseStreamDownloadHandler _activeHandler;
        private Coroutine _activeCoroutine;
        private int _turnGeneration;
        private int _activeGeneration;
        private bool _requestRunning;

        public void SetBaseUrl(string url)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                baseUrl = url.Trim().TrimEnd('/');
            }
        }

        public string GetBaseUrl() => string.IsNullOrWhiteSpace(baseUrl) ? "http://127.0.0.1:8000" : baseUrl.TrimEnd('/');

        public void ResetSession()
        {
            CurrentSessionId = null;
            LastTraceId = null;
        }

        public void AbortCurrentRequest()
        {
            _turnGeneration++;
            _activeGeneration = 0;
            _requestRunning = false;

            if (_activeCoroutine != null)
            {
                StopCoroutine(_activeCoroutine);
                _activeCoroutine = null;
            }

            if (_activeRequest != null)
            {
                try
                {
                    _activeRequest.Abort();
                }
                catch (Exception)
                {
                    // 忽略已释放请求的异常
                }
                _activeRequest.Dispose();
                _activeRequest = null;
            }

            _activeHandler = null;
        }

        public void CheckHealth(Action<bool, string> onResult)
        {
            StartCoroutine(HealthCoroutine(onResult));
        }

        public void SendQuestion(string question, string userType = "visitor")
        {
            string normalized = NormalizeQuestion(question);
            if (string.IsNullOrEmpty(normalized))
            {
                OnError?.Invoke("EMPTY_QUESTION", "提问内容不能为空，请重新输入。");
                return;
            }

            string normalizedUserType = userType == "freshman" ? "freshman" : "visitor";

            AbortCurrentRequest();
            int gen = ++_turnGeneration;
            _activeGeneration = gen;
            _requestRunning = true;
            _activeCoroutine = StartCoroutine(ExecuteTurnCoroutine(gen, normalized, normalizedUserType));
        }

        private void Update()
        {
            if (_requestRunning && _activeHandler != null && _activeGeneration == _turnGeneration)
            {
                DrainHandlerEvents(_activeGeneration);
            }
        }

        private void OnDestroy()
        {
            AbortCurrentRequest();
        }

        private IEnumerator HealthCoroutine(Action<bool, string> onResult)
        {
            string url = GetBaseUrl() + "/api/v1/health";
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 3;
                yield return req.SendWebRequest();

                if (req.result == UnityWebRequest.Result.Success)
                {
                    onResult?.Invoke(true, req.downloadHandler.text);
                }
                else
                {
                    onResult?.Invoke(false, $"HTTP {req.responseCode}: {req.error}");
                }
            }
        }

        private IEnumerator ExecuteTurnCoroutine(int gen, string question, string userType)
        {
            bool sseSucceeded = false;
            string failReason = null;
            bool retriedAfter404 = false;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                yield return RunSseAttempt(
                    gen,
                    question,
                    userType,
                    result => sseSucceeded = result,
                    reason => failReason = reason
                );

                if (gen != _turnGeneration) yield break;
                if (sseSucceeded)
                {
                    FinishTurn(gen);
                    yield break;
                }

                // 404 表示会话可能已过期：清空 session_id 后重试一次流式
                if (failReason == "SESSION_EXPIRED_404" && !retriedAfter404)
                {
                    retriedAfter404 = true;
                    Debug.LogWarning("[ChatStreamClient] 后端返回 404，清空 session_id 后重试一次流式请求。");
                    CurrentSessionId = null;
                    continue;
                }

                break;
            }

            if (gen != _turnGeneration) yield break;

            // 降级路径：尝试 1 次非流式 /api/v1/chat
            Debug.LogWarning($"[ChatStreamClient] 流式请求未完成（原因：{failReason}），自动降级为 /api/v1/chat。");
            bool fallbackSucceeded = false;
            string fallbackError = null;

            yield return RunNonStreamingFallback(
                gen,
                question,
                userType,
                ok => fallbackSucceeded = ok,
                err => fallbackError = err
            );

            if (gen != _turnGeneration) yield break;

            if (!fallbackSucceeded)
            {
                FinishTurn(gen);
                OnError?.Invoke("NETWORK_FALLBACK_FAILED", string.IsNullOrEmpty(fallbackError)
                    ? "网络有点问题，请稍后再试。"
                    : fallbackError);
                yield break;
            }

            FinishTurn(gen);
        }

        private IEnumerator RunSseAttempt(
            int gen,
            string question,
            string userType,
            Action<bool> setSuccess,
            Action<string> setFailReason)
        {
            string url = GetBaseUrl() + "/api/v1/chat/stream";
            string bodyJson = BuildRequestJson(CurrentSessionId, question, userType);
            byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson);

            var handler = new SseStreamDownloadHandler();
            var req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST);
            req.uploadHandler = new UploadHandlerRaw(bodyBytes);
            req.downloadHandler = handler;
            req.SetRequestHeader("Content-Type", "application/json; charset=utf-8");
            req.SetRequestHeader("Accept", "text/event-stream");
            req.timeout = 0; // 流式场景禁止设为固定正值，由下方手动计时器控制

            _activeRequest = req;
            _activeHandler = handler;

            Debug.Log($"[ChatStreamClient] 发起 SSE 请求：{url} | question={question}");
            UnityWebRequestAsyncOperation op = req.SendWebRequest();

            float startTime = Time.realtimeSinceStartup;
            float lastActivityTime = startTime;
            bool receivedAnyByte = false;
            bool receivedFirstSentence = false;
            bool receivedDone = false;
            bool receivedErrorEvent = false;
            string streamErrorReason = null;

            Action<SentenceEvent> sentenceTracker = _ =>
            {
                if (!receivedFirstSentence)
                {
                    receivedFirstSentence = true;
                }
            };
            Action<ChatDoneInfo> doneTracker = _ => receivedDone = true;
            Action<string, string> errTracker = (code, msg) =>
            {
                receivedErrorEvent = true;
                streamErrorReason = $"{code}: {msg}";
            };

            OnSentence += sentenceTracker;
            OnDone += doneTracker;
            OnError += errTracker;

            try
            {
                while (!op.isDone)
                {
                    if (gen != _turnGeneration)
                    {
                        setSuccess(false);
                        setFailReason("ABORTED");
                        yield break;
                    }

                    if (handler.ConsumeActivityFlag())
                    {
                        receivedAnyByte = true;
                        lastActivityTime = Time.realtimeSinceStartup;
                    }

                    DrainHandlerEvents(gen);

                    if (receivedErrorEvent)
                    {
                        setSuccess(false);
                        setFailReason(streamErrorReason ?? "SSE_ERROR_EVENT");
                        yield break;
                    }

                    if (receivedDone)
                    {
                        setSuccess(true);
                        yield break;
                    }

                    float now = Time.realtimeSinceStartup;
                    float elapsed = now - startTime;

                    if (!receivedAnyByte && req.responseCode == 0 && elapsed > connectTimeoutSeconds)
                    {
                        AbortSingleRequest(req);
                        setSuccess(false);
                        setFailReason("CONNECT_TIMEOUT_3S");
                        yield break;
                    }

                    if (!receivedFirstSentence && elapsed > firstSentenceTimeoutSeconds)
                    {
                        AbortSingleRequest(req);
                        setSuccess(false);
                        setFailReason("FIRST_SENTENCE_TIMEOUT_5S");
                        yield break;
                    }

                    if (elapsed > totalTurnTimeoutSeconds)
                    {
                        AbortSingleRequest(req);
                        setSuccess(false);
                        setFailReason("TOTAL_TIMEOUT_20S");
                        yield break;
                    }

                    if (now - lastActivityTime > streamIdleTimeoutSeconds)
                    {
                        AbortSingleRequest(req);
                        setSuccess(false);
                        setFailReason("STREAM_IDLE_TIMEOUT_30S");
                        yield break;
                    }

                    yield return null;
                }

                if (gen != _turnGeneration)
                {
                    setSuccess(false);
                    setFailReason("ABORTED");
                    yield break;
                }

                // 处理收尾数据
                DrainHandlerEvents(gen);

                if (req.responseCode == 404 && !string.IsNullOrEmpty(CurrentSessionId))
                {
                    setSuccess(false);
                    setFailReason("SESSION_EXPIRED_404");
                    yield break;
                }

                if (req.result != UnityWebRequest.Result.Success && !receivedDone)
                {
                    setSuccess(false);
                    setFailReason($"HTTP_{req.responseCode}_{req.error}");
                    yield break;
                }

                if (receivedErrorEvent)
                {
                    setSuccess(false);
                    setFailReason(streamErrorReason ?? "SSE_ERROR_EVENT");
                    yield break;
                }

                if (!receivedDone && !receivedFirstSentence)
                {
                    setSuccess(false);
                    setFailReason("EMPTY_STREAM");
                    yield break;
                }

                setSuccess(true);
            }
            finally
            {
                OnSentence -= sentenceTracker;
                OnDone -= doneTracker;
                OnError -= errTracker;

                if (_activeRequest == req)
                {
                    _activeRequest = null;
                    _activeHandler = null;
                }
                req.Dispose();
            }
        }

        private IEnumerator RunNonStreamingFallback(
            int gen,
            string question,
            string userType,
            Action<bool> setSuccess,
            Action<string> setErrorMessage)
        {
            string url = GetBaseUrl() + "/api/v1/chat";

            for (int attempt = 0; attempt < 2; attempt++)
            {
                string bodyJson = BuildRequestJson(CurrentSessionId, question, userType);
                byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson);

                using (UnityWebRequest req = new UnityWebRequest(url, UnityWebRequest.kHttpVerbPOST))
                {
                    req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                    req.downloadHandler = new DownloadHandlerBuffer();
                    req.SetRequestHeader("Content-Type", "application/json; charset=utf-8");
                    req.timeout = Mathf.CeilToInt(totalTurnTimeoutSeconds);

                    yield return req.SendWebRequest();

                    if (gen != _turnGeneration) yield break;

                    if (req.responseCode == 404 && !string.IsNullOrEmpty(CurrentSessionId) && attempt == 0)
                    {
                        CurrentSessionId = null;
                        continue;
                    }

                    if (req.result != UnityWebRequest.Result.Success)
                    {
                        setSuccess(false);
                        setErrorMessage("网络有点问题，请稍后再试。");
                        yield break;
                    }

                    string raw = req.downloadHandler.text;
                    ChatFallbackResponse parsed = JsonUtility.FromJson<ChatFallbackResponse>(raw);
                    if (parsed == null || string.IsNullOrEmpty(parsed.answer))
                    {
                        setSuccess(false);
                        setErrorMessage("服务器返回格式异常，请稍后再试。");
                        yield break;
                    }

                    if (!string.IsNullOrEmpty(parsed.session_id)) CurrentSessionId = parsed.session_id;
                    if (!string.IsNullOrEmpty(parsed.trace_id)) LastTraceId = parsed.trace_id;

                    OnMeta?.Invoke(new ChatMetaInfo
                    {
                        SessionId = parsed.session_id,
                        TraceId = parsed.trace_id,
                        Intent = parsed.intent
                    });

                    OnSentence?.Invoke(new SentenceEvent
                    {
                        Text = parsed.answer,
                        Index = 0,
                        IsLast = true
                    });

                    OnDone?.Invoke(new ChatDoneInfo
                    {
                        TotalMs = parsed.elapsed_ms,
                        SourcesSummary = FormatSources(parsed.sources)
                    });

                    setSuccess(true);
                    yield break;
                }
            }
        }

        private void DrainHandlerEvents(int gen)
        {
            if (_activeHandler == null) return;

            while (gen == _turnGeneration && _activeHandler.TryDequeueEvent(out RawSseEvent rawEvent))
            {
                DispatchParsedSseEvent(rawEvent);
            }
        }

        private void DispatchParsedSseEvent(RawSseEvent rawEvent)
        {
            if (string.IsNullOrWhiteSpace(rawEvent.DataJson)) return;

            string eventType = rawEvent.EventType;
            if (string.IsNullOrEmpty(eventType))
            {
                TypeOnlyProbe probe = JsonUtility.FromJson<TypeOnlyProbe>(rawEvent.DataJson);
                eventType = probe != null ? probe.type : string.Empty;
            }

            switch (eventType)
            {
                case "meta":
                    MetaPayload meta = JsonUtility.FromJson<MetaPayload>(rawEvent.DataJson);
                    if (meta != null)
                    {
                        if (!string.IsNullOrEmpty(meta.session_id)) CurrentSessionId = meta.session_id;
                        if (!string.IsNullOrEmpty(meta.trace_id)) LastTraceId = meta.trace_id;

                        Debug.Log($"[ChatStreamClient] 收到 meta | session={meta.session_id} trace={meta.trace_id} intent={meta.intent}");
                        OnMeta?.Invoke(new ChatMetaInfo
                        {
                            SessionId = meta.session_id,
                            TraceId = meta.trace_id,
                            Intent = meta.intent
                        });
                    }
                    break;

                case "sentence":
                    SentencePayload sent = JsonUtility.FromJson<SentencePayload>(rawEvent.DataJson);
                    if (sent != null && !string.IsNullOrEmpty(sent.text))
                    {
                        Debug.Log($"[ChatStreamClient] 收到第 {sent.index} 句：{sent.text}");
                        OnSentence?.Invoke(new SentenceEvent
                        {
                            Text = sent.text,
                            Index = sent.index,
                            IsLast = false
                        });
                    }
                    break;

                case "done":
                    DonePayload done = JsonUtility.FromJson<DonePayload>(rawEvent.DataJson);
                    Debug.Log($"[ChatStreamClient] 流式回答结束 | total_ms={(done != null ? done.total_ms : 0)}");
                    OnDone?.Invoke(new ChatDoneInfo
                    {
                        TotalMs = done != null ? done.total_ms : 0,
                        SourcesSummary = done != null ? FormatSources(done.sources) : string.Empty
                    });
                    break;

                case "error":
                    ErrorPayload err = JsonUtility.FromJson<ErrorPayload>(rawEvent.DataJson);
                    string code = err != null && !string.IsNullOrEmpty(err.code) ? err.code : "SERVER_ERROR";
                    string msg = err != null && !string.IsNullOrEmpty(err.message) ? err.message : "服务暂时不可用，请稍后再试。";
                    Debug.LogWarning($"[ChatStreamClient] 收到错误事件 | code={code} message={msg}");
                    OnError?.Invoke(code, msg);
                    break;

                case "ping":
                    // 仅刷新活跃时间戳（已在 ConsumeActivityFlag 中完成）
                    break;
            }
        }

        private void FinishTurn(int gen)
        {
            if (gen == _turnGeneration)
            {
                _requestRunning = false;
                _activeCoroutine = null;
                _activeGeneration = 0;
            }
        }

        private static void AbortSingleRequest(UnityWebRequest req)
        {
            try
            {
                req.Abort();
            }
            catch (Exception)
            {
                // 忽略异常
            }
        }

        private static string NormalizeQuestion(string question)
        {
            if (string.IsNullOrWhiteSpace(question)) return string.Empty;
            string trimmed = question.Trim();
            return trimmed.Length > MaxQuestionLength ? trimmed.Substring(0, MaxQuestionLength) : trimmed;
        }

        private static string BuildRequestJson(string sessionId, string question, string userType)
        {
            string escapedQuestion = EscapeJson(question);
            string escapedUserType = EscapeJson(userType);

            if (string.IsNullOrEmpty(sessionId))
            {
                return $"{{\"question\":\"{escapedQuestion}\",\"user_type\":\"{escapedUserType}\"}}";
            }

            string escapedSession = EscapeJson(sessionId);
            return $"{{\"session_id\":\"{escapedSession}\",\"question\":\"{escapedQuestion}\",\"user_type\":\"{escapedUserType}\"}}";
        }

        private static string EscapeJson(string value)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            var sb = new StringBuilder(value.Length + 8);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                switch (c)
                {
                    case '\\': sb.Append("\\\\"); break;
                    case '"': sb.Append("\\\""); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.AppendFormat("\\u{0:X4}", (int)c);
                        else sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private static string FormatSources(SourceItem[] sources)
        {
            if (sources == null || sources.Length == 0) return string.Empty;
            var sb = new StringBuilder();
            for (int i = 0; i < sources.Length; i++)
            {
                if (i > 0) sb.Append("、");
                sb.Append(sources[i].title);
            }
            return sb.ToString();
        }

        // ---------- 底层流式解码与按空行切分事件 ----------

        private struct RawSseEvent
        {
            public string EventType;
            public string DataJson;
        }

        private sealed class SseStreamDownloadHandler : DownloadHandlerScript
        {
            private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
            private readonly StringBuilder _lineBuffer = new StringBuilder(1024);
            private readonly StringBuilder _dataBuffer = new StringBuilder(1024);
            private readonly ConcurrentQueue<RawSseEvent> _eventQueue = new ConcurrentQueue<RawSseEvent>();
            private char[] _charBuffer = new char[4096];
            private string _currentEventName = string.Empty;
            private int _activityFlag;

            public SseStreamDownloadHandler() : base(new byte[4096]) { }

            public bool ConsumeActivityFlag() => Interlocked.Exchange(ref _activityFlag, 0) == 1;

            public bool TryDequeueEvent(out RawSseEvent ev) => _eventQueue.TryDequeue(out ev);

            // 可能运行在非主线程：严禁调用 UnityEngine API，仅解码与入队
            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0) return true;

                Interlocked.Exchange(ref _activityFlag, 1);

                int maxChars = Encoding.UTF8.GetMaxCharCount(dataLength);
                if (maxChars > _charBuffer.Length)
                {
                    _charBuffer = new char[Math.Max(maxChars, _charBuffer.Length * 2)];
                }

                int charCount = _decoder.GetChars(data, 0, dataLength, _charBuffer, 0, false);
                for (int i = 0; i < charCount; i++)
                {
                    char ch = _charBuffer[i];
                    if (ch == '\r') continue;

                    if (ch == '\n')
                    {
                        ProcessCompletedLine(_lineBuffer.ToString());
                        _lineBuffer.Length = 0;
                    }
                    else
                    {
                        _lineBuffer.Append(ch);
                    }
                }

                return true;
            }

            protected override void CompleteContent()
            {
                if (_lineBuffer.Length > 0)
                {
                    ProcessCompletedLine(_lineBuffer.ToString());
                    _lineBuffer.Length = 0;
                }
                FlushPendingEvent();
            }

            private void ProcessCompletedLine(string line)
            {
                // 空行标志一条完整 SSE 事件结束（绝不可丢弃空行）
                if (line.Length == 0)
                {
                    FlushPendingEvent();
                    return;
                }

                if (line[0] == ':') return; // SSE 注释心跳行

                if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    _currentEventName = line.Substring(6).Trim();
                }
                else if (line.StartsWith("data:", StringComparison.Ordinal))
                {
                    string piece = line.Substring(5);
                    if (piece.Length > 0 && piece[0] == ' ') piece = piece.Substring(1);
                    if (_dataBuffer.Length > 0) _dataBuffer.Append('\n');
                    _dataBuffer.Append(piece);
                }
            }

            private void FlushPendingEvent()
            {
                if (_dataBuffer.Length == 0)
                {
                    _currentEventName = string.Empty;
                    return;
                }

                _eventQueue.Enqueue(new RawSseEvent
                {
                    EventType = _currentEventName,
                    DataJson = _dataBuffer.ToString()
                });

                _currentEventName = string.Empty;
                _dataBuffer.Length = 0;
            }
        }

        // ---------- JSON DTOs（兼容 JsonUtility） ----------

        [Serializable]
        private class TypeOnlyProbe
        {
            public string type;
        }

        [Serializable]
        private class MetaPayload
        {
            public string session_id;
            public string trace_id;
            public string intent;
        }

        [Serializable]
        private class SentencePayload
        {
            public string text;
            public int index;
        }

        [Serializable]
        private class SourceItem
        {
            public string title;
            public string source;
        }

        [Serializable]
        private class DonePayload
        {
            public int total_ms;
            public SourceItem[] sources;
        }

        [Serializable]
        private class ErrorPayload
        {
            public string code;
            public string message;
        }

        [Serializable]
        private class ChatFallbackResponse
        {
            public string session_id;
            public string answer;
            public string intent;
            public SourceItem[] sources;
            public string trace_id;
            public int elapsed_ms;
        }
    }
}
