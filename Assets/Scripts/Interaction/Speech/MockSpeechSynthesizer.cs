using System;
using System.Collections;
using CampusGuide.Core;
using CampusGuide.Interaction.Contracts;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 阶段 0 模拟语音合成器（实现 ISpeechSynthesizer）。
    /// 生成带真实 AudioClip、20ms 音量包络与示例 Viseme 的 SpeechClip，供联调与提供给表现层 B 测试。
    /// </summary>
    public sealed class MockSpeechSynthesizer : MonoBehaviour, ISpeechSynthesizer
    {
        [SerializeField] private float simulatedLatency = 0.08f;

        public IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                onError?.Invoke("合成文本为空");
                yield break;
            }

            if (simulatedLatency > 0f)
            {
                yield return new WaitForSeconds(simulatedLatency);
            }

            SpeechClip clip = AudioEnvelopeHelper.CreateMockSpeechClip(0, text);
            onDone?.Invoke(clip);
        }
    }
}
