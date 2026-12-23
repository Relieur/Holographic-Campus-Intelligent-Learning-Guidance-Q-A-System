using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

namespace CampusGuide.Interaction.Network
{
    /// <summary>
    /// 问答接口来源条目。
    /// </summary>
    [Serializable]
    public struct SourceItem
    {
        public string title;
        public string source;
    }

    /// <summary>
    /// 基于 UnityWebRequest + DownloadHandlerScript 的 SSE 流式问答客户端。
    /// 支持 UTF-8 半包解码、按行缓存、超时控制、/api/v1/chat 降级与本地兜底话术。
    /// </summary>
    public sealed class ChatStreamClient : MonoBehaviour
    {
        private const string FallbackText =
            "网络有点慢，我先简单说明：具体信息可以咨询学院办公室。";

        [Header("服务端地址")]
        [SerializeField] private string baseUrl = "http://127.0.0.1:8000";

        [Header("超时配置（秒）")]
        [SerializeField] private float connectTimeoutSeconds = 3f;
        [SerializeField] private float firstSentenceTimeoutSeconds = 5f;
        [SerializeField] private float totalTimeoutSeconds = 20f;
        [SerializeField] private float heartbeatTimeoutSeconds = 30f;

        [Header("重连配置")]
        [SerializeField] private int maxReconnectAttempts = 3;

        private static readonly float[] BackoffDelays = { 1f, 2f, 4f };

        // 网络线程只写队列，主线程 Pump 消费
        private SseDownloadHandler _activeHandler;
        private UnityWebRequest _activeRequest;
        private Coroutine _activeCoroutine;

        private int _requestGeneration;
        private bool _isRequestActive;
        private bool _receivedAnyResponse;
        private bool _receivedFirstSentence;
        private bool _receivedDone;
        private float _requestStartTime;
        private float _lastPacketTime;

        private string _pendingEventType = string.Empty;
        private string _sessionId = string.Empty;
        private string _lastTraceId = string.Empty;
        private int _highestSentenceIndex = -1;

        public string SessionId => _sessionId;
        public string LastTraceId => _lastTraceId;
        public bool IsBusy => _isRequestActive;

        public event Action<string, string, string> OnMeta;          // (sessionId, traceId, intent)
        public event Action<string, int> OnSentence;                 // (text, index)
        public event Action<int, SourceItem[]> OnDone;               // (totalMs, sources)
        public event Action<string, string> OnError;                 // (code, userMessage)
        public event Action<string> OnStatusNotice;                  // 弱网/重连等状态提示

        private void Update()
        {
            if (!_isRequestActive) return;

            if (_activeHandler != null)
            {
                while (_activeHandler.TryDequeueLine(out string line))
                {
                    _receivedAnyResponse = true;
                    _lastPacketTime = Time.unscaledTime;
                    HandleSseLine(line);
                }
            }

            CheckTimeouts();
        }

        private void OnDestroy()
        {
            AbortCurrentRequest();
        }

        public void SetBaseUrl(string url)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                baseUrl = url.TrimEnd('/');
            }
        }

        public void ResetSession()
        {
            _sessionId = string.Empty;
        }

        public void CheckHealth(Action<bool, string> callback)
        {
            StartCoroutine(CheckHealthCoroutine(callback));
        }

        public void SendQuestion(string question, string userType = "visitor", string modeQuery = "")
        {
            if (string.IsNullOrWhiteSpace(question))
            {
                OnError?.Invoke("INVALID_REQUEST", "请先输入或说出您的问题。");
                return;
            }

            string trimmed = question.Trim();
            if (trimmed.Length > 200)
            {
                trimmed = trimmed.Substring(0, 200);
            }

            if (userType != "visitor" && userType != "freshman")
            {
                userType = "visitor";
            }

            AbortCurrentRequest();

            int generation = ++_requestGeneration;
            _activeCoroutine = StartCoroutine(ExecuteQuestionCoroutine(generation, trimmed, userType, modeQuery));
        }

        /// <summary>
        /// 立即中止当前进行中的请求（供打断或场景切换调用）。
        /// </summary>
        public void AbortCurrentRequest()
        {
            _requestGeneration++;
            _isRequestActive = false;

            if (_activeCoroutine != null)
            {
                StopCoroutine(_activeCoroutine);
                _activeCoroutine = null;
            }

            CleanupActiveTransport();
        }

        private void CleanupActiveTransport()
        {
            if (_activeRequest != null)
            {
                try
                {
                    _activeRequest.Abort();
                }
                catch
                {
                    // 已结束或已释放的请求忽略中止异常
                }
                _activeRequest.Dispose();
                _activeRequest = null;
            }

            _activeHandler = null;
            _pendingEventType = string.Empty;
        }

        private IEnumerator CheckHealthCoroutine(Action<bool, string> callback)
        {
            string url = $"{baseUrl.TrimEnd('/')}/api/v1/health";
            using (UnityWebRequest req = UnityWebRequest.Get(url))
            {
                req.timeout = 3;
                yield return req.SendWebRequest();

                if (req.result == UnityWebRequest.Result.Success)
                {
                    callback?.Invoke(true, req.downloadHandler.text);
                }
                else
                {
                    callback?.Invoke(false, req.error);
                }
            }
        }

        private IEnumerator ExecuteQuestionCoroutine(int generation, string question, string userType, string modeQuery)
        {
            bool sessionRetried = false;
            int reconnectCount = 0;
            _highestSentenceIndex = -1;

            while (generation == _requestGeneration)
            {
                string streamUrl = $"{baseUrl.TrimEnd('/')}/api/v1/chat/stream";
                if (!string.IsNullOrWhiteSpace(modeQuery))
                {
                    streamUrl += $"?mode={UnityWebRequest.EscapeURL(modeQuery)}";
                }

                string bodyJson = BuildRequestJson(question, userType);
                byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson);

                _activeHandler = new SseDownloadHandler();
                _activeRequest = new UnityWebRequest(streamUrl, UnityWebRequest.kHttpVerbPOST)
                {
                    uploadHandler = new UploadHandlerRaw(bodyBytes),
                    downloadHandler = _activeHandler,
                    timeout = 0 // 流式请求禁止使用内置短超时，统一在 Update 自计时
                };
                _activeRequest.SetRequestHeader("Content-Type", "application/json; charset=utf-8");
                _activeRequest.SetRequestHeader("Accept", "text/event-stream");

                _pendingEventType = string.Empty;
                _receivedAnyResponse = false;
                _receivedFirstSentence = false;
                _receivedDone = false;
                _requestStartTime = Time.unscaledTime;
                _lastPacketTime = _requestStartTime;
                _isRequestActive = true;

                UnityWebRequestAsyncOperation op = _activeRequest.SendWebRequest();
                while (!op.isDone && generation == _requestGeneration && _isRequestActive)
                {
                    yield return null;
                }

                if (generation != _requestGeneration)
                {
                    CleanupActiveTransport();
                    yield break;
                }

                // 排空结束前网络线程可能刚入队的最后几行
                if (_activeHandler != null)
                {
                    while (_activeHandler.TryDequeueLine(out string line))
                    {
                        _receivedAnyResponse = true;
                        HandleSseLine(line);
                    }
                }

                long statusCode = _activeRequest != null ? _activeRequest.responseCode : 0;
                UnityWebRequest.Result result = _activeRequest != null
                    ? _activeRequest.result
                    : UnityWebRequest.Result.ConnectionError;
                string reqError = _activeRequest != null ? _activeRequest.error : "aborted";

                _isRequestActive = false;
                CleanupActiveTransport();

                if (_receivedDone)
                {
                    _activeCoroutine = null;
                    yield break;
                }

                // 404 会话过期：清空 session_id 自动重试一次
                if (statusCode == 404 && !sessionRetried && !string.IsNullOrEmpty(_sessionId))
                {
                    sessionRetried = true;
                    _sessionId = string.Empty;
                    Debug.LogWarning("[ChatStreamClient] 会话已过期（404），清空 session_id 重试。");
                    continue;
                }

                // 若在流式中间断线且已收到首句，做指数退避重连
                if (_receivedFirstSentence && reconnectCount < maxReconnectAttempts)
                {
                    float delay = BackoffDelays[Mathf.Min(reconnectCount, BackoffDelays.Length - 1)];
                    reconnectCount++;
                    OnStatusNotice?.Invoke($"连接中断，{delay:0} 秒后重连（{reconnectCount}/{maxReconnectAttempts}）...");
                    yield return WaitUnscaled(delay, generation);
                    if (generation != _requestGeneration) yield break;
                    continue;
                }

                Debug.LogWarning($"[ChatStreamClient] SSE 失败（status={statusCode}, result={result}, err={reqError}），降级 /api/v1/chat");
                break;
            }

            if (generation == _requestGeneration)
            {
                yield return ExecuteFallbackChatCoroutine(generation, question, userType);
            }
            _activeCoroutine = null;
        }

        private IEnumerator ExecuteFallbackChatCoroutine(int generation, string question, string userType)
        {
            string chatUrl = $"{baseUrl.TrimEnd('/')}/api/v1/chat";
            string bodyJson = BuildRequestJson(question, userType);
            byte[] bodyBytes = Encoding.UTF8.GetBytes(bodyJson);

            using (UnityWebRequest req = new UnityWebRequest(chatUrl, UnityWebRequest.kHttpVerbPOST))
            {
                req.uploadHandler = new UploadHandlerRaw(bodyBytes);
                req.downloadHandler = new DownloadHandlerBuffer();
                req.timeout = Mathf.CeilToInt(connectTimeoutSeconds + firstSentenceTimeoutSeconds);
                req.SetRequestHeader("Content-Type", "application/json; charset=utf-8");

                yield return req.SendWebRequest();
                if (generation != _requestGeneration) yield break;

                if (req.result == UnityWebRequest.Result.Success)
                {
                    ChatResponseDto resp = JsonUtility.FromJson<ChatResponseDto>(req.downloadHandler.text);
                    if (resp != null && !string.IsNullOrEmpty(resp.answer))
                    {
                        if (!string.IsNullOrEmpty(resp.session_id)) _sessionId = resp.session_id;
                        if (!string.IsNullOrEmpty(resp.trace_id)) _lastTraceId = resp.trace_id;

                        OnMeta?.Invoke(_sessionId, _lastTraceId, resp.intent);
                        OnSentence?.Invoke(resp.answer, 0);
                        OnDone?.Invoke(resp.elapsed_ms, resp.sources ?? Array.Empty<SourceItem>());
                        yield break;
                    }
                }
                else if (req.responseCode == 404 && !string.IsNullOrEmpty(_sessionId))
                {
                    _sessionId = string.Empty;
                }
            }

            // 二次失败：返回本地兜底话术，保证演示不断档
            EmitLocalFallback();
        }

        private void EmitLocalFallback()
        {
            Debug.LogWarning("[ChatStreamClient] 主备请求均失败，启用本地兜底话术。");
            OnSentence?.Invoke(FallbackText, 0);
            OnDone?.Invoke(0, Array.Empty<SourceItem>());
        }

        private void CheckTimeouts()
        {
            float now = Time.unscaledTime;
            float elapsed = now - _requestStartTime;

            if (!_receivedAnyResponse && elapsed >= connectTimeoutSeconds)
            {
                Debug.LogWarning($"[ChatStreamClient] 连接超时（{connectTimeoutSeconds}s），触发降级。");
                TriggerTransportTimeout();
                return;
            }

            if (!_receivedFirstSentence && elapsed >= firstSentenceTimeoutSeconds)
            {
                Debug.LogWarning($"[ChatStreamClient] 首句超时（{firstSentenceTimeoutSeconds}s），触发降级。");
                TriggerTransportTimeout();
                return;
            }

            if (elapsed >= totalTimeoutSeconds)
            {
                Debug.LogWarning($"[ChatStreamClient] 整轮超时（{totalTimeoutSeconds}s）。");
                _receivedDone = true; // 防止整轮超时后再走降级重发
                _isRequestActive = false;
                _activeRequest?.Abort();
                OnError?.Invoke("LLM_TIMEOUT", "回答超时，请稍后再试。");
                return;
            }

            if (now - _lastPacketTime >= heartbeatTimeoutSeconds)
            {
                Debug.LogWarning($"[ChatStreamClient] {heartbeatTimeoutSeconds}s 无数据，判定断流。");
                TriggerTransportTimeout();
            }
        }

        private void TriggerTransportTimeout()
        {
            _isRequestActive = false;
            _activeRequest?.Abort();
        }

        private void HandleSseLine(string line)
        {
            if (string.IsNullOrEmpty(line))
            {
                _pendingEventType = string.Empty;
                return;
            }

            if (line.StartsWith("event:", StringComparison.Ordinal))
            {
                _pendingEventType = line.Substring(6).Trim();
                return;
            }

            if (!line.StartsWith("data:", StringComparison.Ordinal))
            {
                return;
            }

            string json = line.Substring(5).Trim();
            if (string.IsNullOrEmpty(json)) return;

            string eventType = _pendingEventType;
            if (string.IsNullOrEmpty(eventType))
            {
                TypeOnlyDto typeHint = JsonUtility.FromJson<TypeOnlyDto>(json);
                if (typeHint != null) eventType = typeHint.type;
            }

            switch (eventType)
            {
                case "meta":
                    MetaPayload meta = JsonUtility.FromJson<MetaPayload>(json);
                    if (meta != null)
                    {
                        if (!string.IsNullOrEmpty(meta.session_id)) _sessionId = meta.session_id;
                        if (!string.IsNullOrEmpty(meta.trace_id)) _lastTraceId = meta.trace_id;
                        OnMeta?.Invoke(_sessionId, _lastTraceId, meta.intent);
                    }
                    break;

                case "sentence":
                    SentencePayload sentence = JsonUtility.FromJson<SentencePayload>(json);
                    if (sentence != null && !string.IsNullOrEmpty(sentence.text))
                    {
                        _receivedFirstSentence = true;
                        if (sentence.index > _highestSentenceIndex)
                        {
                            _highestSentenceIndex = sentence.index;
                            OnSentence?.Invoke(sentence.text, sentence.index);
                        }
                    }
                    break;

                case "done":
                    DonePayload done = JsonUtility.FromJson<DonePayload>(json);
                    _receivedDone = true;
                    _isRequestActive = false;
                    OnDone?.Invoke(done != null ? done.total_ms : 0, done?.sources ?? Array.Empty<SourceItem>());
                    break;

                case "error":
                    ErrorPayload err = JsonUtility.FromJson<ErrorPayload>(json);
                    _receivedDone = true;
                    _isRequestActive = false;
                    string code = err != null && !string.IsNullOrEmpty(err.code) ? err.code : "INTERNAL_ERROR";
                    string msg = err != null && !string.IsNullOrEmpty(err.message)
                        ? err.message
                        : "服务暂时开小差了，请稍后再试。";
                    OnError?.Invoke(code, msg);
                    break;

                case "ping":
                    // 已在 Update 中刷新 _lastPacketTime，此处无需额外处理
                    break;
            }
        }

        private string BuildRequestJson(string question, string userType)
        {
            if (string.IsNullOrEmpty(_sessionId))
            {
                return JsonUtility.ToJson(new ChatRequestNoSessionDto
                {
                    question = question,
                    user_type = userType
                });
            }

            return JsonUtility.ToJson(new ChatRequestDto
            {
                session_id = _sessionId,
                question = question,
                user_type = userType
            });
        }

        private IEnumerator WaitUnscaled(float seconds, int generation)
        {
            float end = Time.unscaledTime + seconds;
            while (Time.unscaledTime < end && generation == _requestGeneration)
            {
                yield return null;
            }
        }

        /// <summary>
        /// 仅在非主线程执行 UTF-8 解码与按行切分，禁止调用任何 Unity API。
        /// </summary>
        private sealed class SseDownloadHandler : DownloadHandlerScript
        {
            private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
            private readonly StringBuilder _lineBuffer = new StringBuilder(1024);
            private readonly ConcurrentQueue<string> _lines = new ConcurrentQueue<string>();

            public SseDownloadHandler() : base(new byte[4096]) { }

            public bool TryDequeueLine(out string line) => _lines.TryDequeue(out line);

            protected override bool ReceiveData(byte[] data, int dataLength)
            {
                if (data == null || dataLength <= 0) return true;

                char[] chars = new char[Encoding.UTF8.GetMaxCharCount(dataLength)];
                int count = _decoder.GetChars(data, 0, dataLength, chars, 0);
                _lineBuffer.Append(chars, 0, count);

                FlushCompleteLines();
                return true;
            }

            protected override void CompleteContent()
            {
                if (_lineBuffer.Length > 0)
                {
                    string tail = _lineBuffer.ToString().TrimEnd('\r');
                    _lineBuffer.Clear();
                    if (!string.IsNullOrEmpty(tail))
                    {
                        _lines.Enqueue(tail);
                    }
                }
                _lines.Enqueue(string.Empty);
            }

            private void FlushCompleteLines()
            {
                string all = _lineBuffer.ToString();
                int lastNewline = all.LastIndexOf('\n');
                if (lastNewline < 0) return;

                string complete = all.Substring(0, lastNewline + 1);
                _lineBuffer.Clear();
                if (lastNewline + 1 < all.Length)
                {
                    _lineBuffer.Append(all, lastNewline + 1, all.Length - (lastNewline + 1));
                }

                int start = 0;
                for (int i = 0; i < complete.Length; i++)
                {
                    if (complete[i] == '\n')
                    {
                        int len = i - start;
                        string line = complete.Substring(start, len).TrimEnd('\r');
                        _lines.Enqueue(line);
                        start = i + 1;
                    }
                }
            }
        }

        [Serializable]
        private class ChatRequestNoSessionDto
        {
            public string question;
            public string user_type;
        }

        [Serializable]
        private class ChatRequestDto
        {
            public string session_id;
            public string question;
            public string user_type;
        }

        [Serializable]
        private class ChatResponseDto
        {
            public string session_id;
            public string answer;
            public string intent;
            public SourceItem[] sources;
            public string trace_id;
            public int elapsed_ms;
        }

        [Serializable]
        private class TypeOnlyDto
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
    }
}
