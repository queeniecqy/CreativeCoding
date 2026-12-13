using System;
using System.Collections.Generic;
using UnityEngine;

/// <summary>
/// 展板／說明牌用的薄板網格（大小同內建 Cube，±0.5）。
/// 內建 Cube 從 -Z 那側看過去，貼圖是上下左右都顛倒的（轉了 180°），只有 +Z 那側是正的；
/// 這個網格前後兩面從外面看都是正的：同一張圖，正面看、繞到背面看都不會倒。
/// 側邊取圖片最外圈的顏色。
/// 專案裡存成 Meshes/展板.asset；這裡的程式是同一份，讓 App 執行時也能把學生新加的 Cube 板子換掉。
/// </summary>
public static class ExhibitBoardMesh
{
    public const string MeshName = "展板";
    static Mesh shared;

    public static Mesh Shared => shared != null ? shared : (shared = Build());

    /// 板子還在用內建 Cube 時換成雙面正確的網格；回傳是否有換
    public static bool Fix(MeshFilter mf)
    {
        if (mf == null || mf.sharedMesh == null || mf.sharedMesh.name != "Cube") return false;
        mf.sharedMesh = Shared;
        return true;
    }

    public static Mesh Build()
    {
        var v = new List<Vector3>(); var n = new List<Vector3>(); var uv = new List<Vector2>(); var tri = new List<int>();

        // Face(法線, 右, 上)：從外面看過去，右 = 畫面右邊、上 = 畫面上面
        void Face(Vector3 normal, Vector3 right, Vector3 up, Func<Vector3, Vector2> map)
        {
            int i = v.Count; var c = normal * 0.5f;
            foreach (var (sx, sy) in new[] { (-1, -1), (-1, 1), (1, 1), (1, -1) })
            {
                var p = c + right * 0.5f * sx + up * 0.5f * sy;
                v.Add(p); n.Add(normal); uv.Add(map(p));
            }
            tri.AddRange(new[] { i, i + 1, i + 2, i, i + 2, i + 3 }); // 從外面看順時針 = Unity 的正面
        }

        Face(Vector3.back, Vector3.right, Vector3.up, p => new Vector2(p.x + 0.5f, p.y + 0.5f));   // -Z 面：內建 Cube 這面是倒的，這裡改成正的
        Face(Vector3.forward, Vector3.left, Vector3.up, p => new Vector2(0.5f - p.x, p.y + 0.5f)); // +Z 面：從這側看也是正的（看起來和內建 Cube 一樣）
        Face(Vector3.right, Vector3.forward, Vector3.up, p => new Vector2(1f, p.y + 0.5f));
        Face(Vector3.left, Vector3.back, Vector3.up, p => new Vector2(0f, p.y + 0.5f));
        Face(Vector3.up, Vector3.right, Vector3.forward, p => new Vector2(p.x + 0.5f, 1f));
        Face(Vector3.down, Vector3.right, Vector3.back, p => new Vector2(p.x + 0.5f, 0f));

        var m = new Mesh { name = MeshName };
        m.SetVertices(v); m.SetNormals(n); m.SetUVs(0, uv); m.SetTriangles(tri, 0);
        m.RecalculateTangents(); m.RecalculateBounds();
        return m;
    }
}
