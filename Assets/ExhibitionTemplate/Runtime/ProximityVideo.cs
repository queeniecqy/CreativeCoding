using UnityEngine;
using UnityEngine.Video;

/// <summary>
/// 展板上的影片平常靜止，頭顯走到作品 startDistance 公尺內才播放，離開 stopDistance 後停止。
///
/// 靜止時顯示：材質本身的圖（後台上傳的圖片），或材質沒有圖時自動擷取影片第一格。
/// 播放時用 MaterialPropertyBlock 把 _BaseMap 換成影片畫面，不改材質，所以後台換貼圖不受影響。
/// 停止時釋放解碼器與影片畫面的記憶體（Quest 同時能解碼的影片數量有限）。
///
/// 不用手動掛：ExhibitionLayoutApplier 啟動時會掛到場景裡所有展板的 VideoPlayer，
/// 後台上傳的影片也會自動掛上。
/// </summary>
public class ProximityVideo : MonoBehaviour
{
    public float startDistance = 2f;    // 公尺
    public float stopDistance = 2.2f;   // 比開始距離大一點，站在邊界上才不會一直開開關關
    const float CheckInterval = 0.2f;
    const string Property = "_BaseMap";

    VideoPlayer player;
    Renderer target;
    bool capturePoster;

    RenderTexture frame, poster;
    MaterialPropertyBlock block;
    MaterialPropertyBlock Block => block ??= new MaterialPropertyBlock();
    enum Mode { Idle, Capturing, Playing }
    Mode mode;
    bool near, firstFrameShown;
    float nextCheck;

    static ProximityVideo capturing;   // 一次只擷取一支，避免開場同時開一堆解碼器
    static Transform head;

    /// <param name="capture">材質沒有圖時設 true：先擷取影片第一格當靜止畫面</param>
    public void Setup(VideoPlayer videoPlayer, Renderer renderer, bool capture)
    {
        player = videoPlayer;
        target = renderer;
        capturePoster = capture;
        if (isActiveAndEnabled) { OnDisable(); OnEnable(); }
    }

    void OnEnable()
    {
        if (player == null || target == null) return;
        player.playOnAwake = false;
        player.Stop();
        player.renderMode = VideoRenderMode.RenderTexture;
        player.targetTexture = null;
        player.prepareCompleted += OnPrepared;
        player.frameReady += OnFrameReady;
        player.errorReceived += OnError;
        mode = Mode.Idle;
        near = false;
        ShowStill();
    }

    void OnDisable()
    {
        if (player == null) return;
        player.prepareCompleted -= OnPrepared;
        player.frameReady -= OnFrameReady;
        player.errorReceived -= OnError;
        StopVideo();
        if (target != null) target.SetPropertyBlock(null);
    }

    void OnDestroy()
    {
        if (poster != null) Destroy(poster);
    }

    void Update()
    {
        if (player == null || target == null) return;

        // 播放器被別的腳本關掉（例如作品F 的即時鐵皮取代了影片）：不要碰它，也把擷取的順位讓出來，
        // 否則停用的播放器永遠不會回應，其他影片的靜止畫面會一直等不到。
        if (!player.isActiveAndEnabled)
        {
            if (mode != Mode.Idle) StopVideo();
            near = false;
            return;
        }

        // 沒有圖可顯示時，輪到自己就擷取第一格
        if (capturePoster && poster == null && mode == Mode.Idle && capturing == null)
        {
            capturing = this;
            mode = Mode.Capturing;
            player.Prepare();
        }

        if (Time.unscaledTime < nextCheck) return;
        nextCheck = Time.unscaledTime + CheckInterval;
        var h = Head();
        if (h == null) return;

        float d = Distance(h.position);
        if (!near && d <= startDistance)
        {
            near = true;
            if (mode == Mode.Idle) { mode = Mode.Playing; player.Prepare(); }
            else if (mode == Mode.Capturing) mode = Mode.Playing;   // 擷取到一半剛好走近：直接播
        }
        else if (near && d > stopDistance)
        {
            near = false;
            if (mode == Mode.Playing) StopVideo();
        }
    }

    /// 頭到板子表面最近一點的距離（板子再大、再斜都準）
    float Distance(Vector3 p)
    {
        var t = target.transform;
        var closest = t.TransformPoint(target.localBounds.ClosestPoint(t.InverseTransformPoint(p)));
        return Vector3.Distance(p, closest);
    }

    static Transform Head()
    {
        if (head != null && head.gameObject.activeInHierarchy) return head;
        var eye = GameObject.Find("CenterEyeAnchor");   // Meta XR Camera Rig
        head = eye != null ? eye.transform : Camera.main != null ? Camera.main.transform : null;
        return head;
    }

    void OnPrepared(VideoPlayer vp)
    {
        int w = (int)vp.width, h = (int)vp.height;
        if (w <= 0 || h <= 0) { OnError(vp, "影片沒有畫面"); return; }
        if (frame == null || frame.width != w || frame.height != h)
        {
            ReleaseFrame();
            frame = new RenderTexture(w, h, 0, RenderTextureFormat.ARGB32) { name = "影片畫面" };
        }
        vp.targetTexture = frame;
        firstFrameShown = false;
        vp.sendFrameReadyEvents = true;   // 只等第一格，之後關掉省 CPU
        vp.Play();
    }

    void OnFrameReady(VideoPlayer vp, long index)
    {
        if (firstFrameShown) return;
        firstFrameShown = true;
        vp.sendFrameReadyEvents = false;

        if (capturePoster && poster == null)
        {
            poster = new RenderTexture(frame.width, frame.height, 0, RenderTextureFormat.ARGB32) { name = "影片靜止畫面" };
            Graphics.Blit(frame, poster);
            if (capturing == this) capturing = null;
        }
        if (mode == Mode.Capturing) { StopVideo(); return; }   // 只是來擷取的

        Block.SetTexture(Property, frame);   // 第一格出來才換，避免閃一下黑畫面
        target.SetPropertyBlock(Block);
    }

    void OnError(VideoPlayer vp, string message)
    {
        Debug.LogWarning($"[ProximityVideo] {name} 影片無法播放：{message}");
        capturePoster = false;   // 不要一直重試
        StopVideo();
    }

    void StopVideo()
    {
        if (capturing == this) capturing = null;
        if (player != null)
        {
            player.sendFrameReadyEvents = false;
            player.Stop();
            player.targetTexture = null;
        }
        ReleaseFrame();
        mode = Mode.Idle;
        ShowStill();
    }

    void ShowStill()
    {
        if (target == null) return;
        if (poster != null)
        {
            Block.SetTexture(Property, poster);
            target.SetPropertyBlock(Block);
        }
        else target.SetPropertyBlock(null);   // 顯示材質本身的圖
    }

    void ReleaseFrame()
    {
        if (frame == null) return;
        frame.Release();
        Destroy(frame);
        frame = null;
    }
}
