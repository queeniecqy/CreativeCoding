// 銹 —— 一片會隨時間氧化的鐵皮（Unity 版，移植自 class_projects/rust/sketch.js）
// 規則與網頁版相同：沒有油漆保護、又有水氣的鐵會生銹；銹會往周圍擴散、從油漆底下侵蝕；
// 水珠沿浪板凹槽往下流，經過銹的地方帶走鐵離子，在下方留下銹水痕。
//
// 亂數與 noise 照 p5.js 的實作重寫，同一個種子會長出同一片鐵皮（與網頁版、影片版的基因編號一致）。
// 每一步的逐格運算用 Burst 平行處理，Quest 上才跑得動；水珠、刮漆這些零星的事件留在主執行緒。

using System;
using System.Collections.Generic;
using System.IO;
using Unity.Burst;
using Unity.Collections;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

public sealed class RustSim : IDisposable
{
    // ---------- 網格 ----------
    public const int GW = 300;              // 網格寬（格）
    public const int GH = 390;              // 網格高（格）
    public const int N = GW * GH;
    const int P = 30;                       // 浪板波紋週期（格）
    public const int Scale = 2;             // 貼圖解析度 = 網格 × 2，和網頁版畫布相同
    public const int TW = GW * Scale, TH = GH * Scale;

    // ---------- 環境 ----------
    // humid：空氣濕度　salt：鹽分（加速氧化）　rain：每步出現水珠的機率　evap：蒸發速度
    public struct Env { public float humid, salt, rain, evap; }
    public static readonly Env[] Envs =
    {
        new Env { humid = 0.95f, salt = 2.2f, rain = 0.06f,  evap = 0.004f },   // 海邊
        new Env { humid = 0.85f, salt = 1.0f, rain = 0.10f,  evap = 0.003f },   // 山區
        new Env { humid = 0.25f, salt = 0.8f, rain = 0.006f, evap = 0.02f  },   // 乾燥
    };

    // 台灣常見的鐵皮漆色（順序與網頁版相同，種子才對得上）
    public static readonly string[] PaintNames = { "鐵皮藍", "工寮綠", "褪白", "磚紅" };
    static readonly float3[] PaintColors =
    {
        new float3(78, 120, 148), new float3(88, 128, 100), new float3(196, 198, 188), new float3(150, 72, 58),
    };

    public struct Drop { public int x, y; public float vol, iron; }

    // ---------- 狀態 ----------
    public readonly int seed;
    public int envIndex;
    public long steps;
    public int paintIndex;
    public readonly List<Drop> drops = new List<Drop>();
    public string PaintName => PaintNames[paintIndex];
    public long Days => steps / 24;

    NativeArray<float> paint, water, rust, rustNext, stain;              // 動態
    NativeArray<float> thr, grain, mott, pitN, fade, colShade, trough;   // 靜態紋理（每片鐵皮獨一無二）
    NativeArray<byte> grainV, grainA;                                    // 全解析度的細顆粒疊層
    NativeArray<float3> cellColor;
    readonly P5Random rng = new P5Random();

    public RustSim(int seed, int envIndex = 0)
    {
        this.seed = seed;
        this.envIndex = envIndex;
        Alloc();
        Init();
    }

    void Alloc()
    {
        var a = Allocator.Persistent;
        paint = new NativeArray<float>(N, a); water = new NativeArray<float>(N, a);
        rust = new NativeArray<float>(N, a); rustNext = new NativeArray<float>(N, a); stain = new NativeArray<float>(N, a);
        thr = new NativeArray<float>(N, a); grain = new NativeArray<float>(N, a); mott = new NativeArray<float>(N, a);
        pitN = new NativeArray<float>(N, a); fade = new NativeArray<float>(N, a);
        colShade = new NativeArray<float>(GW, a); trough = new NativeArray<float>(GW, a);
        grainV = new NativeArray<byte>(TW * TH, a); grainA = new NativeArray<byte>(TW * TH, a);
        cellColor = new NativeArray<float3>(N, a);
    }

    public void Dispose()
    {
        foreach (var arr in new[] { paint, water, rust, rustNext, stain, thr, grain, mott, pitN, fade, colShade, trough })
            if (arr.IsCreated) arr.Dispose();
        if (grainV.IsCreated) grainV.Dispose();
        if (grainA.IsCreated) grainA.Dispose();
        if (cellColor.IsCreated) cellColor.Dispose();
    }

    // ---------- 初始化一片新鐵皮（照網頁版 initSheet 的順序取亂數） ----------
    void Init()
    {
        rng.SetSeed(seed);
        var noise = new P5Noise(seed);
        steps = 0;
        drops.Clear();

        paintIndex = (int)Math.Floor(rng.Next() * PaintNames.Length);

        for (int y = 0; y < GH; y++)
        {
            for (int x = 0; x < GW; x++)
            {
                int i = y * GW + x;
                paint[i] = 1f; water[i] = 0f; rust[i] = 0f; stain[i] = 0f;
                // 油漆剝落的門檻：用兩層 noise 讓邊緣碎裂不規則
                thr[i] = (float)(0.25 + 0.55 * (0.6 * noise.Get(x * 0.05, y * 0.05) + 0.4 * noise.Get(x * 0.3 + 100, y * 0.3)));
                grain[i] = (float)(0.88 + 0.24 * rng.Next());
                mott[i] = (float)((noise.Get(x * 0.04 + 50, y * 0.04 + 50) * 2 - 1) + 0.4 * (noise.Get(x * 0.2 + 80, y * 0.2 + 80) * 2 - 1));
                pitN[i] = (float)noise.Get(x * 0.15 + 200, y * 0.15 + 200);
                fade[i] = (float)(0.9 + 0.12 * noise.Get(x * 0.01 + 300, y * 0.02 + 300));
            }
        }

        // 浪板：左側打光，凹槽是水流的路徑
        for (int x = 0; x < GW; x++)
        {
            double a = 2 * Math.PI * x / P;
            colShade[x] = (float)(0.86 + 0.14 * -Math.Sin(a) + 0.08 * Math.Pow(Math.Max(0, Math.Cos(a)), 8));
            trough[x] = (float)((1 - Math.Cos(a)) / 2);
        }

        // 下緣切口：最容易積水，一開始就有銹
        for (int x = 0; x < GW; x++)
        {
            int h = 2 + (int)Math.Floor(noise.Get(x * 0.08 + 400) * 8);
            for (int y = GH - h; y < GH; y++)
            {
                paint[y * GW + x] = 0f;
                rust[y * GW + x] = (float)(0.5 + 0.5 * rng.Next());
            }
        }

        // 螺絲孔：打在浪峰上，周圍的漆已經裂開
        foreach (int sy in new[] { 26, GH - 30 })
            for (int sx = P; sx < GW; sx += P * 2)
                Disc(sx, sy, 3, i => { paint[i] = 0f; rust[i] = 0.15f; });

        // 零星的小碰傷
        for (int k = 0; k < 12; k++)
        {
            double cx = rng.Next() * GW, cy = rng.Next() * GH, r = rng.Range(1, 2.2);
            Disc(cx, cy, r, i => paint[i] = 0f);
        }

        // 細顆粒（網頁版用 Math.random，這裡固定種子即可）
        var g = new System.Random(seed);
        for (int p = 0; p < TW * TH; p++)
        {
            bool light = g.NextDouble() < 0.5;
            grainV[p] = (byte)(light ? 255 : 0);
            grainA[p] = (byte)(g.NextDouble() * (light ? 14 : 22));
        }
    }

    void Disc(double cx, double cy, double r, Action<int> fn)
    {
        for (int y = (int)Math.Floor(cy - r); y <= (int)Math.Ceiling(cy + r); y++)
            for (int x = (int)Math.Floor(cx - r); x <= (int)Math.Ceiling(cx + r); x++)
            {
                if (x < 0 || y < 0 || x >= GW || y >= GH) continue;
                if ((x - cx) * (x - cx) + (y - cy) * (y - cy) <= r * r) fn(y * GW + x);
            }
    }

    static int Round(double v) => (int)Math.Floor(v + 0.5);   // 與 JavaScript 的 Math.round 相同

    // ---------- 模擬（一步約等於一小時） ----------
    public void Step(int count)
    {
        for (int k = 0; k < count; k++) StepOnce();
    }

    void StepOnce()
    {
        var env = Envs[envIndex];
        steps++;

        // 空氣中的水氣凝結成水珠：一半落在隨機位置，一半從已經生銹的地方滲出來
        if (rng.Next() < env.rain)
        {
            int src = -1;
            if (rng.Next() < 0.5)
            {
                for (int t = 0; t < 20; t++)
                {
                    int i = (int)Math.Floor(rng.Next() * N);
                    if (rust[i] > 0.3f && paint[i] < thr[i]) { src = i; break; }
                }
            }
            if (src >= 0) SpawnDrop(src % GW, src / GW + 1, rng.Range(0.4, 1.0));
            else
            {
                double x = rng.Next() * GW, y = rng.Next() * GH * 0.7, v = rng.Range(0.3, 0.9);
                SpawnDrop(x, y, v);
            }
        }

        UpdateDrops();

        new StepJob
        {
            rustIn = rust, rustOut = rustNext, water = water, paint = paint, thr = thr, mott = mott,
            humid = env.humid, salt = env.salt, evap = env.evap,
        }.Schedule(GH, 8).Complete();
        (rust, rustNext) = (rustNext, rust);
    }

    void SpawnDrop(double x, double y, double vol)
    {
        if (drops.Count > 400) return;
        drops.Add(new Drop
        {
            x = Mathf.Clamp(Round(x), 0, GW - 1),
            y = Mathf.Clamp(Round(y), 0, GH - 1),
            vol = (float)vol, iron = 0f,
        });
    }

    readonly (int nx, double w)[] cand = new (int, double)[3];

    void UpdateDrops()
    {
        for (int j = drops.Count - 1; j >= 0; j--)
        {
            var d = drops[j];

            // 水珠走走停停：越大顆越容易往下滑
            if (rng.Next() < 0.3 + 0.45 * Math.Min(d.vol, 1f))
            {
                int ny = d.y + 1;
                if (ny >= GH) { drops.RemoveAt(j); continue; }

                // 偏好沿著舊的水痕、浪板凹槽往下流
                double total = 0;
                for (int dx = -1; dx <= 1; dx++)
                {
                    int nx = Mathf.Clamp(d.x + dx, 0, GW - 1);
                    int idx = ny * GW + nx;
                    double w = (dx == 0 ? 1 : 0.12) * (1 + 3 * water[idx] + 2 * stain[idx]) * (1 + 0.8 * trough[nx]);
                    cand[dx + 1] = (nx, w);
                    total += w;
                }
                double pick = rng.Next() * total;
                foreach (var (nx, w) in cand)
                {
                    pick -= w;
                    if (pick <= 0) { d.x = nx; break; }
                }
                d.y = ny;
            }

            int i = d.y * GW + d.x;
            for (int dx = -1; dx <= 1; dx++)
            {
                int x = d.x + dx;
                if (x < 0 || x >= GW) continue;
                float f = dx == 0 ? 1f : 0.5f;
                water[i + dx] = Math.Min(1f, water[i + dx] + 0.12f * d.vol * f);
                stain[i + dx] = Math.Min(1f, stain[i + dx] + 0.1f * d.iron * f);
            }

            // 流過銹的地方，帶走鐵離子
            if (paint[i] < thr[i]) d.iron += Math.Min(rust[i], 1f) * 0.15f * (1 - d.iron);
            d.iron *= 0.995f;
            d.vol -= 0.007f;
            if (d.vol <= 0) { drops.RemoveAt(j); continue; }
            drops[j] = d;
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    struct StepJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float> rustIn, thr, mott;
        [NativeDisableParallelForRestriction] public NativeArray<float> water, paint;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float> rustOut;
        public float humid, salt, evap;

        public void Execute(int y)
        {
            for (int x = 0; x < GW; x++)
            {
                int i = y * GW + x;
                float r = rustIn[i];

                // 蒸發；銹是多孔的，會把水留住
                float w = water[i] * (1 - evap * (1 - 0.6f * math.min(r, 1f)));
                if (y > GH - 8) w = math.max(w, humid * 0.5f);   // 下緣積水
                water[i] = w;

                float up = y > 0 ? rustIn[i - GW] : 0f;
                float dn = y < GH - 1 ? rustIn[i + GW] : 0f;
                float lf = x > 0 ? rustIn[i - 1] : 0f;
                float rt = x < GW - 1 ? rustIn[i + 1] : 0f;
                float nb = math.min((up + dn + lf + rt) * 0.25f, 1f);

                if (paint[i] < thr[i])
                {
                    // 裸露的鐵：有水氣就氧化，旁邊已經生銹的話更快；越厚的銹長得越慢
                    float wet = w + humid * 0.08f;
                    float k = r < 1f ? 0.0013f * (1 - 0.55f * r) : 0.0002f;
                    rustOut[i] = math.min(1.6f, r + k * wet * salt * (1 + 2 * nb));
                }
                else
                {
                    rustOut[i] = r;
                    // 銹從油漆底下往外吃
                    if (nb > 0.02f) paint[i] -= 0.0015f * nb * (0.2f + w) * salt * math.max(0.05f, 0.6f + mott[i]);
                }
            }
        }
    }

    // ---------- 互動（網格座標，左上角為原點） ----------

    // 刮過的地方最多留下多少銹（0 = 刮到露出全新的鋼；0.15 以上就看得出橘色）。
    // 用上限而不是比例：刮刀來回經過同一格好幾次，結果都一樣。與網頁版的 SCRAPE_LEFT 相同。
    public float scrapeLeft = 0.05f;

    // 刮刀經過：刮掉油漆，連已經長出來的銹一起刮掉；蝕孔是鐵皮上的洞，刮不掉
    void Scrape(int i)
    {
        paint[i] = 0f;
        float r = rust[i];
        if (r > 1.35f && pitN[i] > 0.66f - (r - 1.35f) * 0.4f) return;
        rust[i] = Math.Min(r, scrapeLeft);
    }

    public void ScratchLine(float x0, float y0, float x1, float y1)
    {
        int n = Math.Max(1, (int)Math.Ceiling(Math.Sqrt((x1 - x0) * (x1 - x0) + (y1 - y0) * (y1 - y0))));
        for (int s = 0; s <= n; s++)
        {
            double x = x0 + (x1 - x0) * (double)s / n;
            double y = y0 + (y1 - y0) * (double)s / n;
            for (int oy = -1; oy <= 1; oy++)
                for (int ox = -1; ox <= 1; ox++)
                {
                    int xi = Round(x + ox), yi = Round(y + oy);
                    if (xi < 0 || yi < 0 || xi >= GW || yi >= GH) continue;
                    if ((ox == 0 && oy == 0) || rng.Next() < 0.45) Scrape(yi * GW + xi);
                }
            // 偶爾崩掉一小塊漆
            if (rng.Next() < 0.03) Disc(x, y, rng.Range(1.5, 3), i => paint[i] = 0f);
        }
    }

    public void Drip(float x, float y) => SpawnDrop(x + rng.Range(-1, 1), y, 1.5);

    // 網頁版畫面上的「銹蝕面積」
    public float Coverage()
    {
        int n = 0;
        for (int i = 0; i < N; i++) if (paint[i] < thr[i] && rust[i] > 0.15f) n++;
        return (float)n / N;
    }

    // ---------- 繪製 ----------
    // output：TW × TH 的貼圖資料，第 0 列在最下面（Unity 貼圖的慣例）
    public void Render(NativeArray<Color32> output)
    {
        var job1 = new CellColorJob
        {
            paint = paint, water = water, rust = rust, stain = stain, thr = thr, grain = grain,
            mott = mott, pitN = pitN, fade = fade, colShade = colShade, pc = PaintColors[paintIndex], cellColor = cellColor,
        }.Schedule(GH, 8);
        new UpscaleJob { cellColor = cellColor, grainV = grainV, grainA = grainA, output = output }
            .Schedule(TH, 16, job1).Complete();
        DrawDrops(output);
    }

    [BurstCompile(CompileSynchronously = true)]
    struct CellColorJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float> paint, water, rust, stain, thr, grain, mott, pitN, fade, colShade;
        public float3 pc;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<float3> cellColor;

        public void Execute(int y)
        {
            float3 stainC = new float3(128, 62, 26);
            float3 bleedC = new float3(170, 90, 40);   // 油漆底下透出來的銹色
            for (int x = 0; x < GW; x++)
            {
                int i = y * GW + x;
                float sh = colShade[x];
                float3 c;

                if (paint[i] >= thr[i])
                {
                    // 油漆面，帶著往下流的銹水痕
                    c = pc * (fade[i] * sh);
                    float s = math.min(stain[i] * 0.8f, 0.85f);
                    c += (stainC * sh - c) * s;
                    // 油漆已經被底下的銹侵蝕：透出銹色、鼓起小泡
                    if (paint[i] < 0.97f)
                    {
                        float t = math.min(1f, (1 - paint[i]) / (1 - thr[i]));
                        c += (bleedC * sh - c) * (t * 0.75f);
                        if (t > 0.5f && grain[i] > 1.06f) c *= 1.15f;
                    }
                    // 漆的斷面
                    if (y < GH - 1 && paint[i + GW] < thr[i + GW]) c *= 0.72f;
                }
                else
                {
                    float r = rust[i];
                    if (r > 1.35f && pitN[i] > 0.66f - (r - 1.35f) * 0.4f)
                        c = new float3(28, 18, 14);   // 蝕孔
                    else
                        c = Ramp(r + mott[i] * 0.25f * math.min(1f, r * 4)) * (sh * grain[i]);
                    // 油漆邊緣下方的陰影
                    if (y > 0 && paint[i - GW] >= thr[i - GW]) c *= 0.7f;
                }

                cellColor[i] = c * (1 - 0.28f * math.min(water[i], 1f));
            }
        }

        // 銹的色階：數值越大越深，超過 1 之後開始出現蝕孔
        static float3 Ramp(float r)
        {
            if (r <= 0f) return new float3(158, 165, 170);   // 裸露的鋼
            if (r <= 0.15f) return Lerp(0f, 0.15f, new float3(158, 165, 170), new float3(212, 134, 64), r);   // 亮銹
            if (r <= 0.40f) return Lerp(0.15f, 0.40f, new float3(212, 134, 64), new float3(200, 105, 42), r);
            if (r <= 0.70f) return Lerp(0.40f, 0.70f, new float3(200, 105, 42), new float3(181, 84, 28), r);  // 銹紅
            if (r <= 1.00f) return Lerp(0.70f, 1.00f, new float3(181, 84, 28), new float3(130, 60, 30), r);
            if (r <= 1.30f) return Lerp(1.00f, 1.30f, new float3(130, 60, 30), new float3(80, 42, 26), r);    // 深銹
            return Lerp(1.30f, 1.60f, new float3(80, 42, 26), new float3(50, 28, 20), r);
        }

        static float3 Lerp(float r0, float r1, float3 c0, float3 c1, float r) =>
            c0 + (c1 - c0) * math.min(1f, (r - r0) / (r1 - r0));
    }

    // 把網格放大到貼圖解析度（雙線性內插，和網頁版的 imageSmoothing 相同），再疊上細顆粒
    [BurstCompile(CompileSynchronously = true)]
    struct UpscaleJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<float3> cellColor;
        [ReadOnly] public NativeArray<byte> grainV, grainA;
        [WriteOnly, NativeDisableParallelForRestriction] public NativeArray<Color32> output;

        public void Execute(int py)
        {
            float sy = math.clamp((py + 0.5f) / Scale - 0.5f, 0f, GH - 1);
            int y0 = (int)sy, y1 = math.min(y0 + 1, GH - 1);
            float fy = sy - y0;
            int row = (TH - 1 - py) * TW;
            for (int px = 0; px < TW; px++)
            {
                float sx = math.clamp((px + 0.5f) / Scale - 0.5f, 0f, GW - 1);
                int x0 = (int)sx, x1 = math.min(x0 + 1, GW - 1);
                float fx = sx - x0;
                float3 top = math.lerp(cellColor[y0 * GW + x0], cellColor[y0 * GW + x1], fx);
                float3 bot = math.lerp(cellColor[y1 * GW + x0], cellColor[y1 * GW + x1], fx);
                float3 c = math.lerp(top, bot, fy);

                int p = py * TW + px;
                float a = grainA[p] / 255f;
                c = c * (1 - a) + (float)grainV[p] * a;
                c = math.clamp(c, 0f, 255f);
                output[row + px] = new Color32((byte)c.x, (byte)c.y, (byte)c.z, 255);
            }
        }
    }

    // 水珠：深色半透明的身體加一點反光（與網頁版 drawDrops 相同，單位是貼圖像素）
    void DrawDrops(NativeArray<Color32> output)
    {
        foreach (var d in drops)
        {
            float sz = 3 + 3 * Math.Min(d.vol, 1.5f);
            float px = (d.x + 0.5f) * Scale, py = (d.y + 0.5f) * Scale;
            Ellipse(output, px, py, sz / 2, sz * 0.65f, new float3(20, 15, 10), 45 / 255f);
            Ellipse(output, px - sz * 0.15f, py - sz * 0.25f, sz * 0.175f, sz * 0.175f, new float3(255, 255, 255), 120 / 255f);
        }
    }

    static void Ellipse(NativeArray<Color32> output, float cx, float cy, float rx, float ry, float3 col, float alpha)
    {
        for (int y = (int)Math.Floor(cy - ry); y <= (int)Math.Ceiling(cy + ry); y++)
        {
            if (y < 0 || y >= TH) continue;
            for (int x = (int)Math.Floor(cx - rx); x <= (int)Math.Ceiling(cx + rx); x++)
            {
                if (x < 0 || x >= TW) continue;
                float u = (x + 0.5f - cx) / rx, v = (y + 0.5f - cy) / ry;
                if (u * u + v * v > 1f) continue;
                int idx = (TH - 1 - y) * TW + x;
                var o = output[idx];
                output[idx] = new Color32(
                    (byte)(o.r + (col.x - o.r) * alpha), (byte)(o.g + (col.y - o.g) * alpha), (byte)(o.b + (col.z - o.b) * alpha), 255);
            }
        }
    }

    // ---------- 存檔（所有觀眾共用同一片鐵皮，重開 App 也接得上） ----------
    const int SaveMagic = 0x54535552;   // "RUST"
    const int SaveVersion = 1;

    public void Save(string path)
    {
        var tmp = path + ".tmp";
        using (var w = new BinaryWriter(File.Create(tmp)))
        {
            w.Write(SaveMagic); w.Write(SaveVersion); w.Write(seed); w.Write(envIndex); w.Write(steps); w.Write(rng.State);
            w.Write(drops.Count);
            foreach (var d in drops) { w.Write(d.x); w.Write(d.y); w.Write(d.vol); w.Write(d.iron); }
            foreach (var arr in new[] { paint, water, rust, stain })
                for (int i = 0; i < N; i++) w.Write(arr[i]);
        }
        if (File.Exists(path)) File.Delete(path);
        File.Move(tmp, path);
    }

    // 存檔的種子不同或格式不對時回傳 false，維持目前的新鐵皮
    public bool Load(string path)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var r = new BinaryReader(File.OpenRead(path));
            if (r.ReadInt32() != SaveMagic || r.ReadInt32() != SaveVersion || r.ReadInt32() != seed) return false;
            envIndex = r.ReadInt32(); steps = r.ReadInt64(); rng.State = r.ReadUInt32();
            drops.Clear();
            int dc = r.ReadInt32();
            for (int k = 0; k < dc; k++) drops.Add(new Drop { x = r.ReadInt32(), y = r.ReadInt32(), vol = r.ReadSingle(), iron = r.ReadSingle() });
            foreach (var arr in new[] { paint, water, rust, stain })
                for (int i = 0; i < N; i++) { var a = arr; a[i] = r.ReadSingle(); }
            return true;
        }
        catch (Exception e)
        {
            Debug.LogWarning("[銹] 讀取存檔失敗，從新的鐵皮開始：" + e.Message);
            Init();
            return false;
        }
    }

    // ---------- p5.js 的亂數與 noise（照原始碼重寫，同一個種子得到同一串數字） ----------
    sealed class P5Random
    {
        public uint State;
        public void SetSeed(int seed) => State = unchecked((uint)seed);
        public double Next()
        {
            State = unchecked(1664525u * State + 1013904223u);
            return State / 4294967296.0;
        }
        public double Range(double min, double max) => Next() * (max - min) + min;
    }

    sealed class P5Noise
    {
        const int YWrapB = 4, YWrap = 1 << YWrapB, ZWrapB = 8, ZWrap = 1 << ZWrapB, Size = 4095;
        readonly double[] perlin = new double[Size + 1];

        public P5Noise(int seed)
        {
            var lcg = new P5Random();
            lcg.SetSeed(seed);
            for (int i = 0; i <= Size; i++) perlin[i] = lcg.Next();
        }

        static double ScaledCosine(double i) => 0.5 * (1.0 - Math.Cos(i * Math.PI));

        public double Get(double x, double y = 0, double z = 0)
        {
            if (x < 0) x = -x;
            if (y < 0) y = -y;
            if (z < 0) z = -z;
            int xi = (int)Math.Floor(x), yi = (int)Math.Floor(y), zi = (int)Math.Floor(z);
            double xf = x - xi, yf = y - yi, zf = z - zi;
            double r = 0, ampl = 0.5;

            for (int o = 0; o < 4; o++)
            {
                int of = xi + (yi << YWrapB) + (zi << ZWrapB);
                double rxf = ScaledCosine(xf), ryf = ScaledCosine(yf);

                double n1 = perlin[of & Size];
                n1 += rxf * (perlin[(of + 1) & Size] - n1);
                double n2 = perlin[(of + YWrap) & Size];
                n2 += rxf * (perlin[(of + YWrap + 1) & Size] - n2);
                n1 += ryf * (n2 - n1);

                of += ZWrap;
                n2 = perlin[of & Size];
                n2 += rxf * (perlin[(of + 1) & Size] - n2);
                double n3 = perlin[(of + YWrap) & Size];
                n3 += rxf * (perlin[(of + YWrap + 1) & Size] - n3);
                n2 += ryf * (n3 - n2);

                n1 += ScaledCosine(zf) * (n2 - n1);
                r += n1 * ampl;
                ampl *= 0.5;
                xi <<= 1; xf *= 2;
                yi <<= 1; yf *= 2;
                zi <<= 1; zf *= 2;
                if (xf >= 1.0) { xi++; xf--; }
                if (yf >= 1.0) { yi++; yf--; }
                if (zf >= 1.0) { zi++; zf--; }
            }
            return r;
        }
    }
}
