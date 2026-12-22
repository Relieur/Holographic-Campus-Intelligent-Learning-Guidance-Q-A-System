using System.Text;
using CampusGuide.Interaction.Network;
using UnityEngine;

namespace CampusGuide.Interaction.Testing
{
    /// <summary>
    /// 阶段 0 本地联调测试面板（仅交互层自测使用，不修改表现层任何目录）。
    /// </summary>
    public sealed class ChatStreamDebugTester : MonoBehaviour
    {
        [SerializeField] private ChatStreamClient streamClient;
        [SerializeField] private string question = "图书馆几点关门？";
        [SerializeField] private string userType = "visitor";
        [SerializeField] private string mockMode = "";

        private readonly StringBuilder _logBuilder = new StringBuilder();
        private Vector2 _scrollPos;

        private void Reset()
        {
            streamClient = GetComponent<ChatStreamClient>();
        }

        private void OnEnable()
        {
            if (streamClient == null) streamClient = GetComponent<ChatStreamClient>();
            if (streamClient == null) return;

            streamClient.OnMeta += HandleMeta;
            streamClient.OnSentence += HandleSentence;
            streamClient.OnDone += HandleDone;
            streamClient.OnError += HandleError;
            streamClient.OnStatusNotice += HandleStatusNotice;
        }

        private void OnDisable()
        {
            if (streamClient == null) return;

            streamClient.OnMeta -= HandleMeta;
            streamClient.OnSentence -= HandleSentence;
            streamClient.OnDone -= HandleDone;
            streamClient.OnError -= HandleError;
            streamClient.OnStatusNotice -= HandleStatusNotice;
        }

        private void HandleMeta(string sessionId, string traceId, string intent)
        {
            AppendLog($"[meta] session={sessionId}, trace={traceId}, intent={intent}");
        }

        private void HandleSentence(string text, int index)
        {
            AppendLog($"[sentence #{index}] {text}");
        }

        private void HandleDone(int totalMs, SourceItem[] sources)
        {
            int count = sources != null ? sources.Length : 0;
            AppendLog($"[done] total_ms={totalMs}, sources={count}");
        }

        private void HandleError(string code, string userMessage)
        {
            AppendLog($"[error] {code}: {userMessage}");
        }

        private void HandleStatusNotice(string notice)
        {
            AppendLog($"[notice] {notice}");
        }

        private void AppendLog(string line)
        {
            Debug.Log($"[ChatStreamDebugTester] {line}");
            _logBuilder.AppendLine(line);
            _scrollPos.y = float.MaxValue;
        }

        private void OnGUI()
        {
            GUILayout.BeginArea(new Rect(20, 20, 560, 420), GUI.skin.box);
            GUILayout.Label("交互层 C - SSE 流式自测面板");

            GUILayout.BeginHorizontal();
            GUILayout.Label("问题:", GUILayout.Width(50));
            question = GUILayout.TextField(question);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            GUILayout.Label("模式:", GUILayout.Width(50));
            mockMode = GUILayout.TextField(mockMode);
            GUILayout.EndHorizontal();

            GUILayout.BeginHorizontal();
            if (GUILayout.Button("1. 健康检查"))
            {
                _logBuilder.Clear();
                streamClient.CheckHealth((ok, msg) => AppendLog($"[health ok={ok}] {msg}"));
            }
            if (GUILayout.Button("2. 发送流式提问"))
            {
                _logBuilder.Clear();
                streamClient.SendQuestion(question, userType, mockMode);
            }
            if (GUILayout.Button("3. 中止请求"))
            {
                streamClient.AbortCurrentRequest();
                AppendLog("[aborted] 已手动中止当前请求");
            }
            GUILayout.EndHorizontal();

            _scrollPos = GUILayout.BeginScrollView(_scrollPos, GUILayout.ExpandHeight(true));
            GUILayout.TextArea(_logBuilder.ToString(), GUILayout.ExpandHeight(true));
            GUILayout.EndScrollView();
            GUILayout.EndArea();
        }
    }
}
