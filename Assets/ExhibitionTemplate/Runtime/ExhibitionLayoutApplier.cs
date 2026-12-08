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
        public readonly List<VideoPlayer> pausedVideos = new List<VideoPlayer>();
    }

    readonly Dictionary<string, Target> targets = new Dictionary<string, Target>();
    readonly Dictionary<string, Transform> works = new Dictionary<string, Transform>();
    readonly Dictionary<string, Override> overrides = new Dictionary<string, Override>();   // "work|slot"
    readonly Dictionary<string, Vector2> fitted = new Dictionary<string, Vector2>();         // 部件路徑 → 依圖片比例調整後的寬高
    readonly Dictionary<string, Texture2D> textureCache = new Dictionary<string, Texture2D>();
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
            SetTexture(kv.Key, kv.Value, tex);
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

    void SetTexture(string key, ExhibitionTextureData data, Texture2D tex)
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

                var video = part.GetComponent<VideoPlayer>();
                if (video != null && video.enabled)
                {
                    video.enabled = false;
                    r.SetPropertyBlock(null); // 影片會透過 property block 蓋掉貼圖
                    o.pausedVideos.Add(video);
                }
            }
            if (o.renderers.Count == 0) return;
            overrides[key] = o;
        }

        o.file = data.file;
        o.material.SetTexture("_BaseMap", tex);
        o.material.SetColor("_BaseColor", Color.white);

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
        foreach (var v in o.pausedVideos) if (v != null) v.enabled = true;
        Destroy(o.material);
        overrides.Remove(key);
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
