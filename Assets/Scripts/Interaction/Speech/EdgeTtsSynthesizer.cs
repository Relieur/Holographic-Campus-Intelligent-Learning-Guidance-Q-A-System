using System;
using System.Collections;
using CampusGuide.Core;
using CampusGuide.Interaction.Contracts;
using UnityEngine;
using UnityEngine.Networking;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 基于本地 Edge TTS 桥接服务（http://127.0.0.1:8001/tts）的免费语音合成器。
    /// 若本地语音服务未启动，自动降级为模拟提示音并继续驱动口型，不会阻塞流程。
    /// </summary>
    public sealed class EdgeTtsSynthesizer : MonoBehaviour, ISpeechSynthesizer
    {
        [SerializeField] private string ttsServerUrl = "http://127.0.0.1:8001";
        [SerializeField] private string voiceName = "zh-CN-XiaoxiaoNeural";
        [SerializeField] private float requestTimeoutSeconds = 12f;
        [SerializeField] private bool fallbackToMockIfOffline = true;

        public void SetServerUrl(string url)
        {
            if (!string.IsNullOrWhiteSpace(url))
            {
                ttsServerUrl = url.Trim().TrimEnd('/');
            }
        }

        public IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                onError?.Invoke("合成文本为空");
                yield break;
            }

            string cleanText = text.Trim();
            string url = $"{ttsServerUrl.TrimEnd('/')}/tts?text={UnityWebRequest.EscapeURL(cleanText)}&voice={UnityWebRequest.EscapeURL(voiceName)}";

            using (UnityWebRequest req = UnityWebRequestMultimedia.GetAudioClip(url, AudioType.WAV))
            {
                req.timeout = Mathf.CeilToInt(requestTimeoutSeconds);
                yield return req.SendWebRequest();

                if (req.result == UnityWebRequest.Result.Success)
                {
                    AudioClip clip = DownloadHandlerAudioClip.GetContent(req);
                    if (clip != null && clip.samples > 0)
                    {
                        float[] amp = AudioEnvelopeHelper.ComputeAmplitude20ms(clip);
                        onDone?.Invoke(new SpeechClip
                        {
                            SentenceIndex = 0,
                            Audio = clip,
                            Visemes = Array.Empty<VisemeFrame>(),
                            Amplitude = amp,
                            Duration = clip.length
                        });
                        yield break;
                    }
                }

                if (fallbackToMockIfOffline)
                {
                    Debug.LogWarning($"[EdgeTTS] 本地配音服务未连接（{req.error}），自动退回模拟提示音继续演练。");
                    onDone?.Invoke(AudioEnvelopeHelper.CreateMockSpeechClip(0, cleanText));
                }
                else
                {
                    onError?.Invoke($"Edge TTS 合成失败：{req.error}");
                }
            }
        }
    }
}
