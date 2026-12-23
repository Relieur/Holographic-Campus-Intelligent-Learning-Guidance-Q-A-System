using System;
using System.Collections;
using System.Collections.Generic;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CampusGuide.Core;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 腾讯云语音合成（TextToVoice 2019-08-23）实现，预留供阶段 2 领取 TTS 免费包后直接切换启用。
    /// 支持 WAV 解码、字词时间戳转 VisemeFrame[] 以及 20ms Amplitude[] 口型包络兜底。
    /// </summary>
    public sealed class TencentTtsSynthesizer : MonoBehaviour, ISpeechSynthesizer
    {
        private const string Endpoint = "https://tts.tencentcloudapi.com/";
        private const string Host = "tts.tencentcloudapi.com";
        private const string Service = "tts";
        private const string Action = "TextToVoice";
        private const string Version = "2019-08-23";

        [Header("密钥与音色配置")]
        [SerializeField] private string localConfigFileName = TencentCredentialsLoader.DefaultConfigFileName;
        [SerializeField] private string region = "ap-beijing";
        [SerializeField] private int voiceType = 101001; // 智瑜（亲切女声）
        [Range(-2f, 6f)]
        [SerializeField] private float speed = 0f;
        [SerializeField] private int sampleRate = 16000;
        [SerializeField] private bool enableSubtitleVisemes = true;
        [SerializeField] private float timeoutSeconds = 8f;

        private static readonly HttpClient SharedHttp = new HttpClient();

        public IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                onError?.Invoke("TTS 文本为空");
                yield break;
            }

            if (!TencentCredentialsLoader.TryLoad(localConfigFileName, out TencentSpeechCredentials creds, out string loadErr))
            {
                onError?.Invoke(loadErr);
                yield break;
            }

            string payloadJson = JsonUtility.ToJson(new TextToVoiceRequestDto
            {
                Text = text.Trim(),
                SessionId = Guid.NewGuid().ToString("N"),
                VoiceType = voiceType,
                Codec = "wav",
                SampleRate = sampleRate,
                Speed = speed,
                EnableSubtitle = enableSubtitleVisemes
            });

            CancellationTokenSource cts = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
            Task<string> reqTask = PostSignedRequestAsync(creds, payloadJson, cts.Token);

            while (!reqTask.IsCompleted)
            {
                yield return null;
            }
            cts.Dispose();

            if (reqTask.IsFaulted)
            {
                string msg = reqTask.Exception != null ? reqTask.Exception.GetBaseException().Message : "请求失败";
                onError?.Invoke($"腾讯云 TTS 请求异常：{msg}");
                yield break;
            }

            TextToVoiceEnvelopeDto envelope = JsonUtility.FromJson<TextToVoiceEnvelopeDto>(reqTask.Result);
            if (envelope?.Response == null)
            {
                onError?.Invoke("腾讯云 TTS 返回解析失败");
                yield break;
            }

            if (envelope.Response.Error != null && !string.IsNullOrEmpty(envelope.Response.Error.Code))
            {
                onError?.Invoke($"腾讯云 TTS 错误({envelope.Response.Error.Code})：{envelope.Response.Error.Message}");
                yield break;
            }

            if (string.IsNullOrEmpty(envelope.Response.Audio))
            {
                onError?.Invoke("腾讯云 TTS 未返回音频数据");
                yield break;
            }

            byte[] wavBytes = Convert.FromBase64String(envelope.Response.Audio);
            AudioClip clip = AudioEnvelopeHelper.CreateAudioClipFromWav(wavBytes, out float[] amplitude, "TencentTtsClip");
            if (clip == null)
            {
                onError?.Invoke("腾讯云 TTS WAV 解码失败");
                yield break;
            }

            VisemeFrame[] visemes = ConvertSubtitlesToVisemes(envelope.Response.Subtitles);
            SpeechClip speechClip = new SpeechClip
            {
                Audio = clip,
                Visemes = visemes,
                Amplitude = amplitude,
                Duration = clip.length
            };

            onDone?.Invoke(speechClip);
        }

        private async Task<string> PostSignedRequestAsync(TencentSpeechCredentials creds, string payloadJson, CancellationToken ct)
        {
            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            string date = DateTimeOffset.FromUnixTimeSeconds(timestamp).UtcDateTime.ToString("yyyy-MM-dd");
            byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);

            string canonicalHeaders = $"content-type:application/json; charset=utf-8\nhost:{Host}\nx-tc-action:{Action.ToLowerInvariant()}\n";
            const string signedHeaders = "content-type;host;x-tc-action";
            string hashedPayload = Sha256Hex(payloadBytes);
            string canonicalRequest = $"POST\n/\n\n{canonicalHeaders}\n{signedHeaders}\n{hashedPayload}";

            string credentialScope = $"{date}/{Service}/tc3_request";
            string hashedCanonical = Sha256Hex(Encoding.UTF8.GetBytes(canonicalRequest));
            string stringToSign = $"TC3-HMAC-SHA256\n{timestamp}\n{credentialScope}\n{hashedCanonical}";

            byte[] secretDate = HmacSha256(Encoding.UTF8.GetBytes("TC3" + creds.secretKey.Trim()), date);
            byte[] secretService = HmacSha256(secretDate, Service);
            byte[] secretSigning = HmacSha256(secretService, "tc3_request");
            string signature = ToHexLower(HmacSha256(secretSigning, stringToSign));

            string authorization =
                $"TC3-HMAC-SHA256 Credential={creds.secretId.Trim()}/{credentialScope}, SignedHeaders={signedHeaders}, Signature={signature}";

            using (HttpRequestMessage msg = new HttpRequestMessage(HttpMethod.Post, Endpoint))
            {
                msg.Content = new StringContent(payloadJson, Encoding.UTF8, "application/json");
                msg.Headers.TryAddWithoutValidation("Authorization", authorization);
                msg.Headers.TryAddWithoutValidation("Host", Host);
                msg.Headers.TryAddWithoutValidation("X-TC-Action", Action);
                msg.Headers.TryAddWithoutValidation("X-TC-Timestamp", timestamp.ToString());
                msg.Headers.TryAddWithoutValidation("X-TC-Version", Version);
                if (!string.IsNullOrWhiteSpace(region))
                {
                    msg.Headers.TryAddWithoutValidation("X-TC-Region", region.Trim());
                }

                using (HttpResponseMessage resp = await SharedHttp.SendAsync(msg, ct).ConfigureAwait(false))
                {
                    return await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
            }
        }

        private static VisemeFrame[] ConvertSubtitlesToVisemes(SubtitleItemDto[] subtitles)
        {
            if (subtitles == null || subtitles.Length == 0)
            {
                return Array.Empty<VisemeFrame>();
            }

            List<VisemeFrame> frames = new List<VisemeFrame>(subtitles.Length + 1);
            int lastEndMs = 0;

            foreach (SubtitleItemDto item in subtitles)
            {
                int visemeId = MapPhonemeToViseme(item.Phoneme, item.Text);
                frames.Add(new VisemeFrame
                {
                    Time = item.BeginTime / 1000f,
                    Viseme = visemeId,
                    Weight = visemeId == 0 ? 0f : 0.85f
                });
                if (item.EndTime > lastEndMs) lastEndMs = item.EndTime;
            }

            frames.Add(new VisemeFrame
            {
                Time = lastEndMs / 1000f,
                Viseme = 0,
                Weight = 0f
            });
            return frames.ToArray();
        }

        private static int MapPhonemeToViseme(string phoneme, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return 0;
            if (string.IsNullOrEmpty(phoneme)) return 1;

            string p = phoneme.ToLowerInvariant();
            if (p.Contains("a")) return 4; // 大张口
            if (p.Contains("o") || p.Contains("u")) return 3; // 圆唇
            if (p.Contains("i") || p.Contains("e")) return 2; // 扁唇
            return 1; // 辅音/闭口过渡
        }

        private static byte[] HmacSha256(byte[] key, string text)
        {
            using (HMACSHA256 hmac = new HMACSHA256(key))
            {
                return hmac.ComputeHash(Encoding.UTF8.GetBytes(text));
            }
        }

        private static string Sha256Hex(byte[] data)
        {
            using (SHA256 sha = SHA256.Create())
            {
                return ToHexLower(sha.ComputeHash(data));
            }
        }

        private static string ToHexLower(byte[] bytes)
        {
            StringBuilder sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
            {
                sb.Append(bytes[i].ToString("x2"));
            }
            return sb.ToString();
        }

        [Serializable]
        private class TextToVoiceRequestDto
        {
            public string Text;
            public string SessionId;
            public int VoiceType;
            public string Codec;
            public int SampleRate;
            public float Speed;
            public bool EnableSubtitle;
        }

        [Serializable]
        private class TextToVoiceEnvelopeDto
        {
            public TextToVoiceResponseDto Response;
        }

        [Serializable]
        private class TextToVoiceResponseDto
        {
            public string Audio;
            public string SessionId;
            public SubtitleItemDto[] Subtitles;
            public ErrorInfoDto Error;
        }

        [Serializable]
        private class SubtitleItemDto
        {
            public string Text;
            public int BeginTime;
            public int EndTime;
            public string Phoneme;
        }

        [Serializable]
        private class ErrorInfoDto
        {
            public string Code;
            public string Message;
        }
    }
}
