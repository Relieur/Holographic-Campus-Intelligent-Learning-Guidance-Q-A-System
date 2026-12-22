using System.Collections.Generic;
using System.Text;
using CampusGuide.Core;
using CampusGuide.Interaction.StateMachine;
using UnityEngine;

namespace CampusGuide.Interaction.Testing
{
    /// <summary>
    /// 阶段 0 全链路自测面板：模拟表现层 B 订阅 DialogueBus 并触发交互请求，
    /// 用于在 B 的场景入库前验证完整状态流转与打断。
    /// </summary>
    public sealed class Stage0FlowTester : MonoBehaviour
    {
        [SerializeField] private DialogueStateMachine stateMachine;
        [SerializeField] private string textQuestion = "新生报到需要带什么？";

        private DialogueBus _bus;
        private readonly Queue<int> _pendingClipIndices = new Queue<int>();
        private readonly StringBuilder _logBuilder = new StringBuilder();
        private Vector2 _scrollPos;
        private int _nextSentenceIndex;

        private void Awake()
        {
            _bus = DialogueBus.EnsureInstance();
            if (stateMachine == null) stateMachine = GetComponent<DialogueStateMachine>();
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
        }

        private void OnDisable()
        {
            if (_bus == null) return;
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

        private void HandleStateChanged(DialogueState state) => AppendLog($"[状态] -> {state}");
        private void HandleListeningStarted() => AppendLog("[B收到] OnListeningStarted");
        private void HandleListeningStopped() => AppendLog("[B收到] OnListeningStopped");
        private void HandleAsrPartial(string text) => AppendLog($"[B收到] OnAsrPartial: {text}");
        private void HandleAsrFinal(string text) => AppendLog($"[B收到] OnAsrFinal: {text}");
        private void HandleThinkingStarted()
        {
            _pendingClipIndices.Clear();
            _nextSentenceIndex = 0;
            AppendLog("[B收到] OnThinkingStarted");
        }

        private void HandleAnswerSentence(SentenceEvent evt)
        {
            _nextSentenceIndex = evt.Index;
            AppendLog($"[B收到] OnAnswerSentence #{evt.Index}: {evt.Text}");
        }

        private void HandleSpeechClipReady(SpeechClip clip)
        {
            int ampCount = clip.Amplitude != null ? clip.Amplitude.Length : 0;
            _pendingClipIndices.Enqueue(_nextSentenceIndex);
            AppendLog($"[B收到] OnSpeechClipReady (duration={clip.Duration:F2}s, ampFrames={ampCount})");
        }

        private void HandleAnswerCompleted()
        {
            _pendingClipIndices.Clear();
            AppendLog("[B收到] OnAnswerCompleted");
        }

        private void HandleDialogueError(string code, string msg)
        {
            _pendingClipIndices.Clear();
            AppendLog($"[B收到] OnDialogueError ({code}): {msg}");
        }

        private void AppendLog(string line)
        {
            Debug.Log($"[Stage0FlowTester] {line}");
            _logBuilder.AppendLine(line);
            _scrollPos.y = float.MaxValue;
        }

        private void OnGUI()
        {
            DialogueState current = _bus != null ? _bus.CurrentState : DialogueState.Idle;
            GUILayout.BeginArea(new Rect(20, 20, 660, 500), GUI.skin.box);
            GUILayout.Label($"阶段 0 全链路自测面板 | 当前状态: {current} | 待播句数: {_pendingClipIndices.Count}");

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("1. 点麦克风(或打断)"))
            {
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
            if (GUILayout.Button("清空日志"))
            {
                _logBuilder.Clear();
            }
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            textQuestion = GUILayout.TextField(textQuestion);
            if (GUILayout.Button("直接文字提问", GUILayout.Width(110)))
            {
                stateMachine?.SubmitTextQuestion(textQuestion);
            }
            GUILayout.EndHorizontal();

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));
            GUILayout.TextArea(_logBuilder.ToString(), GUILayout.ExpandHeight(true));
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }
    }
}
