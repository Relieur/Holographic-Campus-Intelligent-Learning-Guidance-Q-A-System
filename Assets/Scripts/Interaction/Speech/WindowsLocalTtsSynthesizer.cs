using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using CampusGuide.Core;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// Windows 本地离线 TTS 合成器（基于系统 System.Speech，零外部依赖且不消耗云端免费包额度）。
    /// 用于阶段 1 跑通真实声音播放、20ms 口型包络提取与打断验证；阶段 2 可无缝替换为腾讯云 TTS。
    /// </summary>
    public sealed class WindowsLocalTtsSynthesizer : MonoBehaviour, ISpeechSynthesizer
    {
        [Range(-5, 5)]
        [SerializeField] private int speechRate = 1;
        [SerializeField] private float timeoutSeconds = 8f;

        public IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError)
        {
            if (string.IsNullOrWhiteSpace(text))
            {
                onError?.Invoke("TTS 文本为空");
                yield break;
            }

            string tempWavPath = Path.Combine(Path.GetTempPath(), $"campus_tts_{Guid.NewGuid():N}.wav");
            string sanitizedText = text.Replace("\r", " ").Replace("\n", " ").Trim();
            int rate = Mathf.Clamp(speechRate, -10, 10);

            Task<byte[]> synthTask = Task.Run(() => RunPowerShellTts(sanitizedText, tempWavPath, rate));
            float startTime = Time.unscaledTime;

            while (!synthTask.IsCompleted)
            {
                if (Time.unscaledTime - startTime >= timeoutSeconds)
                {
                    onError?.Invoke("本地 TTS 合成超时");
                    yield break;
                }
                yield return null;
            }

            if (synthTask.IsFaulted)
            {
                string msg = synthTask.Exception != null
                    ? synthTask.Exception.GetBaseException().Message
                    : "未知异常";
                onError?.Invoke($"本地 TTS 失败：{msg}");
                yield break;
            }

            byte[] wavBytes = synthTask.Result;
            AudioClip clip = AudioEnvelopeHelper.CreateAudioClipFromWav(wavBytes, "LocalTtsClip");
            if (clip == null)
            {
                onError?.Invoke("WAV 音频解码失败");
                yield break;
            }

            float[] amplitude = AudioEnvelopeHelper.ExtractAmplitude20ms(clip);
            SpeechClip speechClip = new SpeechClip
            {
                Audio = clip,
                Visemes = Array.Empty<VisemeFrame>(),
                Amplitude = amplitude,
                Duration = clip.length
            };

            onDone?.Invoke(speechClip);
        }

        private static byte[] RunPowerShellTts(string text, string wavPath, int rate)
        {
            try
            {
                string textB64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
                string pathEscaped = wavPath.Replace("'", "''");
                string script =
                    "$ErrorActionPreference='Stop';" +
                    "Add-Type -AssemblyName System.Speech;" +
                    "$s=New-Object System.Speech.Synthesis.SpeechSynthesizer;" +
                    $"$s.Rate={rate};" +
                    "try{$s.SelectVoiceByHints([System.Speech.Synthesis.VoiceGender]::Female,[System.Speech.Synthesis.VoiceAge]::Adult,0,[System.Globalization.CultureInfo]::GetCultureInfo('zh-CN'))}catch{};" +
                    $"$s.SetOutputToWaveFile('{pathEscaped}');" +
                    $"$t=[System.Text.Encoding]::UTF8.GetString([System.Convert]::FromBase64String('{textB64}'));" +
                    "$s.Speak($t);" +
                    "$s.Dispose();";

                string encodedCmd = Convert.ToBase64String(Encoding.Unicode.GetBytes(script));

                ProcessStartInfo psi = new ProcessStartInfo
                {
                    FileName = "powershell.exe",
                    Arguments = $"-NoProfile -NonInteractive -WindowStyle Hidden -EncodedCommand {encodedCmd}",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardError = true
                };

                using (Process proc = Process.Start(psi))
                {
                    if (proc == null)
                    {
                        throw new InvalidOperationException("无法启动 powershell.exe");
                    }

                    string err = proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    if (proc.ExitCode != 0)
                    {
                        throw new InvalidOperationException(string.IsNullOrWhiteSpace(err) ? $"exit={proc.ExitCode}" : err);
                    }
                }

                return File.ReadAllBytes(wavPath);
            }
            finally
            {
                try
                {
                    if (File.Exists(wavPath)) File.Delete(wavPath);
                }
                catch
                {
                    // 忽略临时文件清理异常
                }
            }
        }
    }
}
