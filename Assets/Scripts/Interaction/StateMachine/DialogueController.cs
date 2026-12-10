using System;
using System.Collections;
using System.Collections.Generic;
using CampusGuide.Core;
using CampusGuide.Interaction.Contracts;
using UnityEngine;

namespace CampusGuide.Interaction.StateMachine
{
    /// <summary>
    /// 交互层主状态机（Idle / Listening / Recognizing / Thinking / Speaking / Error）。
    /// 仅通过 IChatStreamClient、ISpeechRecognizer、ISpeechSynthesizer 与 DialogueBus 通信，不直接依赖具体实现类。
    /// </summary>
    public sealed class DialogueController : MonoBehaviour
    {
        private static readonly string FallbackText =
            "网络有点慢，我先简单说明：具体信息可以咨询学院办公室。";

        [Header("状态机超时设置（秒）")]
        [SerializeField] private float recognizingTimeoutSeconds = 5f;
        [SerializeField] private float errorRecoverSeconds = 2f;

        [Header("默认访客身份")]
        [SerializeField] private string defaultUserType = "visitor";

        private DialogueBus _bus;
        private IChatStreamClient _chatClient;
        private ISpeechRecognizer _recognizer;
        private ISpeechSynthesizer _synthesizer;

        private readonly Queue<SentenceEvent> _ttsQueue = new Queue<SentenceEvent>();
        private Coroutine _ttsWorkerCoroutine;
        private Coroutine _recognizingTimerCoroutine;
        private Coroutine _errorRecoverCoroutine;

        private int _turnVersion;
        private bool _streamFinished;
        private int _receivedSentenceCount;
        private int _pendingPlaybackCount;
        private bool _avatarReady = true;
        private bool _isSynthesizing;

        public DialogueState CurrentState => _bus != null ? _bus.CurrentState : DialogueState.Idle;
        public string CurrentUserType => defaultUserType;

        private void Awake()
        {
            _bus = DialogueBus.EnsureInstance();
            ResolveDependencies();
        }

        private void OnEnable()
        {
            BindEvents();
        }

        private void OnDisable()
        {
            UnbindEvents();
        }

        public void SetUserType(string userType)
        {
            defaultUserType = userType == "freshman" ? "freshman" : "visitor";
        }

        public void SetRecognizer(ISpeechRecognizer recognizer)
        {
            if (_recognizer == recognizer) return;
            if (_recognizer != null)
            {
                _recognizer.OnPartial -= HandleAsrPartial;
                _recognizer.OnFinal -= HandleAsrFinal;
                _recognizer.OnError -= HandleAsrError;
            }
            _recognizer = recognizer;
            if (_recognizer != null && isActiveAndEnabled)
            {
                _recognizer.OnPartial += HandleAsrPartial;
                _recognizer.OnFinal += HandleAsrFinal;
                _recognizer.OnError += HandleAsrError;
            }
        }

        public void SetSynthesizer(ISpeechSynthesizer synthesizer)
        {
            _synthesizer = synthesizer;
        }

        /// <summary>
        /// 供文本输入框直接发起一轮问答（跳过麦克风与 ASR，直接进入 Thinking）。
        /// </summary>
        public void SubmitTextQuestion(string question, string userType = null)
        {
            if (string.IsNullOrWhiteSpace(question))
            {
                EnterError("EMPTY_QUESTION", "提问内容不能为空，请重新输入。");
                return;
            }

            if (CurrentState == DialogueState.Speaking || CurrentState == DialogueState.Thinking)
            {
                InterruptCurrentTurn();
            }

            string effectiveUserType = string.IsNullOrEmpty(userType) ? defaultUserType : userType;
            StartThinkingTurn(question.Trim(), effectiveUserType);
        }

        /// <summary>
        /// 主动触发一次语音聆听（或响应 B 的 NotifyRequestStartListening）。
        /// </summary>
        public void RequestStartListening()
        {
            HandleRequestStartListening();
        }

        /// <summary>
        /// 主动停止语音聆听（或响应 B 的 NotifyRequestStopListening）。
        /// </summary>
        public void RequestStopListening()
        {
            HandleRequestStopListening();
        }

        /// <summary>
        /// 立即打断当前请求与播报（要求 <= 300ms 响应）。
        /// </summary>
        public void InterruptToIdle()
        {
            InterruptCurrentTurn();
            _bus.SetState(DialogueState.Idle);
        }

        private void ResolveDependencies()
        {
            MonoBehaviour[] allBehaviours = FindObjectsOfType<MonoBehaviour>(true);
            for (int i = 0; i < allBehaviours.Length; i++)
            {
                MonoBehaviour b = allBehaviours[i];
                if (!b.enabled) continue;
                if (_chatClient == null && b is IChatStreamClient chat) _chatClient = chat;
                if (_recognizer == null && b is ISpeechRecognizer rec) _recognizer = rec;
                if (_synthesizer == null && b is ISpeechSynthesizer syn) _synthesizer = syn;
            }
            for (int i = 0; i < allBehaviours.Length; i++)
            {
                MonoBehaviour b = allBehaviours[i];
                if (_chatClient == null && b is IChatStreamClient chat) _chatClient = chat;
                if (_recognizer == null && b is ISpeechRecognizer rec) _recognizer = rec;
                if (_synthesizer == null && b is ISpeechSynthesizer syn) _synthesizer = syn;
            }
        }

        private void BindEvents()
        {
            if (_bus != null)
            {
                _bus.OnRequestStartListening += HandleRequestStartListening;
                _bus.OnRequestStopListening += HandleRequestStopListening;
                _bus.OnPlaybackFinished += HandlePlaybackFinished;
                _bus.OnAvatarReady += HandleAvatarReady;
            }

            if (_chatClient != null)
            {
                _chatClient.OnMeta += HandleChatMeta;
                _chatClient.OnSentence += HandleChatSentence;
                _chatClient.OnDone += HandleChatDone;
                _chatClient.OnError += HandleChatError;
            }

            if (_recognizer != null)
            {
                _recognizer.OnPartial += HandleAsrPartial;
                _recognizer.OnFinal += HandleAsrFinal;
                _recognizer.OnError += HandleAsrError;
            }
        }

        private void UnbindEvents()
        {
            if (_bus != null)
            {
                _bus.OnRequestStartListening -= HandleRequestStartListening;
                _bus.OnRequestStopListening -= HandleRequestStopListening;
                _bus.OnPlaybackFinished -= HandlePlaybackFinished;
                _bus.OnAvatarReady -= HandleAvatarReady;
            }

            if (_chatClient != null)
            {
                _chatClient.OnMeta -= HandleChatMeta;
                _chatClient.OnSentence -= HandleChatSentence;
                _chatClient.OnDone -= HandleChatDone;
                _chatClient.OnError -= HandleChatError;
            }

            if (_recognizer != null)
            {
                _recognizer.OnPartial -= HandleAsrPartial;
                _recognizer.OnFinal -= HandleAsrFinal;
                _recognizer.OnError -= HandleAsrError;
            }
        }

        // ---------- 表现层 B 请求处理 ----------

        private void HandleAvatarReady()
        {
            _avatarReady = true;
            Debug.Log("[DialogueController] 表现层虚拟人已就绪。");
        }

        private void HandleRequestStartListening()
        {
            if (!_avatarReady)
            {
                Debug.LogWarning("[DialogueController] 虚拟人尚未就绪，仍允许本地测试进入聆听。");
            }

            // Speaking 或 Thinking 状态下收到开始聆听，立即打断（<= 300ms）
            if (CurrentState == DialogueState.Speaking ||
                CurrentState == DialogueState.Thinking ||
                CurrentState == DialogueState.Recognizing ||
                CurrentState == DialogueState.Error)
            {
                InterruptCurrentTurn();
            }

            if (_recognizer == null)
            {
                EnterError("NO_ASR", "语音识别模块未配置。");
                return;
            }

            StopErrorRecoveryTimer();
            _bus.SetState(DialogueState.Listening);
            _bus.RaiseListeningStarted();
            _recognizer.StartListening();
        }

        private void HandleRequestStopListening()
        {
            if (CurrentState != DialogueState.Listening) return;

            _bus.SetState(DialogueState.Recognizing);
            _bus.RaiseListeningStopped();
            _recognizer?.StopListening();

            RestartRecognizingTimeout();
        }

        // ---------- 语音识别 ASR 回调 ----------

        private void HandleAsrPartial(string text)
        {
            if (CurrentState != DialogueState.Listening && CurrentState != DialogueState.Recognizing) return;
            _bus.RaiseAsrPartial(text);
        }

        private void HandleAsrFinal(string text)
        {
            if (CurrentState != DialogueState.Listening && CurrentState != DialogueState.Recognizing) return;

            StopRecognizingTimeout();

            if (CurrentState == DialogueState.Listening)
            {
                _bus.RaiseListeningStopped();
            }

            if (string.IsNullOrWhiteSpace(text))
            {
                _bus.RaiseDialogueError("ASR_EMPTY", "没听清，请再说一遍");
                _bus.SetState(DialogueState.Idle);
                return;
            }

            string cleanText = text.Trim();
            _bus.RaiseAsrFinal(cleanText);
            StartThinkingTurn(cleanText, defaultUserType);
        }

        private void HandleAsrError(string code, string message)
        {
            if (CurrentState != DialogueState.Listening && CurrentState != DialogueState.Recognizing) return;

            StopRecognizingTimeout();
            if (CurrentState == DialogueState.Listening)
            {
                _bus.RaiseListeningStopped();
            }
            EnterError(string.IsNullOrEmpty(code) ? "ASR_ERROR" : code,
                string.IsNullOrEmpty(message) ? "没听清，请再说一遍" : message);
        }

        // ---------- 网络对话流处理 ----------

        private void StartThinkingTurn(string question, string userType)
        {
            StopErrorRecoveryTimer();
            StopRecognizingTimeout();
            ClearSpeechPipeline();

            _turnVersion++;
            _streamFinished = false;
            _receivedSentenceCount = 0;
            _pendingPlaybackCount = 0;

            _bus.SetState(DialogueState.Thinking);
            _bus.RaiseThinkingStarted();

            if (_chatClient == null)
            {
                EnterError("NO_CHAT_CLIENT", "网络通信模块未挂载。");
                return;
            }

            _chatClient.SendQuestion(question, userType);
        }

        private void HandleChatMeta(ChatMetaInfo meta)
        {
            // meta 到达后保持 Thinking，等待首句 sentence 到达切 Speaking
        }

        private void HandleChatSentence(SentenceEvent sentence)
        {
            if (CurrentState != DialogueState.Thinking && CurrentState != DialogueState.Speaking) return;

            if (CurrentState == DialogueState.Thinking)
            {
                _bus.SetState(DialogueState.Speaking);
            }

            _receivedSentenceCount++;
            _bus.RaiseAnswerSentence(sentence);
            EnqueueForSynthesis(sentence);
        }

        private void HandleChatDone(ChatDoneInfo done)
        {
            if (CurrentState != DialogueState.Thinking && CurrentState != DialogueState.Speaking) return;

            _streamFinished = true;
            TryCompleteAnswerIfFinished();
        }

        private void HandleChatError(string code, string userMessage)
        {
            if (CurrentState != DialogueState.Thinking && CurrentState != DialogueState.Speaking) return;

            Debug.LogWarning($"[DialogueController] 对话请求异常：code={code}, msg={userMessage}");

            // 若整轮还没发出过任何句子，使用本地兜底话术继续走完播报，保证演示不断档
            if (_receivedSentenceCount == 0)
            {
                SentenceEvent fallback = new SentenceEvent
                {
                    Text = FallbackText,
                    Index = 0,
                    IsLast = true
                };
                _streamFinished = true;
                _receivedSentenceCount = 1;
                _bus.SetState(DialogueState.Speaking);
                _bus.RaiseAnswerSentence(fallback);
                EnqueueForSynthesis(fallback);
                return;
            }

            EnterError(code, userMessage);
        }

        // ---------- TTS 合成与播放队列 ----------

        private void EnqueueForSynthesis(SentenceEvent sentence)
        {
            _ttsQueue.Enqueue(sentence);
            _pendingPlaybackCount++;

            if (_ttsWorkerCoroutine == null)
            {
                _ttsWorkerCoroutine = StartCoroutine(ProcessSynthesisQueueCoroutine(_turnVersion));
            }
        }

        private IEnumerator ProcessSynthesisQueueCoroutine(int activeTurnVersion)
        {
            while (_ttsQueue.Count > 0)
            {
                if (activeTurnVersion != _turnVersion)
                {
                    _ttsWorkerCoroutine = null;
                    yield break;
                }

                SentenceEvent sentence = _ttsQueue.Dequeue();

                if (_synthesizer == null)
                {
                    // 无合成器时仅展示字幕，不阻塞结束
                    _pendingPlaybackCount = Mathf.Max(0, _pendingPlaybackCount - 1);
                    continue;
                }

                _isSynthesizing = true;
                bool done = false;
                bool failed = false;
                SpeechClip generated = default;

                yield return _synthesizer.Synthesize(
                    sentence.Text,
                    clip =>
                    {
                        generated = clip;
                        generated.SentenceIndex = sentence.Index;
                        done = true;
                    },
                    err =>
                    {
                        Debug.LogWarning($"[DialogueController] 第 {sentence.Index} 句 TTS 失败，降级为仅显示字幕：{err}");
                        failed = true;
                        done = true;
                    }
                );

                _isSynthesizing = false;

                if (activeTurnVersion != _turnVersion)
                {
                    _ttsWorkerCoroutine = null;
                    yield break;
                }

                if (done && !failed)
                {
                    _bus.RaiseSpeechClipReady(generated);
                }
                else
                {
                    // TTS 失败时：只显示字幕，不播音频，并扣减等待播放计数避免状态机卡死
                    _pendingPlaybackCount = Mathf.Max(0, _pendingPlaybackCount - 1);
                }
            }

            _ttsWorkerCoroutine = null;
            TryCompleteAnswerIfFinished();
        }

        private void HandlePlaybackFinished(int sentenceIndex)
        {
            if (CurrentState != DialogueState.Speaking) return;

            _pendingPlaybackCount = Mathf.Max(0, _pendingPlaybackCount - 1);
            TryCompleteAnswerIfFinished();
        }

        private void TryCompleteAnswerIfFinished()
        {
            if (CurrentState != DialogueState.Speaking && CurrentState != DialogueState.Thinking) return;

            if (_streamFinished && !_isSynthesizing && _ttsQueue.Count == 0 && _pendingPlaybackCount <= 0)
            {
                _bus.SetState(DialogueState.Idle);
                _bus.RaiseAnswerCompleted();
            }
        }

        // ---------- 打断与错误恢复 ----------

        private void InterruptCurrentTurn()
        {
            _turnVersion++;
            StopRecognizingTimeout();
            StopErrorRecoveryTimer();

            if (CurrentState == DialogueState.Listening)
            {
                _recognizer?.StopListening();
                _bus.RaiseListeningStopped();
            }

            _chatClient?.AbortCurrentRequest();
            ClearSpeechPipeline();

            _streamFinished = false;
            _receivedSentenceCount = 0;
            _pendingPlaybackCount = 0;
        }

        private void ClearSpeechPipeline()
        {
            _ttsQueue.Clear();
            _isSynthesizing = false;
            if (_ttsWorkerCoroutine != null)
            {
                StopCoroutine(_ttsWorkerCoroutine);
                _ttsWorkerCoroutine = null;
            }
        }

        private void EnterError(string code, string userMessage)
        {
            _turnVersion++;
            StopRecognizingTimeout();
            ClearSpeechPipeline();
            _chatClient?.AbortCurrentRequest();

            _bus.SetState(DialogueState.Error);
            _bus.RaiseDialogueError(code, userMessage);

            StopErrorRecoveryTimer();
            _errorRecoverCoroutine = StartCoroutine(RecoverFromErrorCoroutine());
        }

        private IEnumerator RecoverFromErrorCoroutine()
        {
            yield return new WaitForSeconds(errorRecoverSeconds);
            _errorRecoverCoroutine = null;
            if (CurrentState == DialogueState.Error)
            {
                _bus.SetState(DialogueState.Idle);
            }
        }

        private void RestartRecognizingTimeout()
        {
            StopRecognizingTimeout();
            _recognizingTimerCoroutine = StartCoroutine(RecognizingTimeoutCoroutine());
        }

        private void StopRecognizingTimeout()
        {
            if (_recognizingTimerCoroutine != null)
            {
                StopCoroutine(_recognizingTimerCoroutine);
                _recognizingTimerCoroutine = null;
            }
        }

        private IEnumerator RecognizingTimeoutCoroutine()
        {
            yield return new WaitForSeconds(recognizingTimeoutSeconds);
            _recognizingTimerCoroutine = null;
            if (CurrentState == DialogueState.Recognizing)
            {
                _bus.RaiseDialogueError("ASR_TIMEOUT", "没听清，请再说一遍");
                _bus.SetState(DialogueState.Idle);
            }
        }

        private void StopErrorRecoveryTimer()
        {
            if (_errorRecoverCoroutine != null)
            {
                StopCoroutine(_errorRecoverCoroutine);
                _errorRecoverCoroutine = null;
            }
        }
    }
}
