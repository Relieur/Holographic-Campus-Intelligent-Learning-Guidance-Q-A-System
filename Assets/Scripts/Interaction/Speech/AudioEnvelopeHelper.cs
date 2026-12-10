using System;
using CampusGuide.Core;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 音频包络与阶段 0 假语音数据包生成工具。
    /// </summary>
    public static class AudioEnvelopeHelper
    {
        public const float WindowSeconds = 0.02f; // 每 20ms 一个采样点

        /// <summary>
        /// 按 20ms 窗口计算 AudioClip 的归一化音量包络（0~1），供表现层降级驱动口型。
        /// </summary>
        public static float[] ComputeAmplitude20ms(AudioClip clip)
        {
            if (clip == null || clip.samples <= 0 || clip.channels <= 0 || clip.frequency <= 0)
            {
                return Array.Empty<float>();
            }

            float[] raw = new float[clip.samples * clip.channels];
            if (!clip.GetData(raw, 0))
            {
                return Array.Empty<float>();
            }

            int samplesPerWindow = Mathf.Max(1, Mathf.RoundToInt(clip.frequency * WindowSeconds));
            int windowCount = Mathf.CeilToInt((float)clip.samples / samplesPerWindow);
            float[] amplitudes = new float[windowCount];
            float globalMax = 0.0001f;

            for (int w = 0; w < windowCount; w++)
            {
                int startSample = w * samplesPerWindow;
                int endSample = Mathf.Min(clip.samples, startSample + samplesPerWindow);
                double sumSq = 0.0;
                int count = 0;

                for (int s = startSample; s < endSample; s++)
                {
                    int baseIdx = s * clip.channels;
                    float mono = 0f;
                    for (int c = 0; c < clip.channels; c++)
                    {
                        mono += raw[baseIdx + c];
                    }
                    mono /= clip.channels;
                    sumSq += mono * mono;
                    count++;
                }

                float rms = count > 0 ? Mathf.Sqrt((float)(sumSq / count)) : 0f;
                amplitudes[w] = rms;
                if (rms > globalMax) globalMax = rms;
            }

            // 归一化到 0~1，便于表现层直接映射 BlendShape 权重
            for (int i = 0; i < amplitudes.Length; i++)
            {
                amplitudes[i] = Mathf.Clamp01(amplitudes[i] / globalMax);
            }

            return amplitudes;
        }

        /// <summary>
        /// 为阶段 0/1 测试与表现层 B 生成带真实 AudioClip 与口型包络的假 SpeechClip。
        /// </summary>
        public static SpeechClip CreateMockSpeechClip(int sentenceIndex, string text)
        {
            int charLen = string.IsNullOrEmpty(text) ? 6 : text.Length;
            float duration = Mathf.Clamp(charLen * 0.13f, 0.8f, 3.2f);
            const int sampleRate = 16000;
            int sampleCount = Mathf.RoundToInt(duration * sampleRate);
            float[] samples = new float[sampleCount];

            // 构造有节奏起伏的温和提示音波形，模拟说话音节起伏以方便测试口型张合
            float syllableHz = 4.2f;
            float baseTone = 330f + (sentenceIndex % 3) * 35f;
            for (int i = 0; i < sampleCount; i++)
            {
                float t = (float)i / sampleRate;
                float fadeIn = Mathf.Clamp01(t / 0.05f);
                float fadeOut = Mathf.Clamp01((duration - t) / 0.08f);
                float syllable = 0.35f + 0.65f * Mathf.Abs(Mathf.Sin(Mathf.PI * syllableHz * t));
                float wave = Mathf.Sin(2f * Mathf.PI * baseTone * t) * 0.12f
                           + Mathf.Sin(2f * Mathf.PI * (baseTone * 1.5f) * t) * 0.04f;
                samples[i] = wave * syllable * fadeIn * fadeOut;
            }

            AudioClip clip = AudioClip.Create($"MockSpeech_{sentenceIndex}", sampleCount, 1, sampleRate, false);
            clip.SetData(samples, 0);

            float[] amp = ComputeAmplitude20ms(clip);
            VisemeFrame[] visemes = new VisemeFrame[amp.Length];
            for (int i = 0; i < amp.Length; i++)
            {
                float w = amp[i];
                visemes[i] = new VisemeFrame
                {
                    Time = i * WindowSeconds,
                    Viseme = w > 0.15f ? ((i / 4) % 4 + 1) : 0,
                    Weight = w
                };
            }

            return new SpeechClip
            {
                SentenceIndex = sentenceIndex,
                Audio = clip,
                Visemes = visemes,
                Amplitude = amp,
                Duration = duration
            };
        }
    }
}
