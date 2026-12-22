using System;
using UnityEngine;

namespace CampusGuide.Core
{
    /// <summary>
    /// 对话系统运行状态。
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
    /// 交互层向表现层推送的单句文本事件。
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
        public float Time;    // 相对音频起点的秒数
        public int Viseme;    // 口型编号，0 = 静默
        public float Weight;  // 0~1
    }

    /// <summary>
    /// 交互层合成后交给表现层播放与驱动口型的语音包。
    /// </summary>
    [Serializable]
    public struct SpeechClip
    {
        public AudioClip Audio;        // 合成好的语音
        public VisemeFrame[] Visemes;  // 口型时间轴，可能为空
        public float[] Amplitude;      // 降级用：每 20 ms 一个音量值
        public float Duration;
    }
}
