using System;
using System.Collections;
using CampusGuide.Core;

namespace CampusGuide.Interaction.Contracts
{
    public struct ChatMetaInfo
    {
        public string SessionId;
        public string TraceId;
        public string Intent;
    }

    public struct ChatDoneInfo
    {
        public int TotalMs;
        public string SourcesSummary;
    }

    /// <summary>
    /// 流式问答客户端抽象接口，隔离网络实现与状态机。
    /// </summary>
    public interface IChatStreamClient
    {
        string CurrentSessionId { get; }
        string LastTraceId { get; }
        bool IsRequestActive { get; }

        event Action<ChatMetaInfo> OnMeta;
        event Action<SentenceEvent> OnSentence;
        event Action<ChatDoneInfo> OnDone;
        event Action<string, string> OnError; // (code, userMessage)

        void SendQuestion(string question, string userType = "visitor");
        void AbortCurrentRequest();
        void ResetSession();
        void CheckHealth(Action<bool, string> onResult);
    }

    /// <summary>
    /// 语音识别抽象接口（对应交互层文档第 6.1 节）。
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
    /// 语音合成抽象接口（对应交互层文档第 6.1 节）。
    /// </summary>
    public interface ISpeechSynthesizer
    {
        IEnumerator Synthesize(string text, Action<SpeechClip> onDone, Action<string> onError);
    }
}
