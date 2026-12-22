using System;
using System.Collections;
using CampusGuide.Core;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 阶段 0 本地模拟语音合成器：生成 20ms 间隔的模拟音量包络，供状态机与表现层联调。
    /// </summary>
    public sealed class MockSpeechSynthesizer : MonoBehaviour, ISpeechSynthesizer
    {
        [SerializeField] private float synthesisDelaySeconds = 0.15f;

        public IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError)
        {
            yield return new WaitForSecondsRealtime(synthesisDelaySeconds);

            if (string.IsNullOrWhiteSpace(text))
            {
                onError?.Invoke("TTS 文本为空");
                yield break;
            }

            float duration = Mathf.Clamp(text.Length * 0.18f, 1.0f, 6.0f);
            int frameCount = Mathf.Max(1, Mathf.CeilToInt(duration / 0.02f));
            float[] amplitude = new float[frameCount];
            for (int i = 0; i < frameCount; i++)
            {
                amplitude[i] = 0.25f + 0.55f * Mathf.Abs(Mathf.Sin(i * 0.45f));
            }

            SpeechClip clip = new SpeechClip
            {
                Audio = null,
                Visemes = Array.Empty<VisemeFrame>(),
                Amplitude = amplitude,
                Duration = duration
            };

            onDone?.Invoke(clip);
        }
    }
}
