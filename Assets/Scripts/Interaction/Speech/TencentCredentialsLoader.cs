using System;
using System.IO;
using System.Text;
using UnityEngine;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 腾讯云语音服务本地密钥结构（从被 .gitignore 排除的本地配置文件或环境变量加载）。
    /// </summary>
    [Serializable]
    public sealed class TencentSpeechCredentials
    {
        public string appId;
        public string secretId;
        public string secretKey;
        public string engineModelType = "16k_zh";
    }

    /// <summary>
    /// 腾讯云语音密钥安全加载工具（ASR 与 TTS 共用，禁止硬编码密钥）。
    /// </summary>
    public static class TencentCredentialsLoader
    {
        public const string DefaultConfigFileName = "tencent_asr_local.json";

        public static bool TryLoad(string configFileName, out TencentSpeechCredentials creds, out string error)
        {
            creds = null;
            string fileName = string.IsNullOrWhiteSpace(configFileName) ? DefaultConfigFileName : configFileName.Trim();

            string[] candidates =
            {
                Path.Combine(Application.streamingAssetsPath, fileName),
                Path.Combine(Application.dataPath, "..", fileName)
            };

            foreach (string path in candidates)
            {
                if (!File.Exists(path)) continue;
                try
                {
                    creds = JsonUtility.FromJson<TencentSpeechCredentials>(File.ReadAllText(path, Encoding.UTF8));
                    if (IsValid(creds))
                    {
                        error = null;
                        return true;
                    }
                }
                catch (Exception ex)
                {
                    error = $"读取 {path} 失败：{ex.Message}";
                    return false;
                }
            }

            string envAppId = Environment.GetEnvironmentVariable("TENCENT_ASR_APP_ID");
            string envSecretId = Environment.GetEnvironmentVariable("TENCENT_ASR_SECRET_ID");
            string envSecretKey = Environment.GetEnvironmentVariable("TENCENT_ASR_SECRET_KEY");
            if (!string.IsNullOrEmpty(envAppId) && !string.IsNullOrEmpty(envSecretId) && !string.IsNullOrEmpty(envSecretKey))
            {
                creds = new TencentSpeechCredentials
                {
                    appId = envAppId,
                    secretId = envSecretId,
                    secretKey = envSecretKey
                };
                error = null;
                return true;
            }

            error = $"未找到有效的腾讯云密钥文件 {fileName}，请检查 StreamingAssets 下配置。";
            return false;
        }

        private static bool IsValid(TencentSpeechCredentials creds)
        {
            return creds != null
                && !string.IsNullOrWhiteSpace(creds.appId)
                && !string.IsNullOrWhiteSpace(creds.secretId)
                && !string.IsNullOrWhiteSpace(creds.secretKey)
                && !creds.appId.StartsWith("YOUR_", StringComparison.OrdinalIgnoreCase);
        }
    }
}
