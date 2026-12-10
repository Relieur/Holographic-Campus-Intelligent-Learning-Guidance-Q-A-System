using System;
using System.Collections;
using CampusGuide.Interaction.Contracts;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 阶段 0 模拟语音识别器（实现 ISpeechRecognizer）。
    /// 后续接腾讯云 ASR 时只需新增实现 ISpeechRecognizer 的组件替换即可，状态机代码无需修改。
    /// </summary>
    public sealed class MockSpeechRecognizer : MonoBehaviour, ISpeechRecognizer
    {
        [Header("模拟识别默认提问")]
        [SerializeField] private string defaultMockQuestion = "图书馆几点关门？";
        [SerializeField] private float simulatedSpeakDuration = 1.2f;

        public event Action<string> OnPartial;
        public event Action<string> OnFinal;
        public event Action<string, string> OnError;

        private Coroutine _listenCoroutine;
        private bool _isListening;
        private string _queuedQuestion;

        public void SetNextMockQuestion(string question)
        {
            if (!string.IsNullOrWhiteSpace(question))
            {
                _queuedQuestion = question.Trim();
            }
        }

        public void StartListening()
        {
            StopInternal();
            _isListening = true;
            _listenCoroutine = StartCoroutine(SimulateRecognitionCoroutine());
        }

        public void StopListening()
        {
            if (!_isListening) return;
            _isListening = false;

            if (_listenCoroutine != null)
            {
                StopCoroutine(_listenCoroutine);
                _listenCoroutine = null;
            }

            string finalResult = string.IsNullOrEmpty(_queuedQuestion) ? defaultMockQuestion : _queuedQuestion;
            _queuedQuestion = null;
            OnFinal?.Invoke(finalResult);
        }

        public void SimulateFailure(string code, string message)
        {
            StopInternal();
            OnError?.Invoke(code, message);
        }

        private void StopInternal()
        {
            _isListening = false;
            if (_listenCoroutine != null)
            {
                StopCoroutine(_listenCoroutine);
                _listenCoroutine = null;
            }
        }

        private IEnumerator SimulateRecognitionCoroutine()
        {
            string target = string.IsNullOrEmpty(_queuedQuestion) ? defaultMockQuestion : _queuedQuestion;
            yield return new WaitForSeconds(0.35f);
            if (!_isListening) yield break;

            int half = Mathf.Max(1, target.Length / 2);
            OnPartial?.Invoke(target.Substring(0, half));

            yield return new WaitForSeconds(Mathf.Max(0.2f, simulatedSpeakDuration - 0.35f));
            if (!_isListening) yield break;

            _isListening = false;
            _queuedQuestion = null;
            _listenCoroutine = null;
            OnFinal?.Invoke(target);
        }
    }
}
