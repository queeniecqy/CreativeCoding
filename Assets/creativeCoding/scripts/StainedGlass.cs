using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// Unity 6 / URP stained-glass rose window.
/// Mouse testing: click the artwork in the Game view.
/// VR: call StrikeFromTransform(controllerRayOrigin) or Strike(Ray) from your ray interaction.
/// </summary>
[DisallowMultipleComponent]
public class StainedGlass : MonoBehaviour
{
    [Header("Artwork size (local units)")]
    public float width = 2.666666f;
    public float height = 2f;
    public Camera viewer;

    [Header("Interaction")]
    public bool enableMouseInput = true;
    public float maxHitDistance = 30f;

    [Header("Shattering")]
    [Range(4, 18)] public int minShardCount = 6;
    [Range(5, 24)] public int maxShardCount = 11;
    [Min(0.1f)] public float shardImpulse = 1.25f;
    [Min(0.1f)] public float shardTorque = 2.2f;
    [Min(1f)] public float shardLifetime = 18f;
    [Range(0f, 0.08f)] public float shardGap = 0.006f;

    [Header("Appearance")]
    [Range(0.45f, 0.95f)] public float glassOpacity = 0.76f;
    [Range(0f, 1f)] public float glassEmission = 0.12f;
    [Range(0.002f, 0.025f)] public float leadWidth = 0.009f;
    public bool addShardEdgeHighlights = true;

    private Material leadMaterial, edgeMaterial;
    private Material[] glassMaterials;
    private readonly List<Material> runtimeMaterials = new List<Material>();
    private readonly Dictionary<Collider, PaneData> panes = new Dictionary<Collider, PaneData>();
    private bool built;

    private readonly Color[] colors = {
        new Color(.08f,.24f,.75f), new Color(.70f,.035f,.12f),
        new Color(.95f,.58f,.08f), new Color(.04f,.55f,.32f),
        new Color(.42f,.12f,.65f), new Color(.10f,.62f,.72f),
        new Color(.88f,.76f,.48f)
    };

    private sealed class PaneData
    {
        public Vector2[] polygon;
        public Material material;
        public GameObject obj;
        public readonly List<GameObject> lines = new List<GameObject>();
    }

    private void Start()
    {
        CreateMaterials();
        BuildWindow();
    }

    private void OnDestroy()
    {
        foreach (Material m in runtimeMaterials) if (m != null) Destroy(m);
        runtimeMaterials.Clear();
    }

    private Material NewMaterial(Color color, bool transparent)
    {
        Shader shader = Shader.Find("Universal Render Pipeline/Lit");
        if (shader == null) shader = Shader.Find("Standard");
        Material m = new Material(shader);
        runtimeMaterials.Add(m);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", color);
        if (m.HasProperty("_Color")) m.SetColor("_Color", color);
        if (m.HasProperty("_Cull")) m.SetFloat("_Cull", 0f);
        if (transparent)
        {
            // Tinted transparent surface; this is not physically accurate refraction.
            m.SetFloat("_Surface", 1f);
            m.SetFloat("_Blend", 0f);
            m.SetFloat("_SrcBlend", (float)BlendMode.SrcAlpha);
            m.SetFloat("_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
            m.SetFloat("_ZWrite", 0f);
            m.SetOverrideTag("RenderType", "Transparent");
            m.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
            m.DisableKeyword("_ALPHATEST_ON");
            m.renderQueue = (int)RenderQueue.Transparent;
        }
        return m;
    }

    private void CreateMaterials()
    {
        leadMaterial = NewMaterial(new Color(.025f,.022f,.018f,1f), false);
        leadMaterial.SetFloat("_Metallic", .72f);
        leadMaterial.SetFloat("_Smoothness", .62f);
        edgeMaterial = NewMaterial(new Color(.72f,.88f,1f,1f), false);
        edgeMaterial.SetFloat("_Smoothness", .9f);

        glassMaterials = new Material[colors.Length];
        for (int i = 0; i < colors.Length; i++)
        {
            Color c = colors[i]; c.a = glassOpacity;
            glassMaterials[i] = NewMaterial(c, true);
            glassMaterials[i].SetFloat("_Metallic", .02f);
            glassMaterials[i].SetFloat("_Smoothness", .96f);
            if (glassEmission > 0f && glassMaterials[i].HasProperty("_EmissionColor"))
            {
                glassMaterials[i].EnableKeyword("_EMISSION");
                glassMaterials[i].SetColor("_EmissionColor", new Color(c.r,c.g,c.b) * glassEmission);
            }
        }
    }

    private void BuildWindow()
    {
        if (built) return;
        built = true;
        panes.Clear();
        const int sectors = 16;
        float r = Mathf.Min(width, height) * .46f;
        float step = Mathf.PI * 2f / sectors;

        // Cathedral-inspired rose window: central flower, concentric rings, pointed panels.
        for (int i = 0; i < sectors; i++)
        {
            float a = i * step, b = a + step, mid = (a + b) * .5f;
            AddPane(new[] { Vector2.zero, Polar(r*.13f,a), Polar(r*.22f,mid), Polar(r*.13f,b) }, glassMaterials[2]);
            AddPane(new[] { Polar(r*.13f,a), Polar(r*.42f,a), Polar(r*.48f,mid), Polar(r*.42f,b), Polar(r*.13f,b), Polar(r*.22f,mid) }, glassMaterials[i % colors.Length]);
            AddPane(new[] { Polar(r*.42f,a), Polar(r*.70f,a), Polar(r*.76f,mid), Polar(r*.48f,mid) }, glassMaterials[3]);
            AddPane(new[] { Polar(r*.48f,mid), Polar(r*.76f,mid), Polar(r*.70f,b), Polar(r*.42f,b) }, glassMaterials[5]);
            AddPane(new[] { Polar(r*.70f,a), Polar(r,a), Polar(r,mid), Polar(r*.76f,mid) }, glassMaterials[4]);
            AddPane(new[] { Polar(r*.76f,mid), Polar(r,mid), Polar(r,b), Polar(r*.70f,b) }, glassMaterials[1]);
        }
        for (int i = 0; i < sectors * 2; i++)
        {
            float a = i * step * .5f, b = a + step * .5f;
            AddPane(new[] { Polar(r,a), RectBorder(a), RectBorder(b), Polar(r,b) }, glassMaterials[(i+2) % colors.Length]);
        }
    }

    private Vector2 Polar(float r, float a) => new Vector2(Mathf.Cos(a), Mathf.Sin(a)) * r;

    private Vector2 RectBorder(float a)
    {
        Vector2 d = new Vector2(Mathf.Cos(a), Mathf.Sin(a));
        float tx = width * .5f / Mathf.Max(.0001f, Mathf.Abs(d.x));
        float ty = height * .5f / Mathf.Max(.0001f, Mathf.Abs(d.y));
        return d * Mathf.Min(tx, ty);
    }

    private void AddPane(Vector2[] polygon, Material material)
    {
        if (polygon == null || polygon.Length < 3) return;
        GameObject obj = CreatePolygonObject("Stained glass pane", polygon, material, transform);
        MeshCollider mc = obj.AddComponent<MeshCollider>();
        mc.sharedMesh = obj.GetComponent<MeshFilter>().sharedMesh;
        mc.convex = false;

        PaneData data = new PaneData { polygon = polygon, material = material, obj = obj };
        for (int i = 0; i < polygon.Length; i++)
            data.lines.Add(CreateLine(polygon[i], polygon[(i+1)%polygon.Length], leadWidth, leadMaterial, transform));
        panes[mc] = data;
    }

    private GameObject CreatePolygonObject(string objectName, IList<Vector2> polygon, Material material, Transform parent)
    {
        Vector2 center = Centroid(polygon);
        GameObject obj = new GameObject(objectName);
        obj.transform.SetParent(parent, false);
        obj.transform.localPosition = new Vector3(center.x, center.y, 0f);

        Mesh mesh = new Mesh { name = objectName + " Mesh" };
        Vector3[] v = new Vector3[polygon.Count + 1];
        v[0] = Vector3.zero;
        for (int i = 0; i < polygon.Count; i++)
        {
            Vector2 p = polygon[i] - center;
            v[i+1] = new Vector3(p.x, p.y, 0f);
        }
        int[] t = new int[polygon.Count * 3];
        for (int i = 0; i < polygon.Count; i++)
        {
            t[i*3] = 0; t[i*3+1] = i+1; t[i*3+2] = (i+1)%polygon.Count+1;
        }
        mesh.vertices = v; mesh.triangles = t; mesh.RecalculateNormals(); mesh.RecalculateBounds();
        obj.AddComponent<MeshFilter>().sharedMesh = mesh;
        obj.AddComponent<MeshRenderer>().sharedMaterial = material;
        return obj;
    }

    private GameObject CreateLine(Vector2 a, Vector2 b, float w, Material material, Transform parent)
    {
        GameObject go = new GameObject("Lead / glass edge");
        go.transform.SetParent(parent, false);
        LineRenderer lr = go.AddComponent<LineRenderer>();
        lr.useWorldSpace = false; lr.positionCount = 2;
        lr.SetPosition(0, new Vector3(a.x,a.y,-.004f));
        lr.SetPosition(1, new Vector3(b.x,b.y,-.004f));
        lr.startWidth = lr.endWidth = w;
        lr.sharedMaterial = material; lr.startColor = lr.endColor = Color.white;
        lr.numCapVertices = 2; lr.alignment = LineAlignment.View;
        lr.shadowCastingMode = ShadowCastingMode.Off; lr.receiveShadows = false;
        return go;
    }

    private void Update()
    {
        if (!enableMouseInput || !Application.isPlaying) return;
        bool down = false;
        Vector2 screenPos = Vector2.zero;
#if ENABLE_INPUT_SYSTEM
        if (Mouse.current != null)
        {
            down = Mouse.current.leftButton.wasPressedThisFrame;
            screenPos = Mouse.current.position.ReadValue();
        }
#elif ENABLE_LEGACY_INPUT_MANAGER
        down = Input.GetMouseButtonDown(0);
        screenPos = Input.mousePosition;
#endif
        if (down)
        {
            Camera cam = viewer != null ? viewer : Camera.main;
            if (cam != null) Strike(cam.ScreenPointToRay(screenPos));
            else Debug.LogWarning("StainedGlass: assign the Viewer camera in the Inspector.");
        }
    }

    /// <summary>Call this from a VR ray interactor or another interaction script.</summary>
    public void Strike(Ray ray)
    {
        Plane plane = new Plane(transform.forward, transform.position);
        if (!plane.Raycast(ray, out float distance) || distance < 0f || distance > maxHitDistance) return;
        Vector3 worldHit = ray.GetPoint(distance);
        Vector3 local = transform.InverseTransformPoint(worldHit);
        Vector2 hit = new Vector2(local.x, local.y);

        Collider target = null;
        foreach (var entry in panes)
        {
            if (entry.Key != null && Inside(hit, entry.Value.polygon)) { target = entry.Key; break; }
        }
        if (target != null) Break(target, worldHit);
    }

    /// <summary>UnityEvent-friendly VR entry point. Use the controller/ray-origin Transform.</summary>
    public void StrikeFromTransform(Transform rayOrigin)
    {
        if (rayOrigin != null) Strike(new Ray(rayOrigin.position, rayOrigin.forward));
    }

    /// <summary>UnityEvent/script entry point for a ray represented by origin and direction.</summary>
    public void StrikeFromRay(Vector3 origin, Vector3 direction)
    {
        if (direction.sqrMagnitude > .0001f) Strike(new Ray(origin, direction.normalized));
    }

    public void Break(Collider paneCollider, Vector3 worldHit)
    {
        if (paneCollider == null || !panes.TryGetValue(paneCollider, out PaneData pane)) return;
        panes.Remove(paneCollider);

        Vector3 local3 = transform.InverseTransformPoint(worldHit);
        Vector2 impact = new Vector2(local3.x, local3.y);
        foreach (GameObject line in pane.lines) if (line != null) Destroy(line);
        if (pane.obj != null) Destroy(pane.obj);

        Vector2 center = Inside(impact, pane.polygon) ? impact : Centroid(pane.polygon);
        int count = Random.Range(minShardCount, maxShardCount + 1);
        List<Vector2> seeds = MakeSeeds(pane.polygon, center, count);
        List<List<Vector2>> cells = MakeVoronoiCells(pane.polygon, seeds);
        int made = 0;
        foreach (List<Vector2> cell in cells)
        {
            if (cell == null || cell.Count < 3 || Mathf.Abs(Area(cell)) < .00001f) continue;
            MakeShard(cell, pane.material, worldHit);
            made++;
        }
        if (made == 0) MakeShard(new List<Vector2>(pane.polygon), pane.material, worldHit);
    }

    private List<Vector2> MakeSeeds(Vector2[] polygon, Vector2 impact, int count)
    {
        List<Vector2> seeds = new List<Vector2> { impact };
        Bounds2D(polygon, out Vector2 min, out Vector2 max);
        int attempts = 0;
        while (seeds.Count < count && attempts++ < count * 80)
        {
            Vector2 p = new Vector2(Random.Range(min.x,max.x), Random.Range(min.y,max.y));
            if (!Inside(p, polygon)) continue;
            bool near = false;
            foreach (Vector2 seed in seeds) if (Vector2.Distance(p,seed) < .055f) { near = true; break; }
            if (!near) seeds.Add(p);
        }
        return seeds;
    }

    private List<List<Vector2>> MakeVoronoiCells(Vector2[] source, List<Vector2> seeds)
    {
        List<List<Vector2>> cells = new List<List<Vector2>>();
        for (int i = 0; i < seeds.Count; i++)
        {
            List<Vector2> cell = new List<Vector2>(source);
            for (int j = 0; j < seeds.Count && cell.Count >= 3; j++)
            {
                if (i == j) continue;
                Vector2 n = seeds[j] - seeds[i];
                float limit = (seeds[j].sqrMagnitude - seeds[i].sqrMagnitude) * .5f;
                cell = Clip(cell, n, limit);
            }
            cells.Add(cell);
        }
        return cells;
    }

    // Sutherland-Hodgman clipping against Dot(point, normal) <= limit.
    private List<Vector2> Clip(List<Vector2> poly, Vector2 normal, float limit)
    {
        List<Vector2> result = new List<Vector2>();
        if (poly.Count == 0) return result;
        const float eps = .00001f;
        Vector2 prev = poly[poly.Count-1];
        float prevD = Vector2.Dot(prev,normal)-limit;
        bool prevIn = prevD <= eps;
        for (int i = 0; i < poly.Count; i++)
        {
            Vector2 cur = poly[i];
            float curD = Vector2.Dot(cur,normal)-limit;
            bool curIn = curD <= eps;
            if (curIn != prevIn)
            {
                float den = prevD-curD;
                if (Mathf.Abs(den) > eps) result.Add(Vector2.Lerp(prev,cur,prevD/den));
            }
            if (curIn) result.Add(cur);
            prev = cur; prevD = curD; prevIn = curIn;
        }
        for (int i = result.Count-1; i >= 0 && result.Count > 1; i--)
        {
            int j = (i-1+result.Count)%result.Count;
            if (Vector2.Distance(result[i],result[j]) < .0001f) result.RemoveAt(i);
        }
        return result;
    }

    private void MakeShard(List<Vector2> polygon, Material material, Vector3 hitWorld)
    {
        Vector2 center = Centroid(polygon);
        List<Vector2> inset = new List<Vector2>(polygon.Count);
        foreach (Vector2 p in polygon) inset.Add(Vector2.Lerp(p,center,shardGap));

        GameObject shard = new GameObject("Fallen stained glass shard");
        shard.transform.position = transform.TransformPoint(new Vector3(center.x,center.y,-.006f));
        shard.transform.rotation = transform.rotation;
        shard.transform.localScale = transform.lossyScale;

        // Give every shard a small physical thickness: front, back and side faces.
        // This makes the broken edges catch light and gives the convex collider volume.
        int n = inset.Count;
        const float halfThickness = 0.004f;
        Mesh mesh = new Mesh { name = "Extruded irregular glass shard" };
        Vector3[] v = new Vector3[(n + 1) * 2];
        v[0] = new Vector3(0f, 0f, halfThickness);
        v[n + 1] = new Vector3(0f, 0f, -halfThickness);
        for (int i = 0; i < n; i++)
        {
            Vector2 p = inset[i] - center;
            v[i + 1] = new Vector3(p.x, p.y, halfThickness);
            v[n + 2 + i] = new Vector3(p.x, p.y, -halfThickness);
        }
        List<int> tri = new List<int>(n * 12);
        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            // Front and back fan triangles.
            tri.Add(0); tri.Add(i + 1); tri.Add(next + 1);
            tri.Add(n + 1); tri.Add(n + 2 + next); tri.Add(n + 2 + i);
            // Two triangles for the narrow glass edge.
            int fi = i + 1, fj = next + 1;
            int bi = n + 2 + i, bj = n + 2 + next;
            tri.Add(fi); tri.Add(bi); tri.Add(bj);
            tri.Add(fi); tri.Add(bj); tri.Add(fj);
        }
        mesh.vertices = v;
        mesh.triangles = tri.ToArray();
        mesh.RecalculateNormals();
        mesh.RecalculateBounds();
        shard.AddComponent<MeshFilter>().sharedMesh = mesh;
        shard.AddComponent<MeshRenderer>().sharedMaterial = material;
        MeshCollider mc = shard.AddComponent<MeshCollider>();
        mc.sharedMesh = mesh;
        mc.convex = true;

        if (addShardEdgeHighlights)
        {
            for (int i=0;i<inset.Count;i++)
                CreateLine(inset[i]-center,inset[(i+1)%inset.Count]-center,leadWidth*.48f,edgeMaterial,shard.transform);
        }

        Rigidbody rb=shard.AddComponent<Rigidbody>();
        rb.mass=Mathf.Clamp(Mathf.Abs(Area(inset))*.45f,.025f,.35f);
        rb.useGravity=true; rb.collisionDetectionMode=CollisionDetectionMode.ContinuousDynamic;
        rb.interpolation=RigidbodyInterpolation.Interpolate;
        Vector3 away=shard.transform.position-hitWorld;
        if (away.sqrMagnitude < .001f) away=Random.onUnitSphere;
        rb.AddForce(away.normalized*shardImpulse + transform.forward*Random.Range(-.35f,.35f) + Vector3.down*Random.Range(.05f,.3f),ForceMode.Impulse);
        rb.AddTorque(Random.insideUnitSphere*shardTorque,ForceMode.Impulse);
        Destroy(shard,shardLifetime);
    }

    private bool Inside(Vector2 p, Vector2[] poly)
    {
        bool inside=false;
        for (int i=0,j=poly.Length-1;i<poly.Length;j=i++)
        {
            Vector2 a=poly[i], b=poly[j];
            if ((a.y>p.y)!=(b.y>p.y) && p.x<(b.x-a.x)*(p.y-a.y)/(b.y-a.y)+a.x) inside=!inside;
        }
        return inside;
    }

    private Vector2 Centroid(IList<Vector2> poly)
    {
        Vector2 c=Vector2.zero;
        for (int i=0;i<poly.Count;i++) c+=poly[i];
        return poly.Count==0 ? c : c/poly.Count;
    }

    private float Area(IList<Vector2> poly)
    {
        float a=0f;
        for (int i=0;i<poly.Count;i++) { Vector2 p=poly[i],q=poly[(i+1)%poly.Count]; a+=p.x*q.y-q.x*p.y; }
        return a*.5f;
    }

    private void Bounds2D(Vector2[] poly, out Vector2 min, out Vector2 max)
    {
        min=new Vector2(float.PositiveInfinity,float.PositiveInfinity);
        max=new Vector2(float.NegativeInfinity,float.NegativeInfinity);
        foreach (Vector2 p in poly) { min=Vector2.Min(min,p); max=Vector2.Max(max,p); }
    }
}
