using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CampusGuide.Interaction.Contracts;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 腾讯云实时语音识别（WebSocket v2）实现，通过本地私有配置文件读取密钥。
    /// 支持 Unity Microphone 采集 16k/16bit/单声道 PCM、800ms 服务端静音断句自动提交及手动 StopListening。
    /// </summary>
    public sealed class TencentAsrRecognizer : MonoBehaviour, ISpeechRecognizer
    {
        [Serializable]
        private class LocalCredentials
        {
            public string appId;
            public string secretId;
            public string secretKey;
            public string engineModelType = "16k_zh";
        }

        [Header("录音与识别参数")]
        [SerializeField] private string localConfigFileName = "tencent_asr_local.json";
        [SerializeField] private string microphoneDeviceName = "";
        [SerializeField] private int sampleRate = 16000;
        [SerializeField] private int vadSilenceMs = 800;
        [SerializeField] private bool autoStopOnSentenceFinal = true;

        public event Action<string> OnPartial;
        public event Action<string, string> OnError;
        public event Action<string> OnFinal;

        public bool IsRecording => _isListening;
        public string SelectedMicrophone => _activeMicDevice;

        private readonly ConcurrentQueue<Action> _mainThreadActions = new ConcurrentQueue<Action>();
        private readonly Dictionary<int, string> _committedSegments = new Dictionary<int, string>();

        private AudioClip _micClip;
        private string _activeMicDevice;
        private int _lastSamplePos;
        private bool _isListening;
        private bool _endRequested;
        private int _sessionGeneration;

        private struct OutboundFrame
        {
            public byte[] Data;
            public bool IsEndText;
        }

        private ClientWebSocket _ws;
        private CancellationTokenSource _cts;
        private readonly ConcurrentQueue<OutboundFrame> _sendQueue = new ConcurrentQueue<OutboundFrame>();
        private readonly AutoResetEvent _sendSignal = new AutoResetEvent(false);

        private float[] _readSampleBuffer = new float[2048];
        private readonly List<short> _pcmAccumulator = new List<short>(1024);
        private static readonly System.Random NonceRandom = new System.Random();

        private string _latestUnsteadyText = string.Empty;

        public static string[] GetAvailableMicrophones() => Microphone.devices;

        public void SetMicrophoneDevice(string deviceName)
        {
            microphoneDeviceName = deviceName ?? string.Empty;
        }

        public void StartListening()
        {
            StopInternal(sendEndFrame: false, emitFinal: false);

            if (!TryLoadCredentials(out LocalCredentials creds, out string loadErr))
            {
                OnError?.Invoke("ASR_CONFIG_ERROR", loadErr);
                return;
            }

            string[] devices = Microphone.devices;
            if (devices == null || devices.Length == 0)
            {
                OnError?.Invoke("NO_MICROPHONE", "未检测到可用麦克风设备，请先插好麦克风或切回模拟语音模式。");
                return;
            }

            _activeMicDevice = !string.IsNullOrEmpty(microphoneDeviceName) ? microphoneDeviceName : devices[0];
            _committedSegments.Clear();
            _latestUnsteadyText = string.Empty;
            _pcmAccumulator.Clear();
            while (_sendQueue.TryDequeue(out _)) { }
            while (_mainThreadActions.TryDequeue(out _)) { }

            _lastSamplePos = 0;
            _endRequested = false;

            _micClip = Microphone.Start(_activeMicDevice, true, 30, sampleRate);
            if (_micClip == null)
            {
                OnError?.Invoke("MIC_START_FAILED", "麦克风启动失败，请检查系统麦克风权限。");
                return;
            }

            _isListening = true;
            int gen = ++_sessionGeneration;
            _cts = new CancellationTokenSource();
            string wsUrl = BuildSignedWebSocketUrl(creds);

            Debug.Log($"[TencentASR] 开始录音（设备：{_activeMicDevice}），连接实时识别...");
            _ = RunWebSocketLoopAsync(gen, wsUrl, _cts.Token);
        }

        public void StopListening()
        {
            if (!_isListening) return;
            _endRequested = true;
            StopMicrophoneOnly();
            FlushRemainingPcm();
            EnqueueEndMessage();
        }

        private void Update()
        {
            while (_mainThreadActions.TryDequeue(out Action act))
            {
                act?.Invoke();
            }

            if (!_isListening || _endRequested || _micClip == null) return;

            CaptureMicrophoneFrames();
        }

        private void OnDestroy()
        {
            StopInternal(sendEndFrame: false, emitFinal: false);
            _sendSignal.Dispose();
        }

        private void CaptureMicrophoneFrames()
        {
            int currentPos = Microphone.GetPosition(_activeMicDevice);
            if (currentPos < 0 || currentPos == _lastSamplePos) return;

            int samplesAvailable = currentPos >= _lastSamplePos
                ? currentPos - _lastSamplePos
                : (_micClip.samples - _lastSamplePos) + currentPos;

            if (samplesAvailable <= 0) return;

            if (samplesAvailable > _readSampleBuffer.Length)
            {
                _readSampleBuffer = new float[samplesAvailable];
            }

            if (currentPos > _lastSamplePos)
            {
                _micClip.GetData(_readSampleBuffer, _lastSamplePos);
            }
            else
            {
                int tailCount = _micClip.samples - _lastSamplePos;
                float[] tail = new float[tailCount];
                _micClip.GetData(tail, _lastSamplePos);
                Array.Copy(tail, 0, _readSampleBuffer, 0, tailCount);

                if (currentPos > 0)
                {
                    float[] head = new float[currentPos];
                    _micClip.GetData(head, 0);
                    Array.Copy(head, 0, _readSampleBuffer, tailCount, currentPos);
                }
            }

            _lastSamplePos = currentPos;

            int channels = _micClip.channels;
            for (int i = 0; i < samplesAvailable; i += channels)
            {
                float s = Mathf.Clamp(_readSampleBuffer[i], -1f, 1f);
                _pcmAccumulator.Add((short)(s * short.MaxValue));
            }

            // 腾讯云推荐每 40ms（16k * 0.04 = 640 采样 = 1280 字节）发一帧
            const int chunkSamples = 640;
            while (_pcmAccumulator.Count >= chunkSamples)
            {
                byte[] bytes = new byte[chunkSamples * 2];
                for (int i = 0; i < chunkSamples; i++)
                {
                    short val = _pcmAccumulator[i];
                    bytes[i * 2] = (byte)(val & 0xFF);
                    bytes[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
                }
                _pcmAccumulator.RemoveRange(0, chunkSamples);
                _sendQueue.Enqueue(new OutboundFrame { Data = bytes, IsEndText = false });
                _sendSignal.Set();
            }
        }

        private void FlushRemainingPcm()
        {
            if (_pcmAccumulator.Count == 0) return;
            byte[] bytes = new byte[_pcmAccumulator.Count * 2];
            for (int i = 0; i < _pcmAccumulator.Count; i++)
            {
                short val = _pcmAccumulator[i];
                bytes[i * 2] = (byte)(val & 0xFF);
                bytes[i * 2 + 1] = (byte)((val >> 8) & 0xFF);
            }
            _pcmAccumulator.Clear();
            _sendQueue.Enqueue(new OutboundFrame { Data = bytes, IsEndText = false });
            _sendSignal.Set();
        }

        private void EnqueueEndMessage()
        {
            byte[] endBytes = Encoding.UTF8.GetBytes("{\"type\":\"end\"}");
            _sendQueue.Enqueue(new OutboundFrame { Data = endBytes, IsEndText = true });
            _sendSignal.Set();
        }

        private async Task RunWebSocketLoopAsync(int gen, string url, CancellationToken ct)
        {
            ClientWebSocket ws = new ClientWebSocket();
            _ws = ws;

            try
            {
                await ws.ConnectAsync(new Uri(url), ct).ConfigureAwait(false);

                Task sendTask = Task.Run(() => SendLoopAsync(ws, ct), ct);
                Task recvTask = Task.Run(() => ReceiveLoopAsync(gen, ws, ct), ct);

                await Task.WhenAll(sendTask, recvTask).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // 正常取消
            }
            catch (Exception ex)
            {
                if (gen == _sessionGeneration)
                {
                    Debug.LogError("[TencentASR] WebSocket 异常：" + ex.Message);
                    _mainThreadActions.Enqueue(() =>
                    {
                        if (gen != _sessionGeneration) return;
                        StopInternal(sendEndFrame: false, emitFinal: false);
                        OnError?.Invoke("ASR_WS_ERROR", "语音识别连接失败，请检查网络或 AppID/密钥配置。");
                    });
                }
            }
            finally
            {
                ws.Dispose();
                if (_ws == ws) _ws = null;
            }
        }

        private async Task SendLoopAsync(ClientWebSocket ws, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                bool sentAny = false;
                while (_sendQueue.TryDequeue(out OutboundFrame frame))
                {
                    sentAny = true;
                    if (frame.IsEndText)
                    {
                        await ws.SendAsync(new ArraySegment<byte>(frame.Data), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
                        return;
                    }

                    await ws.SendAsync(new ArraySegment<byte>(frame.Data), WebSocketMessageType.Binary, true, ct).ConfigureAwait(false);
                }

                if (!sentAny)
                {
                    await Task.Run(() => _sendSignal.WaitOne(40), ct).ConfigureAwait(false);
                }
            }
        }

        private async Task ReceiveLoopAsync(int gen, ClientWebSocket ws, CancellationToken ct)
        {
            byte[] buffer = new byte[8192];
            var msgBuilder = new StringBuilder();

            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                WebSocketReceiveResult result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct).ConfigureAwait(false);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    break;
                }

                msgBuilder.Append(Encoding.UTF8.GetString(buffer, 0, result.Count));
                if (!result.EndOfMessage) continue;

                string json = msgBuilder.ToString();
                msgBuilder.Length = 0;

                _mainThreadActions.Enqueue(() => HandleServerJson(gen, json));
            }
        }

        private void HandleServerJson(int gen, string json)
        {
            if (gen != _sessionGeneration || string.IsNullOrWhiteSpace(json)) return;

            AsrResponse resp = JsonUtility.FromJson<AsrResponse>(json);
            if (resp == null) return;

            if (resp.code != 0)
            {
                Debug.LogWarning($"[TencentASR] 错误 code={resp.code}, message={resp.message}");
                StopInternal(sendEndFrame: false, emitFinal: false);
                OnError?.Invoke($"ASR_{resp.code}", $"语音识别出错（{resp.code}）：{resp.message}");
                return;
            }

            if (resp.result != null)
            {
                string segText = resp.result.voice_text_str ?? string.Empty;
                if (resp.result.slice_type == 2)
                {
                    _committedSegments[resp.result.index] = segText;
                    _latestUnsteadyText = string.Empty;
                    string combined = BuildAccumulatedText();
                    if (!string.IsNullOrEmpty(combined))
                    {
                        OnPartial?.Invoke(combined);
                    }

                    if (autoStopOnSentenceFinal && !string.IsNullOrWhiteSpace(combined) && !_endRequested)
                    {
                        StopListening();
                        return;
                    }
                }
                else
                {
                    _latestUnsteadyText = segText;
                    string combined = BuildAccumulatedText();
                    if (!string.IsNullOrEmpty(combined))
                    {
                        OnPartial?.Invoke(combined);
                    }
                }
            }

            if (resp.@final == 1)
            {
                string finalText = BuildAccumulatedText();
                StopInternal(sendEndFrame: false, emitFinal: false);
                Debug.Log($"[TencentASR] 最终识别结果：{finalText}");
                OnFinal?.Invoke(finalText);
            }
        }

        private string BuildAccumulatedText()
        {
            var sb = new StringBuilder();
            var keys = new List<int>(_committedSegments.Keys);
            keys.Sort();
            for (int i = 0; i < keys.Count; i++)
            {
                sb.Append(_committedSegments[keys[i]]);
            }
            if (!string.IsNullOrEmpty(_latestUnsteadyText))
            {
                sb.Append(_latestUnsteadyText);
            }
            return sb.ToString().Trim();
        }

        private void StopMicrophoneOnly()
        {
            if (!string.IsNullOrEmpty(_activeMicDevice) && Microphone.IsRecording(_activeMicDevice))
            {
                Microphone.End(_activeMicDevice);
            }
            _micClip = null;
        }

        private void StopInternal(bool sendEndFrame, bool emitFinal)
        {
            _isListening = false;
            _endRequested = false;
            _sessionGeneration++;

            StopMicrophoneOnly();

            if (_cts != null)
            {
                try { _cts.Cancel(); } catch (Exception) { }
                _cts.Dispose();
                _cts = null;
            }
        }

        private bool TryLoadCredentials(out LocalCredentials creds, out string error)
        {
            creds = null;
            string path = Path.Combine(Application.streamingAssetsPath, localConfigFileName);
            if (!File.Exists(path))
            {
                error = $"未找到本地密钥配置文件：{path}";
                return false;
            }

            try
            {
                string raw = File.ReadAllText(path, Encoding.UTF8);
                creds = JsonUtility.FromJson<LocalCredentials>(raw);
            }
            catch (Exception ex)
            {
                error = $"读取密钥文件失败：{ex.Message}";
                return false;
            }

            if (creds == null ||
                string.IsNullOrWhiteSpace(creds.appId) ||
                string.IsNullOrWhiteSpace(creds.secretId) ||
                string.IsNullOrWhiteSpace(creds.secretKey))
            {
                error = "tencent_asr_local.json 中的 appId / secretId / secretKey 不能为空。";
                return false;
            }

            error = null;
            return true;
        }

        private string BuildSignedWebSocketUrl(LocalCredentials creds)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long expired = now + 3600;
            int nonce = NonceRandom.Next(10000, 99999999);
            string voiceId = Guid.NewGuid().ToString("N");
            string engine = string.IsNullOrWhiteSpace(creds.engineModelType) ? "16k_zh" : creds.engineModelType.Trim();
            int clampedVad = Mathf.Clamp(vadSilenceMs, 500, 2000);

            // 参数必须严格按 key ASCII 字典序排列
            var sortedParams = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["engine_model_type"] = engine,
                ["expired"] = expired.ToString(),
                ["needvad"] = "1",
                ["nonce"] = nonce.ToString(),
                ["secretid"] = creds.secretId.Trim(),
                ["timestamp"] = now.ToString(),
                ["vad_silence_time"] = clampedVad.ToString(),
                ["voice_format"] = "1", // 1 = PCM
                ["voice_id"] = voiceId
            };

            var querySb = new StringBuilder();
            foreach (KeyValuePair<string, string> kv in sortedParams)
            {
                if (querySb.Length > 0) querySb.Append('&');
                querySb.Append(kv.Key).Append('=').Append(kv.Value);
            }

            string hostAndPath = $"asr.cloud.tencent.com/asr/v2/{creds.appId.Trim()}";
            string signSource = $"{hostAndPath}?{querySb}";

            string signatureBase64;
            using (var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(creds.secretKey.Trim())))
            {
                byte[] hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(signSource));
                signatureBase64 = Convert.ToBase64String(hash);
            }

            string encodedSig = Uri.EscapeDataString(signatureBase64);
            return $"wss://{signSource}&signature={encodedSig}";
        }

        [Serializable]
        private class AsrResponse
        {
            public int code;
            public string message;
            public string voice_id;
            public int final;
            public AsrResult result;
        }

        [Serializable]
        private class AsrResult
        {
            public int slice_type;
            public int index;
            public int start_time;
            public int end_time;
            public string voice_text_str;
        }
    }
}
