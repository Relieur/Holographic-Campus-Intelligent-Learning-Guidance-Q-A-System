using System;
using System.Collections;
using CampusGuide.Core;

namespace CampusGuide.Interaction.Speech
{
    /// <summary>
    /// 语音识别（ASR）抽象接口。具体云厂商实现隐藏在该接口之后。
    /// 注意：实现类的回调允许在后台线程触发，由上层统一入队转主线程。
    /// </summary>
    public interface ISpeechRecognizer
    {
        void StartListening();
        void StopListening();
        event Action<string> OnPartial;
        event Action<string> OnFinal;
        event Action<string, string> OnError;
    }

    /// <summary>
    /// 语音合成（TTS）抽象接口。只负责合成文本并产出 SpeechClip，不负责播放。
    /// </summary>
    public interface ISpeechSynthesizer
    {
        IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError);
    }
}
