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
/// 規則：所有數值都是「相對於場景原始狀態的微調」，每次收到的都是完整狀態，
/// 一律用「原始值 + 微調」重新計算，所以重複套用不會累加；沒列到的物件會回到原始狀態。
///
/// 展場整體的微調不直接改 exhibition，而是在它底下插入一層 BackendOffset。
/// 因為 MRUKFloorCenterAligner 會在執行時設定 exhibition 的世界座標、並記錄搖桿調整的高度，
/// 兩邊改同一個 Transform 會互相覆蓋、高度也會重複累加。
/// </summary>
public class ExhibitionLayoutApplier : MonoBehaviour
{
    public const string BoardPrefix = "展板";
    public const string LabelPrefix = "說明牌";

    class Target { public Transform t; public Vector3 pos, scale; public Quaternion rot; }

    class Override
    {
        public string file;
        public Material material;
        public readonly List<(Renderer renderer, Material original)> renderers = new List<(Renderer, Material)>();
        public readonly List<Behaviour> paused = new List<Behaviour>();          // 被後台貼圖取代的場景影片
        public string video;
        public readonly List<GameObject> videoObjects = new List<GameObject>();  // 後台影片（每個展板一個）
    }

    const string VideoObjectName = "後台影片";

    readonly Dictionary<string, Target> targets = new Dictionary<string, Target>();
    readonly Dictionary<string, Transform> works = new Dictionary<string, Transform>();
    readonly Dictionary<string, Override> overrides = new Dictionary<string, Override>();   // "work|slot"
    readonly Dictionary<string, Vector2> fitted = new Dictionary<string, Vector2>();         // 部件路徑 → 依圖片比例調整後的寬高
    readonly Dictionary<string, Texture2D> textureCache = new Dictionary<string, Texture2D>();
    readonly HashSet<string> addedWorks = new HashSet<string>();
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
                var video = part.GetComponent<VideoPlayer>();
                var r = part.GetComponent<Renderer>();
                if (video == null || r == null || !part.name.StartsWith(BoardPrefix) || part.GetComponent<ProximityVideo>() != null) continue;
                bool hasStill = r.sharedMaterial != null && r.sharedMaterial.HasProperty("_BaseMap") && r.sharedMaterial.GetTexture("_BaseMap") != null;
                part.gameObject.AddComponent<ProximityVideo>().Setup(video, r, !hasStill);
            }
    }

    void Register(string path, Transform t)
    {
        if (!targets.ContainsKey(path))
            targets[path] = new Target { t = t, pos = t.localPosition, rot = t.localRotation, scale = t.localScale };
    }

    /// <summary>套用設定。onDone 參數：裝置上找不到或無法讀取的貼圖檔名。</summary>
    public void Apply(ExhibitionLayoutData layout, Action<List<string>> onDone)
    {
        if (running != null) StopCoroutine(running); // 有更新的設定就放棄舊的
        Pivot.localPosition = layout.position;
        Pivot.localRotation = Quaternion.Euler(layout.rotation);
        SyncAddedWorks(layout.added);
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
            adjust.TryGetValue(kv.Key, out var a);
            var scale = target.scale;
            if (fitted.TryGetValue(kv.Key, out var wh)) scale = new Vector3(wh.x, wh.y, scale.z);

            target.t.localPosition = target.pos + (a != null ? a.position : Vector3.zero);
            // 左乘：沿「群組」的座標軸旋轉，y 永遠是水平轉向，不受板子原本朝向影響
            target.t.localRotation = a != null ? Quaternion.Euler(a.rotation) * target.rot : target.rot;
            target.t.localScale = scale * (a != null && a.scale > 0f ? a.scale : 1f);
        }
    }

    // ───────── 後台新增的作品 ─────────
    //
    // 場景裡每組的作品件數是固定的；後台可以再加，這裡在執行時建出一組空白的展板 + 說明牌。
    // 外觀（網格、材質、大小、說明牌相對位置）照抄同組一件原有作品，再交給後台貼圖、移動。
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
        var original = targets[template];
        work.localPosition = SpawnPosition(siblings);
        work.localRotation = original.rot;
        work.localScale = original.scale;
        foreach (var prefix in new[] { BoardPrefix, LabelPrefix })
            if (targets.TryGetValue(template + "/" + prefix, out var part)) CopyPart(part, work, prefix);

        addedWorks.Add(path);
        works[path] = work;
        Register(path, work);
        foreach (Transform part in work) Register(path + "/" + part.name, part);
        Debug.Log($"[ExhibitionRoom] 新增作品 {path}（外觀參考 {template}）");
    }

    /// 新作品出現的位置：同組原有作品的中心（展區中央），之後由後台移動。
    /// 後台存的是「相對這個位置的微調」，所以同一個路徑每次都必須算出同一個點。
    Vector3 SpawnPosition(List<string> siblings)
    {
        var sum = Vector3.zero;
        foreach (var p in siblings) sum += targets[p].pos;
        return sum / siblings.Count;
    }

    static void CopyPart(Target src, Transform work, string name)
    {
        var mesh = src.t.GetComponent<MeshFilter>();
        var renderer = src.t.GetComponent<Renderer>();
        if (mesh == null || renderer == null) return;

        var go = new GameObject(name) { layer = src.t.gameObject.layer };
        var t = go.transform;
        t.SetParent(work, false);
        t.localPosition = src.pos;     // 用原始值：參考作品可能已經被後台移動或依圖片比例縮放過
        t.localRotation = src.rot;
        t.localScale = src.scale;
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

                // 場景原本的影片先停掉（先停 ProximityVideo，它會清掉蓋在貼圖上的影片畫面）
                foreach (var b in new Behaviour[] { part.GetComponent<ProximityVideo>(), part.GetComponent<VideoPlayer>() })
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

        if (!data.fit) return;
        foreach (var (r, _) in o.renderers)
        {
            var path = data.work + "/" + r.transform.name;
            fitted[path] = Fit(targets[path].scale, (float)tex.width / tex.height);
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
        Destroy(o.material);
        overrides.Remove(key);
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
