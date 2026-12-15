using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;
using UnityEngine.Video;

// ───────── 後台 → Unity 的資料格式（對應 servers/exhibition_socket_server.js） ─────────

[Serializable]
public class ExhibitionLayoutData
{
    public int revision;
    public Vector3 position;                 // 展場位移（公尺，exhibition 自身座標軸）
    public Vector3 rotation;                 // 展場旋轉（度）
    public List<ExhibitionTargetData> targets = new List<ExhibitionTargetData>();
    public List<ExhibitionTextureData> textures = new List<ExhibitionTextureData>();
    public List<string> added = new List<string>();  // 後台新增的作品 "group2/作品J"（場景裡沒有，執行時才建立）
}

[Serializable]
public class ExhibitionTargetData
{
    public string path;                      // "group1/作品A"（整件）或 "group1/作品A/說明牌"（單一部件）
    public Vector3 position;                 // 位移（公尺）
    public Vector3 rotation;                 // 旋轉（度）
    public float scale = 1f;                 // 縮放倍率

    // 錨點：後台第一次調整這個項目時，Unity 場景裡它的原始狀態（由 catalog 回報、後台存起來）。
    // 有錨點時，微調以「當時的原始狀態」為準，之後場景裡的物件被移動、縮放也不影響最後的位置（等於記絕對座標）。
    public bool hasAnchor;
    public Vector3 anchorPosition;           // 當時的 localPosition
    public Quaternion anchorRotation;        // 當時的 localRotation
    public Vector3 anchorScale;              // 當時的 localScale（也是依圖片比例調整時的上限）
    public Vector3 anchorParentPosition;     // 當時父物件在展場（BackendOffset）座標系的位置
    public Quaternion anchorParentRotation;  // 當時父物件在展場座標系的旋轉
}

/// 場景裡某個項目的原始狀態，回報給後台當錨點（欄位名稱對應後台 layout 的 anchor）
[Serializable]
public class ExhibitionPose
{
    public string path;
    public Vector3 position;
    public Quaternion rotation;
    public Vector3 scale;
    public Vector3 parent_position;
    public Quaternion parent_rotation;
}

[Serializable]
public class ExhibitionTextureData
{
    public string work;                      // "group1/作品A"
    public string slot;                      // "board" = 展板, "label" = 說明牌
    public string file;                      // 貼圖資料夾裡的檔名
    public bool fit = true;                  // 依圖片比例調整板子
    public string video;                     // 影片檔名（選填，只有展板）；頭顯靠近才播放，平常顯示 file 的圖片
}

/// <summary>
/// 把後台送來的設定套到展場上。
///
/// 規則：所有數值都是「相對於原始狀態的微調」，每次收到的都是完整狀態，
/// 一律用「原始值 + 微調」重新計算，所以重複套用不會累加；沒列到的物件會回到原始狀態。
/// 有錨點的項目，原始值用的是錨點（後台開始調整那時的場景狀態），而不是現在場景裡的值。
///
/// 展場整體的微調不直接改 exhibition，而是在它底下插入一層 BackendOffset。
/// 因為 MRUKFloorCenterAligner 會在執行時設定 exhibition 的世界座標、並記錄搖桿調整的高度，
/// 兩邊改同一個 Transform 會互相覆蓋、高度也會重複累加。
/// </summary>
public class ExhibitionLayoutApplier : MonoBehaviour
{
    public const string BoardPrefix = "展板";
    public const string LabelPrefix = "說明牌";
    public const string PosterPrefix = "海報板";
    const string KeyVisual = "主視覺";

    class Target
    {
        public Transform t;
        public Vector3 pos, scale; public Quaternion rot;      // 場景原始的 local 值
        public Vector3 parentPos; public Quaternion parentRot; // 父物件原始狀態，在展場座標系
        public bool selfMoving;                                // 位置由自己的腳本控制（帶路立方體），後台不碰
    }

    class Override
    {
        public string file;
        public Material material;
        public readonly List<(Renderer renderer, Material original)> renderers = new List<(Renderer, Material)>();
        public readonly List<Behaviour> paused = new List<Behaviour>();          // 被後台貼圖取代的場景影片
        public string video;
        public readonly List<GameObject> videoObjects = new List<GameObject>();  // 後台影片（每個展板一個）
    }

    /// posts/N 底下的海報板：一律顯示 groupN/主視覺 展板的圖
    class Poster
    {
        public Renderer r;
        public string work;
        public Material original;
        public Vector3 scale;
    }

    const string VideoObjectName = "後台影片";

    readonly Dictionary<string, Target> targets = new Dictionary<string, Target>();
    readonly Dictionary<string, Transform> works = new Dictionary<string, Transform>();
    readonly Dictionary<string, Override> overrides = new Dictionary<string, Override>();   // "work|slot"
    readonly Dictionary<string, Vector2> fitted = new Dictionary<string, Vector2>();         // 部件路徑 → 依圖片比例調整後的寬高
    readonly Dictionary<string, Texture2D> textureCache = new Dictionary<string, Texture2D>();
    readonly HashSet<string> addedWorks = new HashSet<string>();
    readonly List<Poster> posters = new List<Poster>();
    readonly Dictionary<string, Vector3> anchoredSlots = new Dictionary<string, Vector3>();  // 有錨點的部件：依圖片比例調整時用錨點的大小
    static readonly Color BlankColor = new Color(0.92f, 0.92f, 0.92f, 1f);   // 新增作品還沒貼圖時的顏色
    Coroutine running;

    public Transform Pivot { get; private set; }
    public string TextureDir { get; private set; }
    public IReadOnlyDictionary<string, Transform> Works => works;

    public void Init(Transform exhibition, string textureDir)
    {
        // 資料夾由 App 自己建立，之後 adb push 進來的檔案 App 才一定讀得到
        TextureDir = textureDir;
        Directory.CreateDirectory(textureDir);

        var children = exhibition.Cast<Transform>().ToList();
        Pivot = new GameObject("BackendOffset").transform;
        Pivot.SetParent(exhibition, false);
        foreach (var c in children) c.SetParent(Pivot, false);

        foreach (Transform group in Pivot)
        {
            if (!group.name.StartsWith("group")) continue;
            foreach (Transform work in group)
            {
                var path = group.name + "/" + work.name;
                if (work.Find(BoardPrefix) == null || works.ContainsKey(path)) continue;
                works[path] = work;
                Register(path, work);
                foreach (Transform part in work) Register(path + "/" + part.name, part);
            }
        }

        // 場景裡的展板影片一律改成「頭顯靠近才播放」；沒有靜止圖的會自動擷取第一格
        foreach (var work in works.Values)
            foreach (Transform part in work)
            {
                // 學生 branch 若又放了內建 Cube 當板子，換成前後兩面貼圖都正的網格
                if (part.name.StartsWith(BoardPrefix) || part.name.StartsWith(LabelPrefix))
                    ExhibitBoardMesh.Fix(part.GetComponent<MeshFilter>());
                var video = part.GetComponent<VideoPlayer>();
                var r = part.GetComponent<Renderer>();
                if (video == null || r == null || !part.name.StartsWith(BoardPrefix) || part.GetComponent<ProximityVideo>() != null) continue;
                bool hasStill = r.sharedMaterial != null && r.sharedMaterial.HasProperty("_BaseMap") && r.sharedMaterial.GetTexture("_BaseMap") != null;
                part.gameObject.AddComponent<ProximityVideo>().Setup(video, r, !hasStill);
            }

        // 海報：posts/1、2、3 對應 group1、2、3 的主視覺
        var posts = Pivot.Find("posts");
        if (posts != null)
            foreach (Transform post in posts)
            {
                var work = "group" + post.name + "/" + KeyVisual;
                if (!works.ContainsKey(work)) continue;
                foreach (var r in post.GetComponentsInChildren<Renderer>(true))
                    if (r.name.StartsWith(PosterPrefix))
                        posters.Add(new Poster { r = r, work = work, original = r.sharedMaterial, scale = r.transform.localScale });
            }
        SyncPosters();
    }

    /// 海報跟主視覺展板用同一個材質（同一張圖），並依圖片比例縮在海報原本的框內。
    /// 主視覺還沒有圖時，海報維持場景原本的樣子。
    void SyncPosters()
    {
        foreach (var p in posters)
        {
            if (p.r == null) continue;
            var board = Parts(p.work, "board").Select(t => t.GetComponent<Renderer>()).FirstOrDefault();
            var mat = board != null ? board.sharedMaterial : null;
            var tex = mat != null && mat.HasProperty("_BaseMap") ? mat.GetTexture("_BaseMap") : null;
            if (tex == null)
            {
                p.r.sharedMaterial = p.original;
                p.r.transform.localScale = p.scale;
                continue;
            }
            p.r.sharedMaterial = mat;
            var ps = p.r.transform.parent.localScale;   // 海報的寬高比例放在父物件 posts/N 上
            var size = Fit(new Vector2(p.scale.x * ps.x, p.scale.y * ps.y), (float)tex.width / tex.height);
            p.r.transform.localScale = new Vector3(size.x / ps.x, size.y / ps.y, p.scale.z);
        }
    }

    void Register(string path, Transform t)
    {
        if (targets.ContainsKey(path)) return;
        // 只在場景還是原始狀態時呼叫（Init、新增作品），父物件此時還沒被後台移動
        var parent = t.parent;
        targets[path] = new Target
        {
            t = t, pos = t.localPosition, rot = t.localRotation, scale = t.localScale,
            parentPos = Pivot.InverseTransformPoint(parent.position),
            parentRot = Quaternion.Inverse(Pivot.rotation) * parent.rotation,
            selfMoving = t.GetComponent<CubeGuide>() != null,
        };
    }

    /// 作品（及其部件）的原始狀態，回報給後台當錨點
    public List<ExhibitionPose> Origins(string workPath) =>
        targets.Where(kv => kv.Key == workPath || kv.Key.StartsWith(workPath + "/"))
            .Select(kv => new ExhibitionPose
            {
                path = kv.Key, position = kv.Value.pos, rotation = kv.Value.rot, scale = kv.Value.scale,
                parent_position = kv.Value.parentPos, parent_rotation = kv.Value.parentRot,
            }).ToList();

    /// <summary>套用設定。onDone 參數：裝置上找不到或無法讀取的貼圖檔名。</summary>
    public void Apply(ExhibitionLayoutData layout, Action<List<string>> onDone)
    {
        if (running != null) StopCoroutine(running); // 有更新的設定就放棄舊的
        Pivot.localPosition = layout.position;
        Pivot.localRotation = Quaternion.Euler(layout.rotation);
        SyncAddedWorks(layout.added);
        anchoredSlots.Clear();
        foreach (var a in layout.targets)
            if (a.path != null && a.hasAnchor && a.anchorScale.x > 0f && a.anchorScale.y > 0f) anchoredSlots[a.path] = a.anchorScale;
        ApplyTransforms(layout);
        running = StartCoroutine(ApplyTextures(layout, onDone));
    }

    void ApplyTransforms(ExhibitionLayoutData layout)
    {
        var adjust = new Dictionary<string, ExhibitionTargetData>();
        foreach (var a in layout.targets) if (a.path != null) adjust[a.path] = a;

        foreach (var kv in targets)
        {
            var target = kv.Value;
            if (target.selfMoving) continue;   // 帶路途中收到設定時，不能把立方體拉回入口；要搬就搬整件作品
            adjust.TryGetValue(kv.Key, out var a);

            // 原始狀態：有錨點用錨點，沒有就用現在場景裡的值
            Vector3 pos = target.pos, scale = target.scale;
            Quaternion rot = target.rot, turn = Quaternion.identity;
            Vector3 shift = Vector3.zero;
            if (a != null && a.hasAnchor && ValidRotation(a.anchorRotation) && ValidRotation(a.anchorParentRotation))
            {
                pos = a.anchorPosition;
                rot = a.anchorRotation;
                if (a.anchorScale.x > 0f && a.anchorScale.y > 0f) scale = a.anchorScale;
                // 父物件從錨點那時到現在的變化（被別的 branch 移動、旋轉），反過來補回去。
                // 父物件自己也有錨點時，它的「原始狀態」是它的錨點（實際位置不受場景改動影響），不是場景裡的值
                var parentPos = target.parentPos;
                var parentRot = target.parentRot;
                int cut = kv.Key.LastIndexOf('/');
                if (cut > 0 && adjust.TryGetValue(kv.Key.Substring(0, cut), out var pa) && pa.hasAnchor
                    && ValidRotation(pa.anchorRotation) && ValidRotation(pa.anchorParentRotation))
                {
                    parentPos = pa.anchorParentPosition + pa.anchorParentRotation * pa.anchorPosition;
                    parentRot = pa.anchorParentRotation * pa.anchorRotation;
                }
                var inv = Quaternion.Inverse(parentRot);
                turn = inv * a.anchorParentRotation;
                shift = inv * (a.anchorParentPosition - parentPos);
            }
            if (fitted.TryGetValue(kv.Key, out var wh)) scale = new Vector3(wh.x, wh.y, scale.z);

            // 位移、旋轉都在錨點當時的父物件座標系裡做，再換算到現在的父物件
            target.t.localPosition = shift + turn * (pos + (a != null ? a.position : Vector3.zero));
            // 左乘：沿「群組」的座標軸旋轉，y 永遠是水平轉向，不受板子原本朝向影響
            target.t.localRotation = turn * (a != null ? Quaternion.Euler(a.rotation) * rot : rot);
            target.t.localScale = scale * (a != null && a.scale > 0f ? a.scale : 1f);
        }

        // 整件作品縮放時以展板為中心，不是以作品原點為中心：
        // 展板離原點很遠時（例如 group3/作品D 差 6.6 公尺），照原點放大會把板子推到牆後。
        foreach (var kv in works)
        {
            if (!adjust.TryGetValue(kv.Key, out var a) || a.scale <= 0f || a.scale == 1f) continue;
            var work = targets[kv.Key].t;
            var board = work.Find(BoardPrefix);
            if (board == null) continue;
            var offset = Vector3.Scale(work.localScale / a.scale, board.localPosition);   // 沒縮放時，展板離作品原點多遠
            work.localPosition += work.localRotation * offset * (1f - a.scale);
        }
    }

    static bool ValidRotation(Quaternion q) => q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w > 0.5f;

    // ───────── 後台新增的作品 ─────────
    //
    // 場景裡每組的作品件數是固定的；後台可以再加，這裡在執行時建出一組空白的展板 + 說明牌。
    // 網格、材質照抄同組一件原有作品；位置與大小是固定值（不受場景改動影響，後台的微調才記得住），再交給後台貼圖、移動。
    // 只存在於連上後台的時候，不會寫回場景。

    void SyncAddedWorks(List<string> wanted)
    {
        var want = new HashSet<string>(wanted ?? new List<string>());
        foreach (var path in addedWorks.Where(p => !want.Contains(p)).ToList()) RemoveAddedWork(path);
        foreach (var path in want)
            if (!works.ContainsKey(path)) CreateAddedWork(path);   // 場景裡已經有同名作品就用場景的
    }

    void CreateAddedWork(string path)
    {
        var names = path.Split('/');
        var group = names.Length == 2 ? Pivot.Find(names[0]) : null;
        var siblings = works.Keys.Where(p => p.StartsWith(names[0] + "/") && !addedWorks.Contains(p)).ToList();
        if (group == null || siblings.Count == 0 || string.IsNullOrWhiteSpace(names[1]))
        {
            Debug.LogWarning($"[ExhibitionRoom] 無法新增作品 {path}：找不到組別或同組沒有可參考的作品");
            return;
        }
        var template = siblings.FirstOrDefault(p => targets.ContainsKey(p + "/" + LabelPrefix)) ?? siblings[0];

        var work = new GameObject(names[1]).transform;
        work.gameObject.layer = group.gameObject.layer;
        work.SetParent(group, false);
        // 固定在展場座標（不是組別座標）：就算 branch 移動了組別物件，新增作品也不會跟著跑
        work.localPosition = group.InverseTransformPoint(Pivot.TransformPoint(AddedSpawn));
        work.localRotation = Quaternion.Inverse(group.rotation) * Pivot.rotation;
        foreach (var (prefix, pos, size) in new[] { (BoardPrefix, Vector3.zero, AddedBoardSize), (LabelPrefix, AddedLabelOffset, AddedLabelSize) })
            if (targets.TryGetValue(template + "/" + prefix, out var part)) CopyPart(part, work, prefix, pos, size);

        addedWorks.Add(path);
        works[path] = work;
        Register(path, work);
        foreach (Transform part in work) Register(path + "/" + part.name, part);
        Debug.Log($"[ExhibitionRoom] 新增作品 {path}（外觀參考 {template}）");
    }

    // 新作品出現的位置與大小。後台存的是「相對這裡的微調」，所以必須是固定值，
    // 不能從場景裡其他作品算出來：別的 branch 移動作品時，新增作品才不會跟著跑。
    static readonly Vector3 AddedSpawn = new Vector3(-0.24f, 1.48f, 0.31f);   // 展場座標，展區中央附近（= 目前組別座標的 (0, 1.8, -3)）
    static readonly Vector2 AddedBoardSize = new Vector2(1.6f, 1.6f);
    static readonly Vector2 AddedLabelSize = new Vector2(0.6f, 0.8f);
    static readonly Vector3 AddedLabelOffset = new Vector3(-1.25f, -0.4f, 0f);

    static void CopyPart(Target src, Transform work, string name, Vector3 position, Vector2 size)
    {
        var mesh = src.t.GetComponent<MeshFilter>();
        var renderer = src.t.GetComponent<Renderer>();
        if (mesh == null || renderer == null) return;

        var go = new GameObject(name) { layer = src.t.gameObject.layer };
        var t = go.transform;
        t.SetParent(work, false);
        t.localPosition = position;
        t.localScale = new Vector3(size.x, size.y, src.scale.z);   // 厚度照抄
        go.AddComponent<MeshFilter>().sharedMesh = mesh.sharedMesh;
        var r = go.AddComponent<MeshRenderer>();
        r.shadowCastingMode = renderer.shadowCastingMode;
        r.receiveShadows = renderer.receiveShadows;
        var material = new Material(renderer.sharedMaterial) { name = "後台新增_" + name };
        material.SetTexture("_BaseMap", null);
        material.SetColor("_BaseColor", BlankColor);
        r.sharedMaterial = material;
    }

    void RemoveAddedWork(string path)
    {
        Restore(path + "|board");
        Restore(path + "|label");
        if (works.TryGetValue(path, out var work) && work != null)
        {
            foreach (var r in work.GetComponentsInChildren<Renderer>()) Destroy(r.sharedMaterial);   // CopyPart 建的空白材質
            Destroy(work.gameObject);
        }
        works.Remove(path);
        addedWorks.Remove(path);
        foreach (var key in targets.Keys.Where(k => k == path || k.StartsWith(path + "/")).ToList())
        {
            targets.Remove(key);
            fitted.Remove(key);
        }
        Debug.Log($"[ExhibitionRoom] 移除後台新增的作品 {path}");
    }

    IEnumerator ApplyTextures(ExhibitionLayoutData layout, Action<List<string>> onDone)
    {
        var missing = new List<string>();
        var wanted = new Dictionary<string, ExhibitionTextureData>();
        foreach (var t in layout.textures)
            if (t.work != null && works.ContainsKey(t.work) && !string.IsNullOrEmpty(t.file)) wanted[t.work + "|" + t.slot] = t;

        foreach (var key in overrides.Keys.Where(k => !wanted.ContainsKey(k)).ToList()) Restore(key);

        fitted.Clear();
        foreach (var kv in wanted)
        {
            var tex = LoadTexture(kv.Value.file, out bool loadedNow);
            if (tex == null)
            {
                if (!missing.Contains(kv.Value.file)) missing.Add(kv.Value.file);
                Restore(kv.Key);
                continue;
            }
            string videoPath = null;
            if (kv.Value.slot == "board" && !string.IsNullOrEmpty(kv.Value.video))
            {
                videoPath = VideoPath(kv.Value.video);
                if (videoPath == null && !missing.Contains(kv.Value.video)) missing.Add(kv.Value.video);   // 沒影片也照樣顯示圖片
            }
            SetTexture(kv.Key, kv.Value, tex, videoPath);
            if (loadedNow) yield return null; // 解碼大圖會卡一下，一幀最多解一張
        }

        ApplyTransforms(layout); // 圖片比例可能改變板子大小，再算一次
        FreeUnusedTextures(wanted.Values.Select(t => t.file));
        running = null;
        onDone?.Invoke(missing);
    }

    IEnumerable<Transform> Parts(string workPath, string slot)
    {
        var prefix = slot == "label" ? LabelPrefix : BoardPrefix;
        return works[workPath].Cast<Transform>().Where(t => t.name.StartsWith(prefix) && t.GetComponent<Renderer>() != null);
    }

    void SetTexture(string key, ExhibitionTextureData data, Texture2D tex, string videoPath)
    {
        if (!overrides.TryGetValue(key, out var o))
        {
            o = new Override();
            foreach (var part in Parts(data.work, data.slot))
            {
                var r = part.GetComponent<Renderer>();
                if (o.material == null) o.material = new Material(r.sharedMaterial);
                o.renderers.Add((r, r.sharedMaterial));
                r.sharedMaterial = o.material;

                // 場景原本的影片、輪播先停掉（先停 ProximityVideo，它會清掉蓋在貼圖上的影片畫面）
                foreach (var b in new Behaviour[] { part.GetComponent<ProximityVideo>(), part.GetComponent<VideoPlayer>(), part.GetComponent<ArtworkSlideshow>() })
                    if (b != null && b.enabled) { b.enabled = false; o.paused.Add(b); }
                r.SetPropertyBlock(null);
            }
            if (o.renderers.Count == 0) return;
            overrides[key] = o;
        }

        o.file = data.file;
        o.material.SetTexture("_BaseMap", tex);
        o.material.SetColor("_BaseColor", Color.white);
        SetVideo(o, videoPath);
        SyncPosters();

        if (!data.fit) return;
        foreach (var (r, _) in o.renderers)
        {
            var path = data.work + "/" + r.transform.name;
            var slot = anchoredSlots.TryGetValue(path, out var anchored) ? anchored : targets[path].scale;
            fitted[path] = Fit(slot, (float)tex.width / tex.height);
        }
    }

    /// 在原本的寬高內，縮放成指定比例
    static Vector2 Fit(Vector2 slot, float aspect) =>
        aspect > slot.x / slot.y ? new Vector2(slot.x, slot.x / aspect) : new Vector2(slot.y * aspect, slot.y);

    void Restore(string key)
    {
        if (!overrides.TryGetValue(key, out var o)) return;
        foreach (var (r, original) in o.renderers) if (r != null) r.sharedMaterial = original;
        SetVideo(o, null);
        for (int i = o.paused.Count - 1; i >= 0; i--)   // 反過來：先開 VideoPlayer，再開 ProximityVideo
            if (o.paused[i] != null) o.paused[i].enabled = true;
        overrides.Remove(key);
        SyncPosters();   // 先讓海報換回來，再刪材質，海報才不會指到已刪除的材質
        Destroy(o.material);
    }

    /// 後台影片：每個展板底下一個子物件，放 VideoPlayer + 3D 音源 + ProximityVideo。
    /// 影片比例沿用圖片（板子大小依圖片決定），所以圖片最好用影片裡的一格。
    void SetVideo(Override o, string videoPath)
    {
        if (o.video == videoPath) return;
        foreach (var go in o.videoObjects)
            if (go != null)
            {
                go.SetActive(false);   // 立刻停：Destroy 要到這一幀結束才執行，晚清的 property block 會蓋掉場景影片的靜止畫面
                Destroy(go);
            }
        o.videoObjects.Clear();
        o.video = videoPath;
        if (videoPath == null) return;

        foreach (var (r, _) in o.renderers)
        {
            var go = new GameObject(VideoObjectName);
            go.transform.SetParent(r.transform, false);
            var audio = go.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;                    // 聲音從作品的位置傳出來
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 1f;
            audio.maxDistance = 4f;
            var vp = go.AddComponent<VideoPlayer>();
            vp.playOnAwake = false;
            vp.source = VideoSource.Url;
            vp.url = videoPath;
            vp.isLooping = true;
            vp.audioOutputMode = VideoAudioOutputMode.AudioSource;
            vp.controlledAudioTrackCount = 1;
            vp.EnableAudioTrack(0, true);
            vp.SetTargetAudioSource(0, audio);
            go.AddComponent<ProximityVideo>().Setup(vp, r, false);   // 靜止時顯示後台上傳的圖片
            o.videoObjects.Add(go);
        }
    }

    string VideoPath(string file)
    {
        if (Path.GetFileName(file) != file) return null;   // 只接受純檔名
        var path = Path.Combine(TextureDir, file);
        return File.Exists(path) ? path : null;
    }

    Texture2D LoadTexture(string file, out bool loadedNow)
    {
        loadedNow = false;
        if (textureCache.TryGetValue(file, out var cached)) return cached;
        if (Path.GetFileName(file) != file) return null; // 只接受純檔名

        var path = Path.Combine(TextureDir, file);
        if (!File.Exists(path)) return null;
        try
        {
            var tex = new Texture2D(2, 2, TextureFormat.RGBA32, true) { wrapMode = TextureWrapMode.Clamp, anisoLevel = 4, name = file };
            loadedNow = true;
            if (!tex.LoadImage(File.ReadAllBytes(path), true)) { Destroy(tex); return null; }
            return textureCache[file] = tex;
        }
        catch (Exception e)
        {
            Debug.LogWarning($"[ExhibitionRoom] 讀取貼圖失敗 {path}: {e.Message}");
            return null;
        }
    }

    void FreeUnusedTextures(IEnumerable<string> inUse)
    {
        var keep = new HashSet<string>(inUse);
        foreach (var file in textureCache.Keys.Where(f => !keep.Contains(f)).ToList())
        {
            Destroy(textureCache[file]);
            textureCache.Remove(file);
        }
    }
}
