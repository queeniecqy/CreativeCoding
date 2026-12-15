// 銹 —— 掛在 group1/作品F/展板 上：在展板前面放一片即時運算的鐵皮，取代原本的影片。
// 觀眾刮漆、滴水之後，鐵皮會在展期中持續生銹；所有觀眾共用同一片，狀態定期存檔，重開 App 也接得上。
// 把這個元件停用（取消勾選），展板就回到原本的影片版。

using System.IO;
using UnityEngine;
using UnityEngine.Video;

[DisallowMultipleComponent]
public class RustSheet : MonoBehaviour
{
    [Header("鐵皮")]
    [Tooltip("亂數種子（基因編號）。與網頁版、影片版相同才會是同一片鐵皮。")]
    public int seed = 20261208;
    [Tooltip("0 海邊、1 山區、2 乾燥")]
    [Range(0, 2)] public int environment = 0;

    [Header("刮漆")]
    [Tooltip("刮過的地方最多留下多少銹。0 = 刮到露出全新的鋼；0.15 以上就看得出橘色。蝕孔刮不掉。")]
    [Range(0f, 0.5f)] public float rustLeftAfterScratch = 0.05f;

    [Header("時間")]
    [Tooltip("每秒模擬幾步（一步約一小時）。所有觀眾共用一片鐵皮，要依展期長度放慢，否則很快就全銹。")]
    public float stepsPerSecond = 6f;
    [Tooltip("一格畫面最多算幾步，避免卡頓時一口氣補算太多")]
    public int maxStepsPerFrame = 3;
    [Tooltip("貼圖每秒更新幾次")]
    public float textureFps = 30f;

    [Header("存檔")]
    public bool persist = true;
    public float saveIntervalSeconds = 30f;
    public string saveFile = "rust_group1_F.bin";

    RustSim sim;
    Texture2D tex;
    Material mat;
    float stepAcc, texTimer, saveTimer;
    bool dirty = true;

    public bool Ready => sim != null;
    public RustSim Sim => sim;
    string SavePath => Path.Combine(Application.persistentDataPath, saveFile);

    void Start()
    {
        // 影片版先停下來（元件保留，停用 RustSheet 就會回到影片）
        foreach (var vp in GetComponents<VideoPlayer>()) { vp.Stop(); vp.enabled = false; }

        sim = new RustSim(seed, environment);
        if (persist && sim.Load(SavePath))
            Debug.Log($"[銹] 接續存檔：經過 {sim.Days} 天（{SavePath}）");
        sim.envIndex = environment;

        tex = new Texture2D(RustSim.TW, RustSim.TH, TextureFormat.RGBA32, false)
        {
            name = "銹_即時", filterMode = FilterMode.Bilinear, wrapMode = TextureWrapMode.Clamp,
        };
        BuildFace();
        Redraw();
    }

    // 在展板正面（+Z，朝向觀眾）放一片自己的四邊形，UV 方向完全由這裡決定，
    // 不受展板方塊各面貼圖方向不同的影響。
    void BuildFace()
    {
        var go = new GameObject("銹_互動面");
        go.transform.SetParent(transform, false);
        go.transform.localPosition = new Vector3(0f, 0f, 2.5f);   // 展板很薄（約 2 mm），往前推一點避免和展板重疊閃爍
        go.transform.localRotation = Quaternion.identity;
        go.transform.localScale = Vector3.one;

        // 觀眾站在 +Z 看過去，右手邊是 -X：左下角 UV (0,0) 在 +X、-Y
        var mesh = new Mesh { name = "銹_互動面" };
        mesh.vertices = new[]
        {
            new Vector3(0.5f, -0.5f, 0f), new Vector3(-0.5f, -0.5f, 0f),
            new Vector3(0.5f, 0.5f, 0f), new Vector3(-0.5f, 0.5f, 0f),
        };
        mesh.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) };
        mesh.normals = new[] { Vector3.forward, Vector3.forward, Vector3.forward, Vector3.forward };
        mesh.triangles = new[] { 2, 3, 1, 2, 1, 0 };   // 從觀眾看過去是順時針（Unity 的正面）
        mesh.RecalculateBounds();
        go.AddComponent<MeshFilter>().sharedMesh = mesh;

        // 沿用展板的材質（URP Lit），和旁邊其他作品的光影一致
        var src = GetComponent<Renderer>().sharedMaterial;
        mat = new Material(src) { name = "銹_即時" };
        mat.SetTexture("_BaseMap", tex);
        mat.SetColor("_BaseColor", Color.white);
        if (mat.HasProperty("_Smoothness")) mat.SetFloat("_Smoothness", 0f);
        go.AddComponent<MeshRenderer>().sharedMaterial = mat;
    }

    void Update()
    {
        if (sim == null) return;

        stepAcc = Mathf.Min(stepAcc + Time.deltaTime * stepsPerSecond, maxStepsPerFrame);
        int n = (int)stepAcc;
        if (n > 0)
        {
            stepAcc -= n;
            sim.Step(n);
            dirty = true;
        }

        texTimer += Time.deltaTime;
        if (dirty && texTimer >= 1f / textureFps) Redraw();

        if (persist)
        {
            saveTimer += Time.unscaledDeltaTime;
            if (saveTimer >= saveIntervalSeconds) Save();
        }
    }

    void Redraw()
    {
        texTimer = 0f;
        sim.Render(tex.GetRawTextureData<Color32>());
        tex.Apply(false);
        dirty = false;
    }

    // ---------- 給 RustInput 用：世界座標 ↔ 網格座標 ----------

    // grid：網格座標（左上角為原點）；depth：離展板正面多遠（公尺，正值在觀眾那一側）；inside：是否落在鐵皮範圍內
    public bool WorldToGrid(Vector3 world, out Vector2 grid, out float depth)
    {
        var l = transform.InverseTransformPoint(world);
        grid = new Vector2((0.5f - l.x) * RustSim.GW, (0.5f - l.y) * RustSim.GH);
        depth = Vector3.Dot(world - transform.position, transform.forward);
        return l.x >= -0.5f && l.x <= 0.5f && l.y >= -0.5f && l.y <= 0.5f;
    }

    public void Scratch(Vector3 fromWorld, Vector3 toWorld)
    {
        if (sim == null) return;
        sim.scrapeLeft = rustLeftAfterScratch;   // 每次讀 Inspector 的值，Play 中調整也會立刻生效
        WorldToGrid(fromWorld, out var a, out _);
        WorldToGrid(toWorld, out var b, out _);
        sim.ScratchLine(a.x, a.y, b.x, b.y);
        dirty = true;
    }

    public void Drip(Vector3 world)
    {
        if (sim == null) return;
        if (!WorldToGrid(world, out var g, out _)) return;
        sim.Drip(g.x, g.y);
        dirty = true;
    }

    // ---------- 存檔 ----------

    public void Save()
    {
        saveTimer = 0f;
        if (sim == null || !persist) return;
        try { sim.Save(SavePath); }
        catch (System.Exception e) { Debug.LogWarning("[銹] 存檔失敗：" + e.Message); }
    }

    // 展覽前重新開始用（右鍵元件標題 → 重新開始）
    [ContextMenu("重新開始（刪除存檔、換回全新的鐵皮）")]
    public void ResetSheet()
    {
        if (File.Exists(SavePath)) File.Delete(SavePath);
        if (sim == null) return;
        sim.Dispose();
        sim = new RustSim(seed, environment);
        Redraw();
    }

    void OnDisable() => Save();
    void OnApplicationPause(bool paused) { if (paused) Save(); }
    void OnApplicationQuit() => Save();

    void OnDestroy()
    {
        sim?.Dispose();
        sim = null;
        if (tex != null) Destroy(tex);
        if (mat != null) Destroy(mat);
    }
}
