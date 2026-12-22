using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 腾讯云实时语音识别（WebSocket v2）接入实现。
    /// 通过 Unity Microphone 采集 16kHz/16bit/单声道 PCM 推流，支持 800ms 静音自动断句与手动 StopListening。
    /// </summary>
    public sealed class TencentAsrRecognizer : MonoBehaviour, ISpeechRecognizer
    {
        private enum MsgKind
        {
            Partial,
            Final,
            Error
        }

        private struct MainThreadMsg
        {
            public MsgKind Kind;
            public string Text;
            public string Code;
        }

        private struct OutboundFrame
        {
            public byte[] Data;
            public bool IsTextEnd;
        }

        [Serializable]
        private class LocalCredentials
        {
            public string appId;
            public string secretId;
            public string secretKey;
            public string engineModelType = "16k_zh";
        }

        [Serializable]
        private class AsrResponseDto
        {
            public int code;
            public string message;
            public int final;
            public AsrResultDto result;
        }

        [Serializable]
        private class AsrResultDto
        {
            public int slice_type;
            public int index;
            public string voice_text_str;
        }

        [Header("密钥与麦克风配置")]
        [SerializeField] private string localConfigFileName = "tencent_asr_local.json";
        [SerializeField] private string microphoneDeviceName = "";
        [SerializeField] private int sampleRate = 16000;
        [SerializeField] private int vadSilenceMs = 800;
        [SerializeField] private bool autoStopOnSentenceFinal = true;
        [SerializeField] private float stopGraceTimeoutSeconds = 3f;

        private const int FrameSamples = 640; // 40ms @ 16kHz
        private const int MicLoopSeconds = 30;

        public event Action<string> OnPartial;
        public event Action<string> OnFinal;
        public event Action<string, string> OnError;

        private readonly ConcurrentQueue<MainThreadMsg> _mainQueue = new ConcurrentQueue<MainThreadMsg>();
        private readonly ConcurrentQueue<OutboundFrame> _sendQueue = new ConcurrentQueue<OutboundFrame>();
        private readonly SortedDictionary<int, string> _committedSegments = new SortedDictionary<int, string>();
        private readonly List<short> _pcmAccumulator = new List<short>(2048);
        private readonly float[] _micReadBuffer = new float[2048];
        private readonly StringBuilder _textAssembly = new StringBuilder(256);
        private readonly object _textLock = new object();

        private SemaphoreSlim _sendSignal;
        private CancellationTokenSource _cts;

        private AudioClip _micClip;
        private string _activeMicDevice;
        private int _lastMicSamplePos;
        private bool _isListening;
        private bool _waitingFinalAfterStop;
        private float _stopRequestTime;
        private int _sessionGeneration;
        private string _currentUnsteadyText = string.Empty;

        private void Update()
        {
            if (_isListening)
            {
                PumpMicrophoneSamples();
            }

            DrainMainQueue();

            if (_waitingFinalAfterStop && Time.unscaledTime - _stopRequestTime >= stopGraceTimeoutSeconds)
            {
                _waitingFinalAfterStop = false;
                string fallbackFinal = ComposeCurrentText();
                CleanupSession();
                OnFinal?.Invoke(fallbackFinal);
            }
        }

        private void OnDestroy()
        {
            CleanupSession();
        }

        public void StartListening()
        {
            CleanupSession();

            if (!TryLoadCredentials(out LocalCredentials creds, out string err))
            {
                OnError?.Invoke("ASR_CONFIG_ERROR", err);
                return;
            }

            string[] devices = Microphone.devices;
            if (devices == null || devices.Length == 0)
            {
                OnError?.Invoke("NO_MICROPHONE", "未检测到可用麦克风，请检查系统录音设备。");
                return;
            }

            _activeMicDevice = !string.IsNullOrWhiteSpace(microphoneDeviceName) ? microphoneDeviceName : devices[0];
            _micClip = Microphone.Start(_activeMicDevice, true, MicLoopSeconds, sampleRate);
            if (_micClip == null)
            {
                OnError?.Invoke("MIC_START_FAILED", "启动麦克风失败，请检查录音权限。");
                return;
            }

            _lastMicSamplePos = 0;
            _pcmAccumulator.Clear();
            lock (_textLock)
            {
                _committedSegments.Clear();
                _currentUnsteadyText = string.Empty;
            }
            _waitingFinalAfterStop = false;
            _isListening = true;

            int generation = ++_sessionGeneration;
            CancellationTokenSource cts = new CancellationTokenSource();
            SemaphoreSlim signal = new SemaphoreSlim(0);
            _cts = cts;
            _sendSignal = signal;

            string wsUrl = BuildSignedWebSocketUrl(creds);
            Debug.Log($"[TencentAsr] 开始录音（{_activeMicDevice}），连接实时语音识别...");
            _ = RunSessionAsync(generation, wsUrl, signal, cts.Token);
        }

        public void StopListening()
        {
            if (!_isListening) return;

            PumpMicrophoneSamples();
            FlushRemainingPcmFrame();
            StopMicrophoneOnly();

            _waitingFinalAfterStop = true;
            _stopRequestTime = Time.unscaledTime;

            _sendQueue.Enqueue(new OutboundFrame
            {
                Data = Encoding.UTF8.GetBytes("{\"type\":\"end\"}"),
                IsTextEnd = true
            });
            _sendSignal?.Release();
        }

        private void PumpMicrophoneSamples()
        {
            if (_micClip == null || string.IsNullOrEmpty(_activeMicDevice)) return;

            int currentPos = Microphone.GetPosition(_activeMicDevice);
            if (currentPos < 0 || currentPos == _lastMicSamplePos) return;

            int totalSamples = _micClip.samples;
            int available = currentPos >= _lastMicSamplePos
                ? currentPos - _lastMicSamplePos
                : totalSamples - _lastMicSamplePos + currentPos;

            int offset = _lastMicSamplePos;
            while (available > 0)
            {
                int chunk = Mathf.Min(available, _micReadBuffer.Length);
                int contiguous = Mathf.Min(chunk, totalSamples - offset);

                _micClip.GetData(_micReadBuffer, offset);
                for (int i = 0; i < contiguous; i++)
                {
                    float s = Mathf.Clamp(_micReadBuffer[i], -1f, 1f);
                    _pcmAccumulator.Add((short)(s * 32767f));
                }

                offset = (offset + contiguous) % totalSamples;
                available -= contiguous;
            }

            _lastMicSamplePos = currentPos;

            while (_pcmAccumulator.Count >= FrameSamples)
            {
                EnqueuePcmSlice(FrameSamples);
            }
        }

        private void FlushRemainingPcmFrame()
        {
            if (_pcmAccumulator.Count > 0)
            {
                EnqueuePcmSlice(_pcmAccumulator.Count);
            }
        }

        private void EnqueuePcmSlice(int count)
        {
            byte[] bytes = new byte[count * 2];
            for (int i = 0; i < count; i++)
            {
                short sample = _pcmAccumulator[i];
                bytes[i * 2] = (byte)(sample & 0xFF);
                bytes[i * 2 + 1] = (byte)((sample >> 8) & 0xFF);
            }
            _pcmAccumulator.RemoveRange(0, count);

            _sendQueue.Enqueue(new OutboundFrame { Data = bytes, IsTextEnd = false });
            _sendSignal?.Release();
        }

        private void DrainMainQueue()
        {
            while (_mainQueue.TryDequeue(out MainThreadMsg msg))
            {
                switch (msg.Kind)
                {
                    case MsgKind.Partial:
                        if (_isListening || _waitingFinalAfterStop)
                        {
                            OnPartial?.Invoke(msg.Text);
                        }
                        break;

                    case MsgKind.Final:
                        if (_isListening || _waitingFinalAfterStop)
                        {
                            _waitingFinalAfterStop = false;
                            CleanupSession();
                            OnFinal?.Invoke(msg.Text);
                        }
                        break;

                    case MsgKind.Error:
                        if (_isListening || _waitingFinalAfterStop)
                        {
                            _waitingFinalAfterStop = false;
                            CleanupSession();
                            OnError?.Invoke(msg.Code, msg.Text);
                        }
                        break;
                }
            }
        }

        private async Task RunSessionAsync(int generation, string wsUrl, SemaphoreSlim signal, CancellationToken ct)
        {
            using (ClientWebSocket ws = new ClientWebSocket())
            using (signal)
            {
                try
                {
                    await ws.ConnectAsync(new Uri(wsUrl), ct).ConfigureAwait(false);
                    Task sendTask = SendLoopAsync(ws, signal, ct);
                    Task recvTask = ReceiveLoopAsync(generation, ws, ct);
                    await Task.WhenAll(sendTask, recvTask).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // 正常取消或打断
                }
                catch (Exception ex)
                {
                    if (generation == _sessionGeneration)
                    {
                        _mainQueue.Enqueue(new MainThreadMsg
                        {
                            Kind = MsgKind.Error,
                            Code = "ASR_WS_ERROR",
                            Text = $"语音识别连接异常：{ex.Message}"
                        });
                    }
                }
            }
        }

        private async Task SendLoopAsync(ClientWebSocket ws, SemaphoreSlim signal, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await signal.WaitAsync(ct).ConfigureAwait(false);

                while (_sendQueue.TryDequeue(out OutboundFrame frame))
                {
                    if (ws.State != WebSocketState.Open) return;

                    WebSocketMessageType msgType = frame.IsTextEnd
                        ? WebSocketMessageType.Text
                        : WebSocketMessageType.Binary;

                    await ws.SendAsync(new ArraySegment<byte>(frame.Data), msgType, true, ct).ConfigureAwait(false);
                    if (frame.IsTextEnd) return;
                }
            }
        }

        private async Task ReceiveLoopAsync(int generation, ClientWebSocket ws, CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            using (MemoryStream ms = new MemoryStream())
            {
                while (!ct.IsCancellationRequested &&
                       (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseSent))
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            if (ws.State == WebSocketState.CloseReceived)
                            {
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None).ConfigureAwait(false);
                            }
                            return;
                        }
                        ms.Write(buffer, 0, result.Count);
                    } while (!result.EndOfMessage);

                    if (generation != _sessionGeneration) return;

                    string json = Encoding.UTF8.GetString(ms.ToArray());
                    HandleServerJson(json);
                }
            }
        }

        // 仅在网络后台线程解析 JSON 并向主线程队列投递事件
        private void HandleServerJson(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return;

            AsrResponseDto resp = JsonUtility.FromJson<AsrResponseDto>(json);
            if (resp == null) return;

            if (resp.code != 0)
            {
                _mainQueue.Enqueue(new MainThreadMsg
                {
                    Kind = MsgKind.Error,
                    Code = $"ASR_{resp.code}",
                    Text = string.IsNullOrEmpty(resp.message) ? "语音识别失败，请重试。" : resp.message
                });
                return;
            }

            bool sentenceCommitted = false;
            string combined = string.Empty;
            if (resp.result != null)
            {
                string segText = resp.result.voice_text_str ?? string.Empty;
                lock (_textLock)
                {
                    if (resp.result.slice_type == 2)
                    {
                        if (!string.IsNullOrEmpty(segText))
                        {
                            _committedSegments[resp.result.index] = segText;
                            sentenceCommitted = true;
                        }
                        _currentUnsteadyText = string.Empty;
                    }
                    else
                    {
                        _currentUnsteadyText = segText;
                    }

                    combined = ComposeCurrentTextUnsafe();
                }

                if (!string.IsNullOrEmpty(combined))
                {
                    _mainQueue.Enqueue(new MainThreadMsg
                    {
                        Kind = MsgKind.Partial,
                        Text = combined
                    });
                }
            }

            if (resp.final == 1 || (autoStopOnSentenceFinal && sentenceCommitted))
            {
                string finalText = ComposeCurrentText();
                _mainQueue.Enqueue(new MainThreadMsg
                {
                    Kind = MsgKind.Final,
                    Text = finalText
                });
            }
        }

        private string ComposeCurrentText()
        {
            lock (_textLock)
            {
                return ComposeCurrentTextUnsafe();
            }
        }

        private string ComposeCurrentTextUnsafe()
        {
            _textAssembly.Clear();
            foreach (KeyValuePair<int, string> pair in _committedSegments)
            {
                _textAssembly.Append(pair.Value);
            }
            if (!string.IsNullOrEmpty(_currentUnsteadyText))
            {
                _textAssembly.Append(_currentUnsteadyText);
            }
            return _textAssembly.ToString().Trim();
        }

        private string BuildSignedWebSocketUrl(LocalCredentials creds)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expired = now + 86400;
            int nonce = UnityEngine.Random.Range(100000, 99999999);
            string voiceId = Guid.NewGuid().ToString("N");
            string engine = string.IsNullOrWhiteSpace(creds.engineModelType) ? "16k_zh" : creds.engineModelType.Trim();
            int vadMs = Mathf.Clamp(vadSilenceMs, 240, 2000);

            // 按参数名 ASCII 字典序升序拼接签名原文
            SortedDictionary<string, string> queryParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["engine_model_type"] = engine,
                ["expired"] = expired.ToString(),
                ["needvad"] = "1",
                ["nonce"] = nonce.ToString(),
                ["secretid"] = creds.secretId.Trim(),
                ["timestamp"] = now.ToString(),
                ["vad_silence_time"] = vadMs.ToString(),
                ["voice_format"] = "1",
                ["voice_id"] = voiceId
            };

            StringBuilder queryBuilder = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in queryParams)
            {
                if (queryBuilder.Length > 0) queryBuilder.Append('&');
                queryBuilder.Append(kv.Key).Append('=').Append(kv.Value);
            }

            string hostAndPath = $"asr.cloud.tencent.com/asr/v2/{creds.appId.Trim()}";
            string signSource = $"{hostAndPath}?{queryBuilder}";

            string signature;
            using (HMACSHA1 hmac = new HMACSHA1(Encoding.UTF8.GetBytes(creds.secretKey.Trim())))
            {
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(signSource));
                signature = Uri.EscapeDataString(Convert.ToBase64String(hash));
            }

            return $"wss://{signSource}&signature={signature}";
        }

        private bool TryLoadCredentials(out LocalCredentials creds, out string error)
        {
            creds = null;
            string[] candidates =
            {
                Path.Combine(Application.streamingAssetsPath, localConfigFileName),
                Path.Combine(Application.dataPath, "..", localConfigFileName)
            };

            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    creds = JsonUtility.FromJson<LocalCredentials>(File.ReadAllText(path, Encoding.UTF8));
                    if (IsValidCredentials(creds))
                    {
                        error = null;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    error = $"读取 {path} 失败：{ex.Message}";
                    return false;
                }
            }

            string envAppId = Environment.GetEnvironmentVariable("TENCENT_ASR_APP_ID");
            string envSecretId = Environment.GetEnvironmentVariable("TENCENT_ASR_SECRET_ID");
            string envSecretKey = Environment.GetEnvironmentVariable("TENCENT_ASR_SECRET_KEY");
            if (!string.IsNullOrEmpty(envAppId) && !string.IsNullOrEmpty(envSecretId) && !string.IsNullOrEmpty(envSecretKey))
            {
                creds = new LocalCredentials
                {
                    appId = envAppId,
                    secretId = envSecretId,
                    secretKey = envSecretKey
                };
                error = null;
                return true;
            }

            error = $"未找到有效的腾讯云密钥文件 {localConfigFileName}，请检查 StreamingAssets 下配置。";
            return false;
        }

        private static bool IsValidCredentials(LocalCredentials creds)
        {
            return creds != null
                && !string.IsNullOrWhiteSpace(creds.appId)
                && !string.IsNullOrWhiteSpace(creds.secretId)
                && !string.IsNullOrWhiteSpace(creds.secretKey)
                && !creds.appId.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);
        }

        private void StopMicrophoneOnly()
        {
            _isListening = false;
            if (!string.IsNullOrEmpty(_activeMicDevice) && Microphone.IsRecording(_activeMicDevice))
            {
                Microphone.End(_activeMicDevice);
            }
            _micClip = null;
        }

        private void CleanupSession()
        {
            _sessionGeneration++;
            _waitingFinalAfterStop = false;
            StopMicrophoneOnly();

            if (_cts != null)
            {
                try { _cts.Cancel(); } catch { }
                _cts.Dispose();
                _cts = null;
            }

            _sendSignal = null;

            while (_sendQueue.TryDequeue(out _)) { }
            while (_mainQueue.TryDequeue(out _)) { }
            _pcmAccumulator.Clear();
        }
    }
}
