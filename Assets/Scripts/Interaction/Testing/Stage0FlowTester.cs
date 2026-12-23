using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using CampusGuide.Core;
using CampusGuide.Interaction.Network;
using CampusGuide.Interaction.Speech;
using CampusGuide.Interaction.StateMachine;
using UnityEngine;
using UnityEngine.Profiling;
using Debug = UnityEngine.Debug;

namespace CampusGuide.Interaction.Testing
{
    /// <summary>
    /// 阶段 0~2 全链路自测面板：模拟表现层 B 订阅 DialogueBus、放音、预览 20ms 口型振幅、
    /// 测量首句与打断延迟，并支持多轮自动稳定性压测。
    /// </summary>
    public sealed class Stage0FlowTester : MonoBehaviour
    {
        private static readonly string[] AutoTestQuestions =
        {
            "图书馆几点关门？",
            "新生报到需要带什么？",
            "今天天气怎么样"
        };

        [SerializeField] private DialogueStateMachine stateMachine;
        [SerializeField] private ChatStreamClient streamClient;
        [SerializeField] private string textQuestion = "新生报到需要带什么？";
        [SerializeField] private bool autoPlaySpeechAudio = true;

        private DialogueBus _bus;
        private AudioSource _audioSource;
        private readonly Queue<int> _sentSentenceIndices = new Queue<int>();
        private readonly Queue<int> _pendingClipIndices = new Queue<int>();
        private readonly Queue<SpeechClip> _audioQueue = new Queue<SpeechClip>();
        private readonly StringBuilder _logBuilder = new StringBuilder();
        private string _cachedLogText = string.Empty;
        private string _cachedHeaderText = string.Empty;
        private string _cachedAmpLabel = "口型振幅(20ms): 0.00";
        private Vector2 _scrollPos;

        private SpeechClip _activeClip;
        private bool _isPlayingClip;
        private int _playingSentenceIndex;
        private float _playStartTime;
        private float _playEndTime;
        private float _currentLipAmplitude;

        // 验收指标计时
        private readonly Stopwatch _thinkingWatch = new Stopwatch();
        private readonly Stopwatch _interruptWatch = new Stopwatch();
        private bool _awaitingFirstSentenceLatency;
        private bool _awaitingInterruptLatency;
        private double _lastFirstSentenceMs;
        private double _lastInterruptMs;

        // 长稳自动压测
        private bool _autoSoakRunning;
        private float _idleSinceTime;
        private int _autoRoundCount;
        private float _cachedMemoryMb;
        private float _cachedMonoMb;
        private int _cachedClipCount;
        private float _nextMemorySampleTime;

        private void Awake()
        {
            _bus = DialogueBus.EnsureInstance();
            if (stateMachine == null) stateMachine = GetComponent<DialogueStateMachine>();
            if (streamClient == null) streamClient = GetComponent<ChatStreamClient>();
            _audioSource = GetComponent<AudioSource>();
            if (_audioSource == null && autoPlaySpeechAudio)
            {
                _audioSource = gameObject.AddComponent<AudioSource>();
                _audioSource.playOnAwake = false;
            }
            _idleSinceTime = Time.unscaledTime;
        }

        private void OnEnable()
        {
            _bus = DialogueBus.EnsureInstance();
            _bus.OnStateChanged += HandleStateChanged;
            _bus.OnListeningStarted += HandleListeningStarted;
            _bus.OnListeningStopped += HandleListeningStopped;
            _bus.OnAsrPartial += HandleAsrPartial;
            _bus.OnAsrFinal += HandleAsrFinal;
            _bus.OnThinkingStarted += HandleThinkingStarted;
            _bus.OnAnswerSentence += HandleAnswerSentence;
            _bus.OnSpeechClipReady += HandleSpeechClipReady;
            _bus.OnAnswerCompleted += HandleAnswerCompleted;
            _bus.OnDialogueError += HandleDialogueError;

            if (streamClient != null)
            {
                streamClient.OnStatusNotice += HandleNetworkNotice;
            }
        }

        private void OnDisable()
        {
            StopLocalPlayback();
            if (_bus != null)
            {
                _bus.OnStateChanged -= HandleStateChanged;
                _bus.OnListeningStarted -= HandleListeningStarted;
                _bus.OnListeningStopped -= HandleListeningStopped;
                _bus.OnAsrPartial -= HandleAsrPartial;
                _bus.OnAsrFinal -= HandleAsrFinal;
                _bus.OnThinkingStarted -= HandleThinkingStarted;
                _bus.OnAnswerSentence -= HandleAnswerSentence;
                _bus.OnSpeechClipReady -= HandleSpeechClipReady;
                _bus.OnAnswerCompleted -= HandleAnswerCompleted;
                _bus.OnDialogueError -= HandleDialogueError;
            }
            if (streamClient != null)
            {
                streamClient.OnStatusNotice -= HandleNetworkNotice;
            }
        }

        private void Update()
        {
            if (Time.unscaledTime >= _nextMemorySampleTime)
            {
                _nextMemorySampleTime = Time.unscaledTime + 1f;
                _cachedMemoryMb = Profiler.GetTotalAllocatedMemoryLong() / (1024f * 1024f);
                _cachedMonoMb = Profiler.GetMonoUsedSizeLong() / (1024f * 1024f);
                _cachedClipCount = Resources.FindObjectsOfTypeAll<AudioClip>().Length;
                DialogueState s = _bus != null ? _bus.CurrentState : DialogueState.Idle;
                _cachedHeaderText = $"交互层 C 验收自测面板 | 状态: {s} | 首句: {_lastFirstSentenceMs:F0}ms | 打断: {_lastInterruptMs:F2}ms | 总分配: {_cachedMemoryMb:F1}MB | 托管: {_cachedMonoMb:F1}MB | AudioClip数: {_cachedClipCount}";
            }

            UpdateAudioPlayback();
            UpdateAutoSoakTest();
        }

        private void UpdateAudioPlayback()
        {
            if (!autoPlaySpeechAudio) return;

            if (_isPlayingClip)
            {
                UpdateLipPreview();

                bool finished = _audioSource != null && _activeClip.Audio != null
                    ? (!_audioSource.isPlaying && Time.unscaledTime >= _playStartTime + 0.1f)
                    : Time.unscaledTime >= _playEndTime;

                if (finished || Time.unscaledTime >= _playEndTime + 0.5f)
                {
                    _isPlayingClip = false;
                    _currentLipAmplitude = 0f;
                    ReleaseActiveClipAudio();
                    _bus.NotifyPlaybackFinished(_playingSentenceIndex);
                }
            }

            if (!_isPlayingClip && _audioQueue.Count > 0 && _pendingClipIndices.Count > 0)
            {
                _activeClip = _audioQueue.Dequeue();
                _playingSentenceIndex = _pendingClipIndices.Dequeue();
                _isPlayingClip = true;
                _playStartTime = Time.unscaledTime;
                _playEndTime = _playStartTime + Mathf.Max(0.2f, _activeClip.Duration);

                if (_activeClip.Audio != null && _audioSource != null)
                {
                    _audioSource.clip = _activeClip.Audio;
                    _audioSource.Play();
                }
            }
        }

        private void UpdateLipPreview()
        {
            float[] amps = _activeClip.Amplitude;
            if (amps == null || amps.Length == 0)
            {
                _currentLipAmplitude = 0f;
                return;
            }

            float playTime = (_audioSource != null && _activeClip.Audio != null && _audioSource.isPlaying)
                ? _audioSource.time
                : (Time.unscaledTime - _playStartTime);

            int frame = Mathf.Clamp(
                Mathf.FloorToInt(playTime / AudioEnvelopeHelper.FrameIntervalSeconds),
                0,
                amps.Length - 1
            );
            _currentLipAmplitude = amps[frame];
            _cachedAmpLabel = $"口型振幅(20ms): {_currentLipAmplitude:F2}";
        }

        private void UpdateAutoSoakTest()
        {
            if (!_autoSoakRunning || stateMachine == null || _bus == null) return;

            if (_bus.CurrentState == DialogueState.Idle && Time.unscaledTime - _idleSinceTime >= 1.5f)
            {
                string q = AutoTestQuestions[_autoRoundCount % AutoTestQuestions.Length];
                _autoRoundCount++;
                if (_autoRoundCount % 10 == 1)
                {
                    if (_autoRoundCount > 1)
                    {
                        System.GC.Collect();
                    }
                    _cachedMemoryMb = Profiler.GetTotalAllocatedMemoryLong() / (1024f * 1024f);
                    _cachedMonoMb = Profiler.GetMonoUsedSizeLong() / (1024f * 1024f);
                    _cachedClipCount = Resources.FindObjectsOfTypeAll<AudioClip>().Length;
                    AppendLog($"[压测] 第 {_autoRoundCount} 轮 | 总分配={_cachedMemoryMb:F1}MB, 托管={_cachedMonoMb:F1}MB, AudioClip数={_cachedClipCount}");
                }
                stateMachine.SubmitTextQuestion(q);
            }
        }

        private void HandleStateChanged(DialogueState state)
        {
            if (state == DialogueState.Idle)
            {
                _idleSinceTime = Time.unscaledTime;
            }
            AppendLog($"[状态] -> {state}");
        }

        private void HandleListeningStarted()
        {
            StopLocalPlayback();
            if (_awaitingInterruptLatency)
            {
                _awaitingInterruptLatency = false;
                _interruptWatch.Stop();
                _lastInterruptMs = _interruptWatch.Elapsed.TotalMilliseconds;
                AppendLog($"[指标] 打断响应耗时: {_lastInterruptMs:F2} ms（要求 <= 300ms）");
            }
            AppendLog("[B收到] OnListeningStarted");
        }

        private void HandleListeningStopped() => AppendLog("[B收到] OnListeningStopped");
        private void HandleAsrPartial(string text) => AppendLog($"[B收到] OnAsrPartial: {text}");
        private void HandleAsrFinal(string text) => AppendLog($"[B收到] OnAsrFinal: {text}");

        private void HandleThinkingStarted()
        {
            StopLocalPlayback();
            _awaitingFirstSentenceLatency = true;
            _thinkingWatch.Restart();
            AppendLog("[B收到] OnThinkingStarted");
        }

        private void HandleAnswerSentence(SentenceEvent evt)
        {
            if (_awaitingFirstSentenceLatency)
            {
                _awaitingFirstSentenceLatency = false;
                _thinkingWatch.Stop();
                _lastFirstSentenceMs = _thinkingWatch.Elapsed.TotalMilliseconds;
                AppendLog($"[指标] 首句到达耗时: {_lastFirstSentenceMs:F1} ms");
            }

            _sentSentenceIndices.Enqueue(evt.Index);
            AppendLog($"[B收到] OnAnswerSentence #{evt.Index}: {evt.Text}");
        }

        private void HandleSpeechClipReady(SpeechClip clip)
        {
            int idx = _sentSentenceIndices.Count > 0 ? _sentSentenceIndices.Dequeue() : 0;
            int ampCount = clip.Amplitude != null ? clip.Amplitude.Length : 0;
            _pendingClipIndices.Enqueue(idx);
            if (autoPlaySpeechAudio)
            {
                _audioQueue.Enqueue(clip);
            }
            AppendLog($"[B收到] OnSpeechClipReady #{idx} (hasAudio={clip.Audio != null}, duration={clip.Duration:F2}s, ampFrames={ampCount})");
        }

        private void HandleAnswerCompleted()
        {
            StopLocalPlayback();
            AppendLog("[B收到] OnAnswerCompleted");
        }

        private void HandleDialogueError(string code, string msg)
        {
            StopLocalPlayback();
            AppendLog($"[B收到] OnDialogueError ({code}): {msg}");
        }

        private void HandleNetworkNotice(string notice)
        {
            AppendLog($"[网络] {notice}");
        }

        private void ReleaseActiveClipAudio()
        {
            if (_audioSource != null)
            {
                if (_audioSource.isPlaying) _audioSource.Stop();
                if (_audioSource.clip == _activeClip.Audio) _audioSource.clip = null;
            }
            if (_activeClip.Audio != null)
            {
                Destroy(_activeClip.Audio);
                _activeClip.Audio = null;
            }
        }

        private void StopLocalPlayback()
        {
            _isPlayingClip = false;
            _currentLipAmplitude = 0f;
            _sentSentenceIndices.Clear();
            ReleaseActiveClipAudio();
            while (_audioQueue.Count > 0)
            {
                SpeechClip queued = _audioQueue.Dequeue();
                if (queued.Audio != null)
                {
                    Destroy(queued.Audio);
                }
            }
            _pendingClipIndices.Clear();
            if (_audioSource != null && _audioSource.isPlaying)
            {
                _audioSource.Stop();
            }
        }

        private void AppendLog(string line)
        {
            if (!_autoSoakRunning)
            {
                Debug.Log($"[Stage0FlowTester] {line}");
            }
            if (_logBuilder.Length > 12000)
            {
                _logBuilder.Remove(0, 6000);
            }
            _logBuilder.AppendLine(line);
            _cachedLogText = _logBuilder.ToString();
            _scrollPos.y = float.MaxValue;
        }

        private void OnGUI()
        {
            GUILayout.BeginArea(new Rect(20, 20, 760, 540), GUI.skin.box);
            GUILayout.Label(_cachedHeaderText);

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("1. 点麦克风(或打断)"))
            {
                DialogueState current = _bus != null ? _bus.CurrentState : DialogueState.Idle;
                if (current == DialogueState.Speaking || current == DialogueState.Thinking)
                {
                    _awaitingInterruptLatency = true;
                    _interruptWatch.Restart();
                }
                _bus.NotifyRequestStartListening();
            }
            if (GUILayout.Button("2. 结束说话"))
            {
                _bus.NotifyRequestStopListening();
            }
            if (GUILayout.Button("3. 模拟播完当前句"))
            {
                int idx = _pendingClipIndices.Count > 0 ? _pendingClipIndices.Dequeue() : 0;
                _bus.NotifyPlaybackFinished(idx);
            }
            if (GUILayout.Button(_autoSoakRunning ? $"停止压测(已跑{_autoRoundCount}轮)" : "开始自动压测"))
            {
                _autoSoakRunning = !_autoSoakRunning;
                _idleSinceTime = Time.unscaledTime;
                AppendLog(_autoSoakRunning ? "[压测] 已启动自动多轮稳定性测试" : $"[压测] 已停止，共完成 {_autoRoundCount} 轮");
            }
            if (GUILayout.Button("手动GC", GUILayout.Width(70)))
            {
                System.GC.Collect();
                Resources.UnloadUnusedAssets();
            }
            if (GUILayout.Button("清空日志", GUILayout.Width(75)))
            {
                _logBuilder.Clear();
                _cachedLogText = string.Empty;
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            textQuestion = GUILayout.TextField(textQuestion);
            if (GUILayout.Button("直接文字提问", GUILayout.Width(110)))
            {
                stateMachine?.SubmitTextQuestion(textQuestion);
            }
            GUILayout.EndHorizontal();

            // 实时 20ms 口型包络预览条（验证 Amplitude[] 与音频同步）
            GUILayout.BeginHorizontal();
            GUILayout.Label(_cachedAmpLabel, GUILayout.Width(140));
            Rect barBg = GUILayoutUtility.GetRect(100, 18, GUILayout.ExpandWidth(true));
            GUI.Box(barBg, GUIContent.none);
            Rect barFill = new Rect(barBg.x + 2, barBg.y + 2, (barBg.width - 4) * Mathf.Clamp01(_currentLipAmplitude), barBg.height - 4);
            GUI.DrawTexture(barFill, Texture2D.whiteTexture);
            GUILayout.EndHorizontal();

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));
            GUILayout.TextArea(_cachedLogText, GUILayout.ExpandHeight(true));
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }
    }
}
