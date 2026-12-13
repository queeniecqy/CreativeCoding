using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

/// <summary>
/// 連到 QQQuest 後台的「展覽房間」，接收展場 / 作品的微調設定與貼圖。
///
/// 不用手動放進場景：只要場景裡有名為 exhibition 的根物件，啟動時就會自動建立。
/// 若想在 Editor 測試時改 IP / Port，可以自己在場景放一個空物件掛上這個元件。
///
/// 後台位址的來源（依序）：
///   1. 後台用 ADB 啟動 App 時帶的 Intent 參數 qqquest_server_ip / qqquest_server_port
///   2. 上一次成功取得的位址（所以之後直接從頭顯選單開 App 也會自動連回同一台後台）
///   3. Editor 中使用 Inspector 的 host / port
/// </summary>
[DisallowMultipleComponent]
public class ExhibitionRoomClient : MonoBehaviour
{
    const string HostKey = "ExhibitionRoom.host", PortKey = "ExhibitionRoom.port";
    const string TextureFolder = "exhibition_textures"; // 與後台 core/exhibition.py 的 TEXTURE_SUBDIR 一致
    const int HeartbeatMs = 2000, ReadTimeoutMs = 10000, RetryMs = 3000;

    [Tooltip("只在 Editor 中使用；Quest 上由後台帶入")]
    public string host = "127.0.0.1";
    public int port = 3100;

    ExhibitionLayoutApplier applier;
    string deviceId, identifyJson, stateJson, heartbeatJson;

    readonly ConcurrentQueue<string> inbox = new ConcurrentQueue<string>();
    BlockingCollection<string> outbox;
    Thread worker;
    volatile bool stopping;
    bool warned;
    volatile TcpClient tcp;

    // ───────── 啟動 ─────────

    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        if (FindExhibition() == null || FindFirstObjectByType<ExhibitionRoomClient>() != null) return;
        new GameObject("ExhibitionRoomClient").AddComponent<ExhibitionRoomClient>();
    }

    static Transform FindExhibition() =>
        SceneManager.GetActiveScene().GetRootGameObjects().FirstOrDefault(g => g.name == "exhibition")?.transform;

    void Awake()
    {
        var exhibition = FindExhibition();
        if (exhibition == null)
        {
            Debug.LogError("[ExhibitionRoom] 場景裡找不到根物件 exhibition");
            enabled = false;
            return;
        }

        var id = SystemInfo.deviceUniqueIdentifier;
        deviceId = id.Substring(Mathf.Max(0, id.Length - 6)).ToLowerInvariant();
        applier = gameObject.AddComponent<ExhibitionLayoutApplier>();
        applier.Init(exhibition, Path.Combine(Application.persistentDataPath, TextureFolder));

        identifyJson = JsonUtility.ToJson(new IdentifyMsg { device_id = deviceId });
        heartbeatJson = JsonUtility.ToJson(new HeartbeatMsg { heartbeat = new Heartbeat { device_id = deviceId } });
        stateJson = JsonUtility.ToJson(new StateMsg { exhibition_state = BuildState() });
    }

    void Start()
    {
        if (applier == null || !ResolveServer()) return;
        worker = new Thread(Run) { IsBackground = true, Name = "ExhibitionRoomClient" };
        worker.Start();
    }

    bool ResolveServer()
    {
#if UNITY_ANDROID && !UNITY_EDITOR
        host = PlayerPrefs.GetString(HostKey, "");
        port = PlayerPrefs.GetInt(PortKey, port);
        try
        {
            using var player = new AndroidJavaClass("com.unity3d.player.UnityPlayer");
            using var activity = player.GetStatic<AndroidJavaObject>("currentActivity");
            using var intent = activity.Call<AndroidJavaObject>("getIntent");
            var ip = intent.Call<string>("getStringExtra", "qqquest_server_ip");
            var p = intent.Call<int>("getIntExtra", "qqquest_server_port", -1);
            if (!string.IsNullOrEmpty(ip) && p > 0)
            {
                host = ip;
                port = p;
                PlayerPrefs.SetString(HostKey, host);
                PlayerPrefs.SetInt(PortKey, port);
                PlayerPrefs.Save();
            }
        }
        catch (Exception e) { Debug.LogWarning("[ExhibitionRoom] 讀取 Intent 失敗: " + e.Message); }

        if (string.IsNullOrEmpty(host))
        {
            Debug.LogWarning("[ExhibitionRoom] 還不知道後台位址，請從後台「展覽房間」按「啟動 App」一次");
            return false;
        }
#endif
        Debug.Log($"[ExhibitionRoom] 後台 {host}:{port}，裝置 {deviceId}，貼圖資料夾 {applier.TextureDir}");
        return true;
    }

    // ───────── 連線（背景執行緒，斷線自動重連） ─────────

    void Run()
    {
        while (!stopping)
        {
            try { Session(); }
            catch (Exception e)
            {
                // 沒開後台時會一直重試，只在狀態改變時提示一次，避免洗版
                if (!stopping && !warned) Debug.LogWarning($"[ExhibitionRoom] 連不到後台 {host}:{port}，會在背景持續重試（{e.GetBaseException().Message}）");
                warned = true;
            }
            for (int waited = 0; waited < RetryMs && !stopping; waited += 100) Thread.Sleep(100);
        }
    }

    void Session()
    {
        using var client = new TcpClient { NoDelay = true };
        if (!client.ConnectAsync(host, port).Wait(5000)) throw new TimeoutException("連線逾時");
        tcp = client;
        using var queue = new BlockingCollection<string>();
        var stream = client.GetStream();
        stream.ReadTimeout = ReadTimeoutMs; // server 會回應每個心跳，太久沒資料就視為斷線

        queue.Add(identifyJson);
        queue.Add(stateJson);
        var sender = new Thread(() => SendLoop(stream, queue, client)) { IsBackground = true };
        sender.Start();
        outbox = queue;
        warned = false;
        Debug.Log("[ExhibitionRoom] 已連上後台");
        try
        {
            using var reader = new StreamReader(stream, new UTF8Encoding(false));
            string line;
            while (!stopping && (line = reader.ReadLine()) != null) inbox.Enqueue(line);
            if (!stopping) throw new IOException("後台關閉連線");
        }
        finally
        {
            outbox = null;
            tcp = null;
            client.Close();
            queue.CompleteAdding();
            sender.Join(1000);
        }
    }

    void SendLoop(NetworkStream stream, BlockingCollection<string> queue, TcpClient client)
    {
        try
        {
            while (!queue.IsCompleted)
            {
                if (!queue.TryTake(out var json, HeartbeatMs))
                {
                    if (queue.IsCompleted) return;
                    json = heartbeatJson;
                }
                var bytes = Encoding.UTF8.GetBytes(json + "\n");
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        catch { client.Close(); } // 讓接收端跟著結束並重連
    }

    void Send(object msg)
    {
        try { outbox?.Add(JsonUtility.ToJson(msg)); }
        catch (InvalidOperationException) { } // 剛好斷線
    }

    // ───────── 主執行緒 ─────────

    void Update()
    {
        ExhibitionLayoutData latest = null;
        while (inbox.TryDequeue(out var line))
        {
            if (line.IndexOf("exhibition_layout", StringComparison.Ordinal) < 0) continue;
            try
            {
                var msg = JsonUtility.FromJson<LayoutMsg>(line);
                if (msg.message_type == "exhibition_layout") latest = msg.exhibition_layout; // 每份都是完整狀態，只需要最後一份
            }
            catch (Exception e) { Debug.LogWarning("[ExhibitionRoom] 訊息解析失敗: " + e.Message); }
        }
        if (latest == null) return;

        int revision = latest.revision;
        applier.Apply(latest, missing =>
        {
            Send(new AppliedMsg { exhibition_applied = new Applied { device_id = deviceId, revision = revision, missing_textures = missing } });
            Debug.Log($"[ExhibitionRoom] 已套用設定 #{revision}" + (missing.Count > 0 ? "，缺少貼圖: " + string.Join(", ", missing) : ""));
        });
    }

    void OnDestroy()
    {
        stopping = true;
        tcp?.Close();
    }

    State BuildState()
    {
        var s = new State { device_id = deviceId, package = Application.identifier, app_version = Application.version };
        foreach (var kv in applier.Works)
        {
            var info = kv.Value.GetComponent<ExhibitWork>();
            s.works.Add(new WorkInfo
            {
                path = kv.Key,
                title = info != null ? info.title : "",
                artist = info != null ? info.artist : "",
                parts = kv.Value.Cast<Transform>()
                    .Where(t => t.name.StartsWith(ExhibitionLayoutApplier.BoardPrefix) || t.name.StartsWith(ExhibitionLayoutApplier.LabelPrefix))
                    .Select(t => t.name).ToList(),
                poses = applier.Origins(kv.Key),   // 場景原始狀態，後台存成錨點
            });
        }
        return s;
    }

    // ───────── 訊息格式 ─────────

    [Serializable] class IdentifyMsg { public string message_type = "identify"; public string device_id; }
    [Serializable] class HeartbeatMsg { public string message_type = "heartbeat"; public Heartbeat heartbeat; }
    [Serializable] class Heartbeat { public string device_id; }
    [Serializable] class StateMsg { public string message_type = "exhibition_state"; public State exhibition_state; }
    [Serializable] class State { public string device_id, package, app_version; public List<WorkInfo> works = new List<WorkInfo>(); }
    [Serializable] class WorkInfo { public string path, title, artist; public List<string> parts; public List<ExhibitionPose> poses; }
    [Serializable] class AppliedMsg { public string message_type = "exhibition_applied"; public Applied exhibition_applied; }
    [Serializable] class Applied { public string device_id; public int revision; public List<string> missing_textures; }
    [Serializable] class LayoutMsg { public string message_type; public ExhibitionLayoutData exhibition_layout; }
}
