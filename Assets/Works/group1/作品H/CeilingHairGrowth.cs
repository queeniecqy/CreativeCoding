using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Video;

/// <summary>
/// 作品H：在天花板上長出會蔓延、再被消蝕的絨毛，靠近其他作品的地方會漸漸染上那件作品的顏色。
///
/// 掛在 group1/作品H 上。Play 時會在子物件「展板」朝下的那一面產生絨毛，並把展板本身隱藏，
/// 在 MR（Passthrough）裡沒有絨毛的地方就是真實的天花板。
/// 要讓絨毛貼合真實天花板：把「展板」移到實際天花板的高度，並放大到想覆蓋的範圍。
///
/// 絨毛由好幾個「菌落」構成：每個菌落從一個點往外長，過一段時間後從中心開始消蝕，
/// 消失之後再於別處誕生新的菌落，展覽期間一直循環。
///
/// 染色：自動找同一組裡有內容（圖片／輪播／影片）的作品，每隔一段時間讀取展板畫面的平均色，
/// 越靠近那件作品的天花板，絨毛越接近它的顏色。影片作品的顏色會跟著畫面變化。
///
/// 效能：一個 mesh、一次 draw call。CPU 每幀算一張小小的生長貼圖，GPU 只畫絨毛。
/// 太卡就降低「層數」，或在材質上降低密度。
/// </summary>
[DisallowMultipleComponent]
public class CeilingHairGrowth : MonoBehaviour
{
    [Header("材質與生長表面")]
    public Material hairMaterial;
    [Tooltip("絨毛長在這個物件朝 +Z 的那一面。留空會自動找子物件「展板」")]
    public Transform surface;
    [Tooltip("Play 時隱藏展板本身，讓沒有絨毛的地方露出真實天花板")]
    public bool hideSurface = true;

    [Header("品質（影響效能）")]
    [Tooltip("殼層數量：越多越細緻，也越吃 GPU")]
    [Range(4, 32)] public int shellCount = 14;
    [Tooltip("生長貼圖解析度：越高，蔓延的邊界越細")]
    [Range(16, 160)] public int fieldResolution = 96;

    [Header("蔓延與消蝕")]
    [Tooltip("同時存在的菌落上限（天花板越大可以越多）")]
    [Range(1, 12)] public int maxColonies = 6;
    [Tooltip("絨毛往外蔓延的速度（公尺/秒）")]
    public float spreadSpeed = 0.05f;
    [Tooltip("菌落誕生後幾秒開始消蝕")]
    public float erodeDelay = 35f;
    [Tooltip("消蝕往外吃的速度（公尺/秒）")]
    public float erodeSpeed = 0.06f;
    [Tooltip("每個菌落最大半徑的範圍（公尺）")]
    public Vector2 colonyRadius = new Vector2(0.8f, 2.2f);
    [Tooltip("新菌落出現的間隔（秒）")]
    public Vector2 spawnInterval = new Vector2(4f, 10f);
    [Tooltip("前緣的柔和程度（公尺）")]
    public float frontSoftness = 0.15f;
    [Tooltip("邊界的不規則程度（公尺）")]
    public float edgeNoise = 0.35f;
    [Tooltip("預覽用時間倍速，展覽時請設回 1")]
    [Range(0.1f, 10f)] public float timeScale = 1f;

    [Header("吸收附近作品的顏色")]
    public bool absorbNearbyColors = true;
    [Tooltip("離作品多遠以內會被染色（公尺，水平距離）")]
    public float influenceRadius = 2.5f;
    [Tooltip("漸變曲線：越大，顏色越集中在作品旁邊")]
    [Range(0.5f, 4f)] public float influenceFalloff = 1.5f;
    [Tooltip("多久重新讀一次作品的顏色（秒）")]
    public float sampleInterval = 1f;
    [Tooltip("顏色變化的平滑時間（秒）")]
    public float colorSmoothing = 2f;
    [Tooltip("讓吸收到的顏色更鮮豔一點")]
    [Range(0.5f, 2.5f)] public float saturationBoost = 1.4f;
    [Tooltip("染色貼圖解析度（漸變很平滑，不需要高）")]
    [Range(8, 64)] public int tintResolution = 32;

    class Colony
    {
        public Vector2 origin;
        public float birth;
        public float radius;
        public bool alive;
        public float[] growNoise;  // 每格預先算好的邊界雜訊（菌落存活期間不變）
        public float[] erodeNoise;
    }

    class ColorSource
    {
        public string label;
        public Renderer renderer;
        public VideoPlayer video;
        public Rect footprint;      // 展板在天花板平面上的水平投影（公尺，平面座標）
        public float[] weights;     // 每個染色格受這件作品影響的程度
        public RenderTexture rt;
        public bool hasColor;
        public bool pending;
        public Color target;
        public Color current;
    }

    Colony[] colonies;
    Vector2 surfaceSize;
    float hairTime;
    float nextSpawn;
    Renderer surfaceRenderer;
    MeshRenderer furRenderer;
    MaterialPropertyBlock props;
    MaterialPropertyBlock readProps;
    Mesh mesh;
    Texture2D field;
    Color32[] fieldPixels;
    Vector2[] cellPos; // 每格中心的平面座標（公尺）

    readonly List<ColorSource> sources = new List<ColorSource>();
    Texture2D tint;
    Color32[] tintPixels;
    float nextSample;

    static readonly int IdFieldTex = Shader.PropertyToID("_FieldTex");
    static readonly int IdTintTex = Shader.PropertyToID("_TintTex");
    static readonly int IdBaseMap = Shader.PropertyToID("_BaseMap");
    static readonly int IdMainTex = Shader.PropertyToID("_MainTex");
    static readonly int IdBaseColor = Shader.PropertyToID("_BaseColor");

#if UNITY_EDITOR
    void Reset()
    {
        hairMaterial = UnityEditor.AssetDatabase.LoadAssetAtPath<Material>("Assets/Works/group1/作品H/CeilingHair.mat");
        surface = transform.Find("展板");
    }
#endif

    void Start()
    {
        if (surface == null) surface = transform.Find("展板");
        if (surface == null || hairMaterial == null)
        {
            Debug.LogError("[作品H] 找不到生長表面（展板）或絨毛材質，請在 Inspector 指定。", this);
            enabled = false;
            return;
        }

        surfaceSize = new Vector2(surface.TransformVector(Vector3.right).magnitude,
                                  surface.TransformVector(Vector3.up).magnitude);

        surfaceRenderer = surface.GetComponent<Renderer>();
        if (hideSurface && surfaceRenderer != null) surfaceRenderer.enabled = false;

        var go = new GameObject("Fur (auto)");
        go.transform.SetParent(transform, false);
        go.transform.position = surface.position;
        go.transform.rotation = Quaternion.identity;

        mesh = BuildShellMesh(go.transform);
        go.AddComponent<MeshFilter>().sharedMesh = mesh;
        furRenderer = go.AddComponent<MeshRenderer>();
        furRenderer.sharedMaterial = hairMaterial;
        furRenderer.shadowCastingMode = ShadowCastingMode.Off;
        furRenderer.receiveShadows = false;
        furRenderer.lightProbeUsage = LightProbeUsage.Off;
        furRenderer.reflectionProbeUsage = ReflectionProbeUsage.Off;

        BuildField();
        BuildTint();
        props = new MaterialPropertyBlock();
        readProps = new MaterialPropertyBlock();
        furRenderer.GetPropertyBlock(props);
        props.SetTexture(IdFieldTex, field);
        props.SetTexture(IdTintTex, tint);
        furRenderer.SetPropertyBlock(props);

        colonies = new Colony[maxColonies];
        for (int i = 0; i < colonies.Length; i++) colonies[i] = new Colony();

        // 一開始就先有幾個長到一半的菌落，觀眾進來不會看到空的天花板
        hairTime = 0f;
        Spawn(-Random.Range(20f, 30f));
        Spawn(-Random.Range(10f, 20f));
        Spawn(-Random.Range(0f, 8f));
        nextSpawn = Random.Range(spawnInterval.x, spawnInterval.y);

        if (absorbNearbyColors) FindColorSources();
    }

    void Update()
    {
        hairTime += Time.deltaTime * timeScale;

        foreach (var c in colonies)
            if (c.alive && hairTime - c.birth > Lifetime(c.radius))
                c.alive = false;

        if (hairTime >= nextSpawn)
        {
            Spawn(hairTime);
            nextSpawn = hairTime + Random.Range(spawnInterval.x, spawnInterval.y);
        }

        UpdateField();

        if (absorbNearbyColors && sources.Count > 0)
        {
            if (Time.time >= nextSample)
            {
                nextSample = Time.time + sampleInterval;
                foreach (var s in sources) RequestColor(s);
            }
            UpdateTint();
        }
    }

    void OnDisable()
    {
        // 換組別或停用時把展板恢復，不影響編輯
        if (surfaceRenderer != null) surfaceRenderer.enabled = true;
    }

    void OnEnable()
    {
        if (hideSurface && surfaceRenderer != null) surfaceRenderer.enabled = false;
    }

    // ───────── 菌落 ─────────

    float Lifetime(float radius)
    {
        return erodeDelay + (radius + edgeNoise + frontSoftness * 2f + 0.3f) / Mathf.Max(0.001f, erodeSpeed);
    }

    void Spawn(float birth)
    {
        foreach (var c in colonies)
        {
            if (c.alive) continue;
            const float margin = 0.3f;
            float hx = Mathf.Max(0f, surfaceSize.x * 0.5f - margin);
            float hy = Mathf.Max(0f, surfaceSize.y * 0.5f - margin);
            c.origin = new Vector2(Random.Range(-hx, hx), Random.Range(-hy, hy));
            c.birth = birth;
            c.radius = Random.Range(colonyRadius.x, colonyRadius.y);
            c.alive = true;

            int n = cellPos.Length;
            if (c.growNoise == null || c.growNoise.Length != n)
            {
                c.growNoise = new float[n];
                c.erodeNoise = new float[n];
            }
            float ox = Random.Range(0f, 100f), oy = Random.Range(0f, 100f);
            for (int k = 0; k < n; k++)
            {
                Vector2 p = cellPos[k];
                c.growNoise[k] = Fbm(p.x * 1.7f + ox, p.y * 1.7f + oy) * 2f * edgeNoise;
                c.erodeNoise[k] = Fbm(p.x * 4.3f - oy, p.y * 4.3f - ox) * 2f * edgeNoise;
            }
            return;
        }
    }

    static float Fbm(float x, float y)
    {
        return (Mathf.PerlinNoise(x, y) - 0.5f) * 0.65f + (Mathf.PerlinNoise(x * 2.3f + 17.1f, y * 2.3f + 17.1f) - 0.5f) * 0.35f;
    }

    void BuildField()
    {
        int res = fieldResolution;
        field = new Texture2D(res, res, TextureFormat.RGBA32, false, true)
        {
            name = "CeilingFurField",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };
        fieldPixels = new Color32[res * res];
        cellPos = new Vector2[res * res];
        for (int y = 0; y < res; y++)
            for (int x = 0; x < res; x++)
                cellPos[y * res + x] = PlaneCoord(x, y, res);
    }

    Vector2 PlaneCoord(int x, int y, int res)
    {
        return new Vector2(((x + 0.5f) / res - 0.5f) * surfaceSize.x,
                           ((y + 0.5f) / res - 0.5f) * surfaceSize.y);
    }

    void UpdateField()
    {
        float soft = Mathf.Max(0.01f, frontSoftness);
        for (int k = 0; k < cellPos.Length; k++)
        {
            Vector2 p = cellPos[k];
            float life = 0f, decay = 0f;
            foreach (var c in colonies)
            {
                if (!c.alive) continue;
                float age = hairTime - c.birth;
                float d = Vector2.Distance(p, c.origin);

                float growFront = Mathf.Min(age * spreadSpeed, c.radius);
                float g = Mathf.Clamp01((growFront - (d + c.growNoise[k])) / soft);

                float erodeDist = (age - erodeDelay) * erodeSpeed - (d + c.erodeNoise[k]);
                float e = Mathf.Clamp01(erodeDist / (soft * 2f));
                float fade = Mathf.Clamp01((erodeDist + 0.5f) / 0.5f); // 消蝕前先褪色

                float l = g * (1f - e);
                if (l > life) { life = l; decay = fade; }
            }
            fieldPixels[k] = new Color32((byte)(life * 255f), (byte)(decay * 255f), 0, 255);
        }
        field.SetPixels32(fieldPixels);
        field.Apply(false);
    }

    // ───────── 吸收附近作品的顏色 ─────────

    void BuildTint()
    {
        int res = tintResolution;
        // sRGB 貼圖：讀回來的顏色是 gamma 值，交給 GPU 轉成 linear
        tint = new Texture2D(res, res, TextureFormat.RGBA32, false, false)
        {
            name = "CeilingFurTint",
            wrapMode = TextureWrapMode.Clamp,
            filterMode = FilterMode.Bilinear,
        };
        tintPixels = new Color32[res * res];
        tint.SetPixels32(tintPixels); // 全部 alpha = 0：不染色
        tint.Apply(false);
    }

    void FindColorSources()
    {
        var group = transform.parent;
        if (group == null) return;

        int res = tintResolution;
        foreach (Transform work in group)
        {
            if (work == transform || work.GetComponent<ExhibitWork>() == null) continue;

            foreach (Transform board in work)
            {
                if (!board.name.StartsWith("展板")) continue;
                var r = board.GetComponent<Renderer>();
                if (r == null) continue;

                var s = new ColorSource
                {
                    label = work.name + "/" + board.name,
                    renderer = r,
                    video = board.GetComponent<VideoPlayer>(),
                };
                if (s.video == null && FindTexture(s) == null) continue; // 空白展板不算

                // 展板的世界範圍 → 天花板平面座標（水平投影）
                var b = r.bounds;
                Vector2 a = WorldToPlane(b.min), c = WorldToPlane(b.max);
                s.footprint = Rect.MinMaxRect(Mathf.Min(a.x, c.x), Mathf.Min(a.y, c.y), Mathf.Max(a.x, c.x), Mathf.Max(a.y, c.y));

                s.weights = new float[res * res];
                bool any = false;
                for (int y = 0; y < res; y++)
                    for (int x = 0; x < res; x++)
                    {
                        float d = DistanceToRect(PlaneCoord(x, y, res), s.footprint);
                        float w = Mathf.Pow(Mathf.Clamp01(1f - d / Mathf.Max(0.01f, influenceRadius)), influenceFalloff);
                        s.weights[y * res + x] = w;
                        any |= w > 0f;
                    }
                if (!any) continue; // 太遠，影響不到天花板

                s.rt = new RenderTexture(16, 16, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB) { name = "ColorSample " + s.label };
                s.rt.Create();
                sources.Add(s);
            }
        }

        if (sources.Count == 0)
            Debug.Log("[作品H] 附近沒有找到有內容的作品，絨毛維持原本的顏色。增加「影響距離」或把展板放大到靠近其他作品。");
        else
            Debug.Log("[作品H] 吸收顏色的作品：" + string.Join("、", sources.ConvertAll(s => s.label)));
    }

    // 平面座標：以展板中心為原點，x = 展板的左右，y = 展板的上下（公尺）
    Vector2 WorldToPlane(Vector3 world)
    {
        Vector3 local = surface.InverseTransformPoint(world);
        return new Vector2(local.x * surfaceSize.x, local.y * surfaceSize.y);
    }

    static float DistanceToRect(Vector2 p, Rect r)
    {
        float dx = Mathf.Max(r.xMin - p.x, 0f, p.x - r.xMax);
        float dy = Mathf.Max(r.yMin - p.y, 0f, p.y - r.yMax);
        return Mathf.Sqrt(dx * dx + dy * dy);
    }

    Texture FindTexture(ColorSource s)
    {
        if (s.video != null && s.video.texture != null) return s.video.texture;

        // 輪播（ArtworkSlideshow）用 MaterialPropertyBlock 換圖
        s.renderer.GetPropertyBlock(readProps ?? (readProps = new MaterialPropertyBlock()));
        if (readProps.HasTexture(IdBaseMap))
        {
            var t = readProps.GetTexture(IdBaseMap);
            if (t != null) return t;
        }

        var m = s.renderer.sharedMaterial;
        if (m == null) return null;
        if (m.HasProperty(IdBaseMap) && m.GetTexture(IdBaseMap) != null) return m.GetTexture(IdBaseMap);
        if (m.HasProperty(IdMainTex) && m.GetTexture(IdMainTex) != null) return m.GetTexture(IdMainTex);
        return null;
    }

    void RequestColor(ColorSource s)
    {
        if (s.pending) return;
        var tex = FindTexture(s);
        if (tex == null) return;

        Graphics.Blit(tex, s.rt);
        s.pending = true;
        AsyncGPUReadback.Request(s.rt, 0, TextureFormat.RGBA32, req =>
        {
            s.pending = false;
            if (req.hasError || this == null) return;
            var data = req.GetData<Color32>();
            float r = 0, g = 0, b = 0;
            for (int i = 0; i < data.Length; i++) { r += data[i].r; g += data[i].g; b += data[i].b; }
            float n = data.Length * 255f;
            var avg = new Color(r / n, g / n, b / n, 1f);

            var m = s.renderer.sharedMaterial;
            if (m != null && m.HasProperty(IdBaseColor)) avg *= m.GetColor(IdBaseColor);

            Color.RGBToHSV(avg, out float h, out float sat, out float v);
            avg = Color.HSVToRGB(h, Mathf.Clamp01(sat * saturationBoost), v);

            s.target = avg;
            if (!s.hasColor) { s.current = avg; s.hasColor = true; }
        });
    }

    void UpdateTint()
    {
        float k = colorSmoothing <= 0f ? 1f : 1f - Mathf.Exp(-Time.deltaTime / colorSmoothing);
        foreach (var s in sources)
            if (s.hasColor) s.current = Color.Lerp(s.current, s.target, k);

        for (int i = 0; i < tintPixels.Length; i++)
        {
            float r = 0, g = 0, b = 0, sum = 0, keep = 1f;
            foreach (var s in sources)
            {
                if (!s.hasColor) continue;
                float w = s.weights[i];
                if (w <= 0f) continue;
                r += s.current.r * w; g += s.current.g * w; b += s.current.b * w;
                sum += w;
                keep *= 1f - w;
            }
            if (sum <= 0f) { tintPixels[i] = new Color32(0, 0, 0, 0); continue; }
            tintPixels[i] = new Color32((byte)(r / sum * 255f), (byte)(g / sum * 255f), (byte)(b / sum * 255f),
                                        (byte)((1f - keep) * 255f));
        }
        tint.SetPixels32(tintPixels);
        tint.Apply(false);
    }

    // ───────── 網格 ─────────

    Mesh BuildShellMesh(Transform space)
    {
        // 每層一個四邊形。從毛尖那層（離天花板最遠、最靠近觀眾）先畫，讓被擋住的內層可以提早略過
        int n = shellCount;
        var positions = new Vector3[n * 4];
        var normals = new Vector3[n * 4];
        var uv0 = new Vector2[n * 4];
        var uv1 = new Vector4[n * 4];
        var indices = new int[n * 6];

        Vector3 normal = space.InverseTransformDirection(surface.TransformDirection(Vector3.forward)).normalized;
        Vector2[] corners = { new Vector2(-0.5f, -0.5f), new Vector2(0.5f, -0.5f), new Vector2(-0.5f, 0.5f), new Vector2(0.5f, 0.5f) };

        for (int s = 0; s < n; s++)
        {
            float layer = 1f - s / (float)(n - 1); // s = 0 是毛尖
            for (int c = 0; c < 4; c++)
            {
                int v = s * 4 + c;
                Vector2 q = corners[c];
                positions[v] = space.InverseTransformPoint(surface.TransformPoint(new Vector3(q.x, q.y, 0.5f)));
                normals[v] = normal;
                uv0[v] = new Vector2(q.x + 0.5f, q.y + 0.5f);
                uv1[v] = new Vector4(q.x * surfaceSize.x, q.y * surfaceSize.y, layer, 0f);
            }
            int b = s * 4, i = s * 6;
            indices[i] = b; indices[i + 1] = b + 2; indices[i + 2] = b + 1;
            indices[i + 3] = b + 1; indices[i + 4] = b + 2; indices[i + 5] = b + 3;
        }

        var m = new Mesh { name = "CeilingFurShells" };
        m.vertices = positions;
        m.normals = normals;
        m.SetUVs(0, uv0);
        m.SetUVs(1, uv1);
        m.SetIndices(indices, MeshTopology.Triangles, 0, true);
        // 殼層在 GPU 才往外推，範圍放大一點避免被錯誤剔除
        var bounds = m.bounds;
        bounds.Expand(0.3f);
        m.bounds = bounds;
        return m;
    }

    void OnDestroy()
    {
        if (surfaceRenderer != null) surfaceRenderer.enabled = true;
        if (mesh != null) Destroy(mesh);
        if (field != null) Destroy(field);
        if (tint != null) Destroy(tint);
        foreach (var s in sources)
            if (s.rt != null) { s.rt.Release(); Destroy(s.rt); }
    }
}
