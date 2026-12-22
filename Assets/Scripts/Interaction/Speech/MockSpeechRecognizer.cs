using System;
using System.Collections;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 阶段 0 本地模拟语音识别器，用于在未接真麦克风与云端 SDK 前跑通状态机。
    /// </summary>
    public sealed class MockSpeechRecognizer : MonoBehaviour, ISpeechRecognizer
    {
        [SerializeField] private string simulatedQuestion = "图书馆几点关门？";
        [SerializeField] private float partialDelaySeconds = 0.3f;
        [SerializeField] private float finalDelaySeconds = 0.4f;

        public event Action<string> OnPartial;
        public event Action<string> OnFinal;
        public event Action<string, string> OnError;

        private Coroutine _listeningRoutine;
        private bool _isListening;

        public void SetSimulatedQuestion(string text)
        {
            if (!string.IsNullOrWhiteSpace(text))
            {
                simulatedQuestion = text.Trim();
            }
        }

        public void StartListening()
        {
            StopActiveRoutine();
            _isListening = true;
            _listeningRoutine = StartCoroutine(SimulatePartialRoutine());
        }

        public void StopListening()
        {
            if (!_isListening) return;
            _isListening = false;
            StopActiveRoutine();
            _listeningRoutine = StartCoroutine(SimulateFinalRoutine());
        }

        public void TriggerMockError(string code = "ASR_MOCK_ERROR", string message = "没听清，请再说一遍")
        {
            _isListening = false;
            StopActiveRoutine();
            OnError?.Invoke(code, message);
        }

        private void StopActiveRoutine()
        {
            if (_listeningRoutine != null)
            {
                StopCoroutine(_listeningRoutine);
                _listeningRoutine = null;
            }
        }

        private IEnumerator SimulatePartialRoutine()
        {
            yield return new WaitForSecondsRealtime(partialDelaySeconds);
            if (!_isListening) yield break;

            int half = Mathf.Max(1, simulatedQuestion.Length / 2);
            OnPartial?.Invoke(simulatedQuestion.Substring(0, half));
        }

        private IEnumerator SimulateFinalRoutine()
        {
            yield return new WaitForSecondsRealtime(finalDelaySeconds);
            OnFinal?.Invoke(simulatedQuestion);
        }
    }
}
