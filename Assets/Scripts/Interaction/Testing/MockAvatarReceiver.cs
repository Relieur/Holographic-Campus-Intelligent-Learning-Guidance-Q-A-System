using System.Collections.Generic;
using CampusGuide.Core;
using UnityEngine;

namespace CampusGuide.Interaction.Testing
{
    /// <summary>
    /// 阶段 0 表现层模拟接收器（代替还没就绪的 B 端虚拟人，用于自测 13 个事件与口型包络）。
    /// 正式合入 B 端工程时无需复制此类（表现层 B 会用真实虚拟人替代）。
    /// </summary>
    [RequireComponent(typeof(AudioSource))]
    public sealed class MockAvatarReceiver : MonoBehaviour
    {
        public float CurrentMouthWeight { get; private set; }
        public string LastSubtitle { get; private set; } = "（等待提问...）";
        public int PlayedSentenceCount { get; private set; }

        private DialogueBus _bus;
        private AudioSource _audioSource;
        private readonly Queue<SpeechClip> _playQueue = new Queue<SpeechClip>();
        private SpeechClip _currentClip;
        private bool _isPlayingClip;
        private float _playTimer;

        private void Awake()
        {
            _audioSource = GetComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _bus = DialogueBus.EnsureInstance();
        }

        private void OnEnable()
        {
            if (_bus == null) _bus = DialogueBus.EnsureInstance();
            _bus.OnListeningStarted += HandleStopPlayback;
            _bus.OnAnswerSentence += HandleSentence;
            _bus.OnSpeechClipReady += HandleSpeechClipReady;
            _bus.OnAnswerCompleted += HandleCompleted;
            _bus.OnDialogueError += HandleError;
        }

        private void Start()
        {
            _bus.NotifyAvatarReady();
        }

        private void OnDisable()
        {
            if (_bus == null) return;
            _bus.OnListeningStarted -= HandleStopPlayback;
            _bus.OnAnswerSentence -= HandleSentence;
            _bus.OnSpeechClipReady -= HandleSpeechClipReady;
            _bus.OnAnswerCompleted -= HandleCompleted;
            _bus.OnDialogueError -= HandleError;
        }

        private void Update()
        {
            if (!_isPlayingClip)
            {
                if (_playQueue.Count > 0)
                {
                    StartNextClip(_playQueue.Dequeue());
                }
                else
                {
                    CurrentMouthWeight = Mathf.MoveTowards(CurrentMouthWeight, 0f, Time.deltaTime * 8f);
                }
                return;
            }

            _playTimer += Time.deltaTime;
            UpdateMouthWeight();

            bool audioEnded = _currentClip.Audio == null
                ? _playTimer >= _currentClip.Duration
                : (!_audioSource.isPlaying && _playTimer >= 0.1f);

            if (audioEnded)
            {
                int finishedIndex = _currentClip.SentenceIndex;
                _isPlayingClip = false;
                CurrentMouthWeight = 0f;
                PlayedSentenceCount++;
                _bus.NotifyPlaybackFinished(finishedIndex);
            }
        }

        private void StartNextClip(SpeechClip clip)
        {
            _currentClip = clip;
            _isPlayingClip = true;
            _playTimer = 0f;

            if (clip.Audio != null)
            {
                _audioSource.clip = clip.Audio;
                _audioSource.Play();
            }
        }

        private void UpdateMouthWeight()
        {
            if (_currentClip.Amplitude == null || _currentClip.Amplitude.Length == 0)
            {
                CurrentMouthWeight = 0.4f;
                return;
            }

            float elapsed = _audioSource.isPlaying ? _audioSource.time : _playTimer;
            int idx = Mathf.Clamp(Mathf.FloorToInt(elapsed / 0.02f), 0, _currentClip.Amplitude.Length - 1);
            CurrentMouthWeight = _currentClip.Amplitude[idx];
        }

        private void HandleSentence(SentenceEvent ev)
        {
            LastSubtitle = $"[第 {ev.Index + 1} 句] {ev.Text}";
        }

        private void HandleSpeechClipReady(SpeechClip clip)
        {
            _playQueue.Enqueue(clip);
        }

        private void HandleCompleted()
        {
            CurrentMouthWeight = 0f;
        }

        private void HandleError(string code, string msg)
        {
            LastSubtitle = $"[提示] {msg}";
            HandleStopPlayback();
        }

        private void HandleStopPlayback()
        {
            _playQueue.Clear();
            _isPlayingClip = false;
            CurrentMouthWeight = 0f;
            if (_audioSource != null && _audioSource.isPlaying)
            {
                _audioSource.Stop();
            }
        }
    }
}
