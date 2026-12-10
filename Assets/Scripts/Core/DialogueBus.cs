using System;
using UnityEngine;

namespace CampusGuide.Core
{
    /// <summary>
    /// 交互层（C）与表现层（B）之间的唯一事件总线。
    /// C 通过 RaiseXxx 广播 9 个事件；B 通过 NotifyXxx 触发 4 个回调给 C。
    /// </summary>
    [DisallowMultipleComponent]
    public sealed class DialogueBus : MonoBehaviour
    {
        public static DialogueBus Instance { get; private set; }

        public DialogueState CurrentState { get; private set; } = DialogueState.Idle;

        // ---------- 交互层 C -> 表现层 B（9 个事件） ----------
        public event Action OnListeningStarted;
        public event Action OnListeningStopped;
        public event Action<string> OnAsrPartial;
        public event Action<string> OnAsrFinal;
        public event Action OnThinkingStarted;
        public event Action<SentenceEvent> OnAnswerSentence;
        public event Action<SpeechClip> OnSpeechClipReady;
        public event Action OnAnswerCompleted;
        public event Action<string, string> OnDialogueError; // (code, userMessage)

        // ---------- 表现层 B -> 交互层 C（4 个请求事件） ----------
        public event Action OnRequestStartListening;
        public event Action OnRequestStopListening;
        public event Action<int> OnPlaybackFinished;
        public event Action OnAvatarReady;

        // ---------- 辅助调试事件 ----------
        public event Action<DialogueState> OnStateChanged;

        private void Awake()
        {
            if (Instance != null && Instance != this)
            {
                Destroy(gameObject);
                return;
            }
            Instance = this;
        }

        private void OnDestroy()
        {
            if (Instance == this)
            {
                Instance = null;
            }
        }

        public static DialogueBus EnsureInstance()
        {
            if (Instance != null) return Instance;
            DialogueBus existing = FindObjectOfType<DialogueBus>();
            if (existing != null)
            {
                Instance = existing;
                return Instance;
            }
            GameObject go = new GameObject("DialogueBus");
            Instance = go.AddComponent<DialogueBus>();
            return Instance;
        }

        // ---------- 供交互层 C 调用的广播方法 ----------
        public void SetState(DialogueState nextState)
        {
            if (CurrentState == nextState) return;
            CurrentState = nextState;
            OnStateChanged?.Invoke(nextState);
        }

        public void RaiseListeningStarted() => OnListeningStarted?.Invoke();
        public void RaiseListeningStopped() => OnListeningStopped?.Invoke();
        public void RaiseAsrPartial(string text) => OnAsrPartial?.Invoke(text);
        public void RaiseAsrFinal(string text) => OnAsrFinal?.Invoke(text);
        public void RaiseThinkingStarted() => OnThinkingStarted?.Invoke();
        public void RaiseAnswerSentence(SentenceEvent sentence) => OnAnswerSentence?.Invoke(sentence);
        public void RaiseSpeechClipReady(SpeechClip clip) => OnSpeechClipReady?.Invoke(clip);
        public void RaiseAnswerCompleted() => OnAnswerCompleted?.Invoke();
        public void RaiseDialogueError(string code, string userMessage) => OnDialogueError?.Invoke(code, userMessage);

        // ---------- 供表现层 B 调用的入口方法 ----------
        public void NotifyRequestStartListening() => OnRequestStartListening?.Invoke();
        public void NotifyRequestStopListening() => OnRequestStopListening?.Invoke();
        public void NotifyPlaybackFinished(int sentenceIndex) => OnPlaybackFinished?.Invoke(sentenceIndex);
        public void NotifyAvatarReady() => OnAvatarReady?.Invoke();
    }
}
