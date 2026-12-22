using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using CampusGuide.Core;
using CampusGuide.Interaction.Network;
using CampusGuide.Interaction.Speech;
using UnityEngine;

namespace CampusGuide.Interaction.StateMachine
{
    /// <summary>
    /// 交互层对话状态机控制器：协调 ASR、ChatStreamClient、TTS 与 DialogueBus。
    /// 支持 6 状态流转、全状态超时出口与 <= 300ms 播报打断。
    /// </summary>
    public sealed class DialogueStateMachine : MonoBehaviour
    {
        private enum AsrEventKind
        {
            Partial,
            Final,
            Error
        }

        private struct AsrQueuedEvent
        {
            public AsrEventKind Kind;
            public string Text;
            public string Code;
        }

        [Header("核心依赖（不填则自动从当前或全局获取）")]
        [SerializeField] private ChatStreamClient chatClient;
        [SerializeField] private MonoBehaviour recognizerBehaviour;
        [SerializeField] private MonoBehaviour synthesizerBehaviour;

        [Header("状态超时与规则配置（秒）")]
        [SerializeField] private bool requireAvatarReady = false;
        [SerializeField] private float listeningMaxSeconds = 15f;
        [SerializeField] private float recognizingTimeoutSeconds = 5f;
        [SerializeField] private float thinkingSafetyTimeoutSeconds = 22f;
        [SerializeField] private float playbackSafetyTimeoutSeconds = 15f;
        [SerializeField] private float errorRecoverySeconds = 2f;

        private DialogueBus _bus;
        private ISpeechRecognizer _recognizer;
        private ISpeechSynthesizer _synthesizer;

        private readonly ConcurrentQueue<AsrQueuedEvent> _asrQueue = new ConcurrentQueue<AsrQueuedEvent>();
        private readonly Queue<string> _ttsPendingSentences = new Queue<string>();

        private Coroutine _ttsWorkerCoroutine;
        private bool _avatarReady;
        private int _turnGeneration;
        private float _stateEnterTime;

        private bool _streamDoneReceived;
        private int _receivedSentenceCount;
        private int _finishedPlaybackCount;

        public DialogueState CurrentState => _bus != null ? _bus.CurrentState : DialogueState.Idle;

        private void Awake()
        {
            _bus = DialogueBus.EnsureInstance();
            _avatarReady = !requireAvatarReady;

            if (chatClient == null) chatClient = GetComponent<ChatStreamClient>();
            _recognizer = recognizerBehaviour as ISpeechRecognizer ?? GetComponent<ISpeechRecognizer>();
            _synthesizer = synthesizerBehaviour as ISpeechSynthesizer ?? GetComponent<ISpeechSynthesizer>();
        }

        private void OnEnable()
        {
            _bus = DialogueBus.EnsureInstance();
            _bus.OnRequestStartListening += HandleRequestStartListening;
            _bus.OnRequestStopListening += HandleRequestStopListening;
            _bus.OnPlaybackFinished += HandlePlaybackFinished;
            _bus.OnAvatarReady += HandleAvatarReady;

            if (chatClient != null)
            {
                chatClient.OnSentence += HandleStreamSentence;
                chatClient.OnDone += HandleStreamDone;
                chatClient.OnError += HandleStreamError;
            }

            if (_recognizer != null)
            {
                _recognizer.OnPartial += EnqueueAsrPartial;
                _recognizer.OnFinal += EnqueueAsrFinal;
                _recognizer.OnError += EnqueueAsrError;
            }
        }

        private void OnDisable()
        {
            if (_bus != null)
            {
                _bus.OnRequestStartListening -= HandleRequestStartListening;
                _bus.OnRequestStopListening -= HandleRequestStopListening;
                _bus.OnPlaybackFinished -= HandlePlaybackFinished;
                _bus.OnAvatarReady -= HandleAvatarReady;
            }

            if (chatClient != null)
            {
                chatClient.OnSentence -= HandleStreamSentence;
                chatClient.OnDone -= HandleStreamDone;
                chatClient.OnError -= HandleStreamError;
            }

            if (_recognizer != null)
            {
                _recognizer.OnPartial -= EnqueueAsrPartial;
                _recognizer.OnFinal -= EnqueueAsrFinal;
                _recognizer.OnError -= EnqueueAsrError;
            }
        }

        private void Update()
        {
            DrainAsrQueue();
            CheckStateTimeouts();
        }

        /// <summary>
        /// 直接提交文本问题（无语音输入或快捷测试时使用）。
        /// </summary>
        public void SubmitTextQuestion(string question)
        {
            if (string.IsNullOrWhiteSpace(question)) return;

            if (CurrentState == DialogueState.Speaking || CurrentState == DialogueState.Thinking)
            {
                CancelInFlightTurn();
            }
            BeginThinking(question.Trim());
        }

        // ---------- 后台线程安全的 ASR 回调入队 ----------

        private void EnqueueAsrPartial(string text)
        {
            _asrQueue.Enqueue(new AsrQueuedEvent { Kind = AsrEventKind.Partial, Text = text });
        }

        private void EnqueueAsrFinal(string text)
        {
            _asrQueue.Enqueue(new AsrQueuedEvent { Kind = AsrEventKind.Final, Text = text });
        }

        private void EnqueueAsrError(string code, string message)
        {
            _asrQueue.Enqueue(new AsrQueuedEvent { Kind = AsrEventKind.Error, Code = code, Text = message });
        }

        private void DrainAsrQueue()
        {
            while (_asrQueue.TryDequeue(out AsrQueuedEvent evt))
            {
                switch (evt.Kind)
                {
                    case AsrEventKind.Partial:
                        if (CurrentState == DialogueState.Listening)
                        {
                            _bus.RaiseAsrPartial(evt.Text);
                        }
                        break;

                    case AsrEventKind.Final:
                        if (CurrentState == DialogueState.Listening || CurrentState == DialogueState.Recognizing)
                        {
                            HandleFinalRecognizedText(evt.Text);
                        }
                        break;

                    case AsrEventKind.Error:
                        if (CurrentState == DialogueState.Listening || CurrentState == DialogueState.Recognizing)
                        {
                            EnterErrorState(
                                string.IsNullOrEmpty(evt.Code) ? "ASR_ERROR" : evt.Code,
                                string.IsNullOrEmpty(evt.Text) ? "没听清，请再说一遍。" : evt.Text
                            );
                        }
                        break;
                }
            }
        }

        // ---------- 表现层 B -> 交互层 C 请求处理 ----------

        private void HandleAvatarReady()
        {
            _avatarReady = true;
        }

        private void HandleRequestStartListening()
        {
            if (!_avatarReady)
            {
                Debug.LogWarning("[DialogueStateMachine] 虚拟人尚未就绪，忽略开始聆听请求。");
                return;
            }

            // Speaking / Thinking 状态下收到新聆听请求，立即打断（< 1ms，满足 <= 300ms 指标）
            if (CurrentState == DialogueState.Speaking || CurrentState == DialogueState.Thinking)
            {
                CancelInFlightTurn();
            }
            else if (CurrentState == DialogueState.Listening || CurrentState == DialogueState.Recognizing)
            {
                return;
            }

            StartListeningState();
        }

        private void HandleRequestStopListening()
        {
            if (CurrentState != DialogueState.Listening) return;

            _recognizer?.StopListening();
            _bus.RaiseListeningStopped();
            TransitionTo(DialogueState.Recognizing);
        }

        private void HandlePlaybackFinished(int sentenceIndex)
        {
            if (CurrentState != DialogueState.Speaking) return;

            _finishedPlaybackCount++;
            _stateEnterTime = Time.unscaledTime; // 刷新每句播报安全计时
            TryCompleteSpeakingTurn();
        }

        // ---------- 状态转换与链路驱动 ----------

        private void StartListeningState()
        {
            if (_recognizer == null)
            {
                EnterErrorState("ASR_UNAVAILABLE", "语音识别组件尚未就绪。");
                return;
            }

            _turnGeneration++;
            ClearAsrQueue();
            TransitionTo(DialogueState.Listening);
            _bus.RaiseListeningStarted();
            _recognizer.StartListening();
        }

        private void HandleFinalRecognizedText(string text)
        {
            if (CurrentState == DialogueState.Listening)
            {
                _bus.RaiseListeningStopped();
            }

            string cleaned = text != null ? text.Trim() : string.Empty;
            if (string.IsNullOrEmpty(cleaned))
            {
                EnterErrorState("ASR_EMPTY", "没听清，请再说一遍。");
                return;
            }

            _bus.RaiseAsrFinal(cleaned);
            BeginThinking(cleaned);
        }

        private void BeginThinking(string question)
        {
            if (chatClient == null)
            {
                EnterErrorState("NETWORK_UNAVAILABLE", "问答网络客户端未挂载。");
                return;
            }

            _turnGeneration++;
            _streamDoneReceived = false;
            _receivedSentenceCount = 0;
            _finishedPlaybackCount = 0;
            _ttsPendingSentences.Clear();
            StopTtsWorker();

            TransitionTo(DialogueState.Thinking);
            _bus.RaiseThinkingStarted();
            chatClient.SendQuestion(question);
        }

        private void HandleStreamSentence(string text, int index)
        {
            if (CurrentState != DialogueState.Thinking && CurrentState != DialogueState.Speaking)
            {
                return;
            }

            if (CurrentState == DialogueState.Thinking)
            {
                TransitionTo(DialogueState.Speaking);
            }

            _receivedSentenceCount++;
            _stateEnterTime = Time.unscaledTime;

            SentenceEvent evt = new SentenceEvent
            {
                Text = text,
                Index = index,
                IsLast = false
            };
            _bus.RaiseAnswerSentence(evt);

            EnqueueSentenceForTts(text);
        }

        private void HandleStreamDone(int totalMs, SourceItem[] sources)
        {
            if (CurrentState != DialogueState.Thinking && CurrentState != DialogueState.Speaking)
            {
                return;
            }

            _streamDoneReceived = true;
            if (_receivedSentenceCount == 0)
            {
                _bus.RaiseAnswerCompleted();
                TransitionTo(DialogueState.Idle);
                return;
            }

            TryCompleteSpeakingTurn();
        }

        private void HandleStreamError(string code, string userMessage)
        {
            if (CurrentState != DialogueState.Thinking && CurrentState != DialogueState.Speaking)
            {
                return;
            }

            EnterErrorState(code, userMessage);
        }

        private void EnqueueSentenceForTts(string text)
        {
            if (_synthesizer == null) return;

            _ttsPendingSentences.Enqueue(text);
            if (_ttsWorkerCoroutine == null)
            {
                _ttsWorkerCoroutine = StartCoroutine(RunTtsQueueCoroutine(_turnGeneration));
            }
        }

        private IEnumerator RunTtsQueueCoroutine(int generation)
        {
            while (_ttsPendingSentences.Count > 0 && generation == _turnGeneration)
            {
                string sentence = _ttsPendingSentences.Dequeue();
                bool done = false;
                SpeechClip generatedClip = default;
                string synthError = null;

                yield return _synthesizer.Synthesize(
                    sentence,
                    clip =>
                    {
                        generatedClip = clip;
                        done = true;
                    },
                    err =>
                    {
                        synthError = err;
                        done = true;
                    }
                );

                if (!done || generation != _turnGeneration) yield break;

                if (string.IsNullOrEmpty(synthError))
                {
                    _bus.RaiseSpeechClipReady(generatedClip);
                }
                else
                {
                    // TTS 失败仅显示字幕，短暂展示后推进播报计数避免卡在 Speaking
                    Debug.LogWarning($"[DialogueStateMachine] TTS 合成失败（仅显示字幕）: {synthError}");
                    yield return new WaitForSecondsRealtime(1.5f);
                    if (generation != _turnGeneration) yield break;
                    _finishedPlaybackCount++;
                    TryCompleteSpeakingTurn();
                }
            }

            _ttsWorkerCoroutine = null;
        }

        private void TryCompleteSpeakingTurn()
        {
            if (CurrentState != DialogueState.Speaking) return;
            if (_streamDoneReceived && _finishedPlaybackCount >= _receivedSentenceCount)
            {
                _bus.RaiseAnswerCompleted();
                TransitionTo(DialogueState.Idle);
            }
        }

        private void CancelInFlightTurn()
        {
            _turnGeneration++;
            _ttsPendingSentences.Clear();
            StopTtsWorker();
            chatClient?.AbortCurrentRequest();
            _recognizer?.StopListening();
            _bus.RaiseAnswerCompleted();
        }

        private void EnterErrorState(string code, string userMessage)
        {
            _turnGeneration++;
            _ttsPendingSentences.Clear();
            StopTtsWorker();
            chatClient?.AbortCurrentRequest();
            _recognizer?.StopListening();

            TransitionTo(DialogueState.Error);
            _bus.RaiseDialogueError(code, userMessage);
        }

        private void CheckStateTimeouts()
        {
            float elapsed = Time.unscaledTime - _stateEnterTime;

            switch (CurrentState)
            {
                case DialogueState.Listening:
                    if (elapsed >= listeningMaxSeconds)
                    {
                        HandleRequestStopListening();
                    }
                    break;

                case DialogueState.Recognizing:
                    if (elapsed >= recognizingTimeoutSeconds)
                    {
                        _recognizer?.StopListening();
                        EnterErrorState("ASR_TIMEOUT", "没听清，请再说一遍。");
                    }
                    break;

                case DialogueState.Thinking:
                    if (elapsed >= thinkingSafetyTimeoutSeconds)
                    {
                        EnterErrorState("THINKING_TIMEOUT", "网络有点慢，请稍后再试。");
                    }
                    break;

                case DialogueState.Speaking:
                    if (_streamDoneReceived && elapsed >= playbackSafetyTimeoutSeconds)
                    {
                        Debug.LogWarning("[DialogueStateMachine] 等待播报完成超时，自动回到待机。");
                        _bus.RaiseAnswerCompleted();
                        TransitionTo(DialogueState.Idle);
                    }
                    break;

                case DialogueState.Error:
                    if (elapsed >= errorRecoverySeconds)
                    {
                        TransitionTo(DialogueState.Idle);
                    }
                    break;
            }
        }

        private void StopTtsWorker()
        {
            if (_ttsWorkerCoroutine != null)
            {
                StopCoroutine(_ttsWorkerCoroutine);
                _ttsWorkerCoroutine = null;
            }
        }

        private void ClearAsrQueue()
        {
            while (_asrQueue.TryDequeue(out _)) { }
        }

        private void TransitionTo(DialogueState nextState)
        {
            _stateEnterTime = Time.unscaledTime;
            _bus.SetState(nextState);
        }
    }
}
