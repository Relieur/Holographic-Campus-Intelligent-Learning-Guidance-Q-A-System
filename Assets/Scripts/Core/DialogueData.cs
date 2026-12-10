using System;
using UnityEngine;

namespace CampusGuide.Core
{
    /// <summary>
    /// 对话系统运行状态（对应交互层状态机）。
    /// </summary>
    public enum DialogueState
    {
        Idle = 0,
        Listening = 1,
        Recognizing = 2,
        Thinking = 3,
        Speaking = 4,
        Error = 5
    }

    /// <summary>
    /// 后端逐句推送给表现层的单句文本事件。
    /// </summary>
    [Serializable]
    public struct SentenceEvent
    {
        public string Text;
        public int Index;
        public bool IsLast;
    }

    /// <summary>
    /// 单个口型关键帧数据。
    /// </summary>
    [Serializable]
    public struct VisemeFrame
    {
        public float Time;   // 相对音频起点的秒数
        public int Viseme;   // 口型编号，0 = 静默
        public float Weight; // 权重 0~1
    }

    /// <summary>
    /// 交互层合成后交给表现层播放与驱动口型的完整语音包。
    /// 注：补充 SentenceIndex 以确保多句交替到达时表现层可按句号对齐。
    /// </summary>
    [Serializable]
    public struct SpeechClip
    {
        public int SentenceIndex;
        public AudioClip Audio;
        public VisemeFrame[] Visemes; // 若为空数组，表现层降级使用 Amplitude
        public float[] Amplitude;     // 每 20ms 一个音量包络值（0~1）
        public float Duration;
    }
}
