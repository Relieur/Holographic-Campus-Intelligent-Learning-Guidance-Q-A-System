using System;
using System.Text;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 音频解码与 20ms 口型音量包络提取工具（供所有 TTS 实现复用）。
    /// </summary>
    public static class AudioEnvelopeHelper
    {
        public const float FrameIntervalSeconds = 0.02f;

        /// <summary>
        /// 按每 20ms 一帧采样 AudioClip 振幅，输出归一化到 0~1 的音量包络数组。
        /// </summary>
        public static float[] ExtractAmplitude20ms(AudioClip clip)
        {
            if (clip == null || clip.samples <= 0 || clip.frequency <= 0)
            {
                return Array.Empty<float>();
            }

            int channels = Mathf.Max(1, clip.channels);
            float[] rawSamples = new float[clip.samples * channels];
            if (!clip.GetData(rawSamples, 0))
            {
                return Array.Empty<float>();
            }

            return ExtractAmplitude20ms(rawSamples, clip.frequency, channels);
        }

        /// <summary>
        /// 直接从 PCM float 采样数组按每 20ms 一帧计算归一化音量包络，避免重复读回 AudioClip。
        /// </summary>
        public static float[] ExtractAmplitude20ms(float[] rawSamples, int frequency, int channels)
        {
            if (rawSamples == null || rawSamples.Length == 0 || frequency <= 0 || channels <= 0)
            {
                return Array.Empty<float>();
            }

            int totalFrames = rawSamples.Length / channels;
            int samplesPerWindow = Mathf.Max(1, Mathf.RoundToInt(frequency * FrameIntervalSeconds));
            int windowCount = Mathf.Max(1, Mathf.CeilToInt((float)totalFrames / samplesPerWindow));
            float[] amplitudes = new float[windowCount];

            float peak = 0f;
            for (int w = 0; w < windowCount; w++)
            {
                int startFrame = w * samplesPerWindow;
                int endFrame = Mathf.Min(totalFrames, startFrame + samplesPerWindow);
                int frameLen = endFrame - startFrame;
                if (frameLen <= 0) continue;

                double sumSq = 0.0;
                int sampleCount = frameLen * channels;
                int baseOffset = startFrame * channels;
                for (int i = 0; i < sampleCount; i++)
                {
                    float s = rawSamples[baseOffset + i];
                    sumSq += s * s;
                }

                float rms = Mathf.Sqrt((float)(sumSq / sampleCount));
                amplitudes[w] = rms;
                if (rms > peak) peak = rms;
            }

            // 适度归一化，保证不同音量音频都能平稳驱动嘴巴开合
            float scale = peak > 0.01f ? 1f / peak : 1f;
            for (int i = 0; i < amplitudes.Length; i++)
            {
                amplitudes[i] = Mathf.Clamp01(amplitudes[i] * scale);
            }

            return amplitudes;
        }

        /// <summary>
        /// 将标准 16-bit PCM WAV 字节流在内存中解析为 Unity AudioClip，并同时输出 20ms 口型包络。
        /// </summary>
        public static AudioClip CreateAudioClipFromWav(byte[] wavBytes, out float[] amplitude20ms, string clipName = "TtsSpeech")
        {
            amplitude20ms = Array.Empty<float>();
            if (wavBytes == null || wavBytes.Length < 44) return null;

            if (Encoding.ASCII.GetString(wavBytes, 0, 4) != "RIFF" ||
                Encoding.ASCII.GetString(wavBytes, 8, 4) != "WAVE")
            {
                return null;
            }

            int channels = 1;
            int sampleRate = 16000;
            int bitsPerSample = 16;
            int dataOffset = -1;
            int dataSize = 0;

            int pos = 12;
            while (pos + 8 <= wavBytes.Length)
            {
                string chunkId = Encoding.ASCII.GetString(wavBytes, pos, 4);
                int chunkSize = BitConverter.ToInt32(wavBytes, pos + 4);
                int bodyPos = pos + 8;

                if (chunkSize < 0 || bodyPos + chunkSize > wavBytes.Length)
                {
                    break;
                }

                if (chunkId == "fmt " && chunkSize >= 16)
                {
                    channels = BitConverter.ToInt16(wavBytes, bodyPos + 2);
                    sampleRate = BitConverter.ToInt32(wavBytes, bodyPos + 4);
                    bitsPerSample = BitConverter.ToInt16(wavBytes, bodyPos + 14);
                }
                else if (chunkId == "data")
                {
                    dataOffset = bodyPos;
                    dataSize = chunkSize;
                    break;
                }

                pos = bodyPos + chunkSize + (chunkSize & 1);
            }

            if (dataOffset < 0 || dataSize <= 0 || bitsPerSample != 16 || channels <= 0)
            {
                return null;
            }

            int sampleCount = dataSize / 2;
            int frameCount = sampleCount / channels;
            if (frameCount <= 0) return null;

            float[] samples = new float[sampleCount];
            for (int i = 0; i < sampleCount; i++)
            {
                short pcm = BitConverter.ToInt16(wavBytes, dataOffset + i * 2);
                samples[i] = pcm / 32768f;
            }

            amplitude20ms = ExtractAmplitude20ms(samples, sampleRate, channels);
            AudioClip clip = AudioClip.Create(clipName, frameCount, channels, sampleRate, false);
            clip.SetData(samples, 0);
            return clip;
        }

        /// <summary>
        /// 将标准 16-bit PCM WAV 字节流在内存中解析为 Unity AudioClip。
        /// </summary>
        public static AudioClip CreateAudioClipFromWav(byte[] wavBytes, string clipName = "TtsSpeech")
        {
            return CreateAudioClipFromWav(wavBytes, out _, clipName);
        }
    }
}
