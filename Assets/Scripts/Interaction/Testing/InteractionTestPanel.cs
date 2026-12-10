using System.Collections.Generic;
using CampusGuide.Core;
using CampusGuide.Interaction.Network;
using CampusGuide.Interaction.Speech;
using CampusGuide.Interaction.StateMachine;
using UnityEngine;

namespace CampusGuide.Interaction.Testing
{
    /// <summary>
    /// 阶段 0 本地联调可视测试面板（支持模拟模式，也支持真麦克风腾讯云识别 + Edge TTS 真人发声）。
    /// </summary>
    public sealed class InteractionTestPanel : MonoBehaviour
    {
        private DialogueBus _bus;
        private ChatStreamClient _chatClient;
        private DialogueController _controller;
        private MockSpeechRecognizer _mockRecognizer;
        private TencentAsrRecognizer _tencentAsr;
        private MockSpeechSynthesizer _mockSynthesizer;
        private EdgeTtsSynthesizer _edgeTts;
        private MockAvatarReceiver _avatar;

        private string _serverUrl = "http://127.0.0.1:8000";
        private string _ttsServerUrl = "http://127.0.0.1:8001";
        private string _questionInput = "图书馆几点关门？";
        private string _userType = "visitor";
        private string _healthStatus = "尚未检查（请先运行 start.bat）";
        private string _lastAsrText = "";
        private bool _useRealMicAsr;
        private bool _useRealEdgeTts;

        private readonly List<string> _logs = new List<string>();
        private Vector2 _logScroll;
        private GUIStyle _headerStyle;
        private GUIStyle _boxStyle;

        private void Awake()
        {
            _bus = DialogueBus.EnsureInstance();
            _chatClient = FindObjectOfType<ChatStreamClient>();
            _controller = FindObjectOfType<DialogueController>();
            _mockRecognizer = FindObjectOfType<MockSpeechRecognizer>();
            _tencentAsr = FindObjectOfType<TencentAsrRecognizer>();
            _mockSynthesizer = FindObjectOfType<MockSpeechSynthesizer>();
            _edgeTts = FindObjectOfType<EdgeTtsSynthesizer>();
            _avatar = FindObjectOfType<MockAvatarReceiver>();
        }

        private void Start()
        {
            // 若场景挂载了腾讯云识别与 Edge TTS，默认切为真实可试模式（Edge 服务未开时会自动降级模拟音，不会卡死）
            if (_edgeTts != null && _controller != null)
            {
                _useRealEdgeTts = true;
                _controller.SetSynthesizer(_edgeTts);
            }
            if (_tencentAsr != null && _controller != null)
            {
                string[] mics = TencentAsrRecognizer.GetAvailableMicrophones();
                _useRealMicAsr = mics != null && mics.Length > 0;
                _controller.SetRecognizer(_useRealMicAsr ? (Contracts.ISpeechRecognizer)_tencentAsr : _mockRecognizer);
            }
        }

        private void OnEnable()
        {
            if (_bus == null) _bus = DialogueBus.EnsureInstance();
            _bus.OnStateChanged += OnStateChanged;
            _bus.OnListeningStarted += () => AppendLog("B收到 -> OnListeningStarted");
            _bus.OnListeningStopped += () => AppendLog("B收到 -> OnListeningStopped");
            _bus.OnAsrPartial += t =>
            {
                _lastAsrText = $"(识别中) {t}";
                AppendLog($"B收到 -> OnAsrPartial: {t}");
            };
            _bus.OnAsrFinal += t =>
            {
                _lastAsrText = t;
                AppendLog($"B收到 -> OnAsrFinal: {t}");
            };
            _bus.OnThinkingStarted += () => AppendLog("B收到 -> OnThinkingStarted");
            _bus.OnAnswerSentence += s => AppendLog($"B收到 -> OnAnswerSentence[{s.Index}]: {s.Text}");
            _bus.OnSpeechClipReady += c => AppendLog($"B收到 -> OnSpeechClipReady[{c.SentenceIndex}] 时长={c.Duration:F2}s 包络点数={c.Amplitude?.Length ?? 0}");
            _bus.OnAnswerCompleted += () => AppendLog("B收到 -> OnAnswerCompleted（本轮结束）");
            _bus.OnDialogueError += (code, msg) => AppendLog($"B收到 -> OnDialogueError [{code}] {msg}");
        }

        private void OnDisable()
        {
            if (_bus != null)
            {
                _bus.OnStateChanged -= OnStateChanged;
            }
        }

        private void OnStateChanged(DialogueState state)
        {
            AppendLog($"状态切换 -> {state}");
        }

        private void AppendLog(string message)
        {
            string entry = $"[{System.DateTime.Now:HH:mm:ss.fff}] {message}";
            _logs.Add(entry);
            if (_logs.Count > 80) _logs.RemoveAt(0);
            _logScroll.y = float.MaxValue;
        }

        private void EnsureStyles()
        {
            if (_headerStyle == null)
            {
                _headerStyle = new GUIStyle(GUI.skin.label)
                {
                    fontSize = 18,
                    fontStyle = FontStyle.Bold
                };
            }
            if (_boxStyle == null)
            {
                _boxStyle = new GUIStyle(GUI.skin.box)
                {
                    alignment = TextAnchor.UpperLeft,
                    wordWrap = true,
                    fontSize = 14
                };
            }
        }

        private void OnGUI()
        {
            EnsureStyles();

            float scale = Mathf.Clamp(Screen.height / 760f, 1f, 1.5f);
            GUI.matrix = Matrix4x4.Scale(new Vector3(scale, scale, 1f));
            float w = Screen.width / scale - 32f;
            float h = Screen.height / scale - 32f;

            GUILayout.BeginArea(new Rect(16, 16, w, h), GUI.skin.window);
            GUILayout.Label("交互层（C）阶段 0 联调测试控制台", _headerStyle);
            GUILayout.Space(6);

            // 1. 后端与配音地址区
            GUILayout.BeginHorizontal();
            GUILayout.Label("问答后端：", GUILayout.Width(72));
            _serverUrl = GUILayout.TextField(_serverUrl, GUILayout.Width(190));
            if (GUILayout.Button("1. 检查后端 (/health)", GUILayout.Width(145), GUILayout.Height(28)))
            {
                if (_chatClient != null)
                {
                    _chatClient.SetBaseUrl(_serverUrl);
                    _healthStatus = "检查中...";
                    _chatClient.CheckHealth((ok, info) =>
                    {
                        _healthStatus = ok ? $"连接正常 -> {info}" : $"连接失败 -> {info}";
                        AppendLog(_healthStatus);
                    });
                }
            }
            GUILayout.Label("TTS 服务：", GUILayout.Width(72));
            _ttsServerUrl = GUILayout.TextField(_ttsServerUrl, GUILayout.Width(170));
            if (GUILayout.Button("清空会话", GUILayout.Width(85), GUILayout.Height(28)))
            {
                _chatClient?.ResetSession();
                AppendLog("已清空 session_id，下次提问将开启新会话");
            }
            GUILayout.EndHorizontal();
            GUILayout.Label($"后端状态：{_healthStatus}");

            GUILayout.Space(6);

            // 2. 语音模式切换区
            GUILayout.BeginHorizontal();
            string asrModeLabel = _useRealMicAsr ? "ASR模式: 腾讯云真麦识别" : "ASR模式: 模拟语音";
            if (GUILayout.Button(asrModeLabel, GUILayout.Width(200), GUILayout.Height(26)))
            {
                _useRealMicAsr = !_useRealMicAsr;
                if (_controller != null)
                {
                    _controller.SetRecognizer(_useRealMicAsr && _tencentAsr != null
                        ? (Contracts.ISpeechRecognizer)_tencentAsr
                        : _mockRecognizer);
                }
                AppendLog(_useRealMicAsr ? "已切换为【腾讯云真麦实时识别】" : "已切换为【模拟语音识别】");
            }

            string ttsModeLabel = _useRealEdgeTts ? "TTS模式: Edge真人配音" : "TTS模式: 模拟提示音";
            if (GUILayout.Button(ttsModeLabel, GUILayout.Width(200), GUILayout.Height(26)))
            {
                _useRealEdgeTts = !_useRealEdgeTts;
                if (_controller != null)
                {
                    _controller.SetSynthesizer(_useRealEdgeTts && _edgeTts != null
                        ? (Contracts.ISpeechSynthesizer)_edgeTts
                        : _mockSynthesizer);
                }
                AppendLog(_useRealEdgeTts ? "已切换为【Edge TTS 真人配音】" : "已切换为【模拟提示音】");
            }

            string[] mics = TencentAsrRecognizer.GetAvailableMicrophones();
            string micInfo = mics != null && mics.Length > 0 ? $"当前麦克风: {mics[0]}" : "未检测到麦克风（自动回退模拟）";
            GUILayout.Label(micInfo);
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            // 3. 提问输入与模式区
            GUILayout.BeginHorizontal();
            GUILayout.Label("提问内容：", GUILayout.Width(72));
            _questionInput = GUILayout.TextField(_questionInput, GUILayout.ExpandWidth(true));
            if (GUILayout.Button($"身份: {_userType}", GUILayout.Width(120), GUILayout.Height(26)))
            {
                _userType = _userType == "visitor" ? "freshman" : "visitor";
                _controller?.SetUserType(_userType);
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(6);

            // 4. 核心交互按钮
            DialogueState state = _bus != null ? _bus.CurrentState : DialogueState.Idle;
            GUILayout.BeginHorizontal();
            if (GUILayout.Button("2. 发送文字提问 (直连后端 SSE)", GUILayout.Height(34)))
            {
                _chatClient?.SetBaseUrl(_serverUrl);
                _edgeTts?.SetServerUrl(_ttsServerUrl);
                _controller?.SubmitTextQuestion(_questionInput, _userType);
            }

            string speakBtnText = state == DialogueState.Listening
                ? "结束说话 (立即提交识别)"
                : (_useRealMicAsr ? "3. 按下开始对着麦克风说话" : "3. 模拟语音提问 (完整状态机)");

            if (GUILayout.Button(speakBtnText, GUILayout.Height(34)))
            {
                _chatClient?.SetBaseUrl(_serverUrl);
                _edgeTts?.SetServerUrl(_ttsServerUrl);
                if (state == DialogueState.Listening)
                {
                    _bus?.NotifyRequestStopListening();
                }
                else
                {
                    _mockRecognizer?.SetNextMockQuestion(_questionInput);
                    _bus?.NotifyRequestStartListening();
                }
            }

            if (GUILayout.Button("4. 播报中途打断 (测试 <=300ms)", GUILayout.Height(34)))
            {
                _chatClient?.SetBaseUrl(_serverUrl);
                _edgeTts?.SetServerUrl(_ttsServerUrl);
                _mockRecognizer?.SetNextMockQuestion("食堂在哪里？");
                _bus?.NotifyRequestStartListening();
            }

            if (GUILayout.Button("强制回 Idle", GUILayout.Width(100), GUILayout.Height(34)))
            {
                _controller?.InterruptToIdle();
            }
            GUILayout.EndHorizontal();

            GUILayout.Space(8);

            // 5. 实时状态与口型指示
            string session = _chatClient != null && !string.IsNullOrEmpty(_chatClient.CurrentSessionId)
                ? _chatClient.CurrentSessionId
                : "（首轮尚未分配）";
            string trace = _chatClient != null && !string.IsNullOrEmpty(_chatClient.LastTraceId)
                ? _chatClient.LastTraceId
                : "无";
            GUILayout.Label($"当前状态：{state}    |    session_id：{session}    |    trace_id：{trace}");
            if (!string.IsNullOrEmpty(_lastAsrText))
            {
                GUILayout.Label($"最近语音识别：{_lastAsrText}");
            }

            string sub = _avatar != null ? _avatar.LastSubtitle : "";
            GUILayout.Box($"当前表现层字幕：{sub}", _boxStyle, GUILayout.Height(52));

            float mouth = _avatar != null ? _avatar.CurrentMouthWeight : 0f;
            GUILayout.BeginHorizontal();
            GUILayout.Label($"模拟虚拟人口型开合度 ({mouth:F2})：", GUILayout.Width(210));
            Rect barRect = GUILayoutUtility.GetRect(220, 20);
            GUI.Box(barRect, "");
            GUI.color = new Color(0.2f, 0.75f, 1f, 1f);
            GUI.DrawTexture(new Rect(barRect.x + 2, barRect.y + 2, Mathf.Max(0f, (barRect.width - 4) * mouth), barRect.height - 4), Texture2D.whiteTexture);
            GUI.color = Color.white;
            GUILayout.EndHorizontal();

            GUILayout.Space(8);

            // 6. 事件总线日志
            GUILayout.Label("DialogueBus 事件联调日志：");
            _logScroll = GUILayout.BeginScrollView(_logScroll, GUI.skin.box, GUILayout.ExpandHeight(true));
            for (int i = 0; i < _logs.Count; i++)
            {
                GUILayout.Label(_logs[i]);
            }
            GUILayout.EndScrollView();

            GUILayout.EndArea();
        }
    }
}
