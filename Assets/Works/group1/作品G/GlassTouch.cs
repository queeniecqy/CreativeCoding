// 作品G 玻璃 —— 觀眾在頭盔裡的操作（不改組員的 StainedGlass.cs，掛在 group1/作品G 上）
//   敲碎：手把前端碰到玻璃，前端底下那一片就碎掉，手把震一下。手貼著玻璃滑過去，一路碎過去。
//   碎片：MRUK 偵測到的房間表面沒有碰撞體，所以作品G 底下放了看不見的「碎片地板」與「碎片牆面」接住碎片。
//   復原：最後一次碎掉之後 restoreDelay 秒沒有再碎，或切換到其他組再切回來，整片玻璃重新長回來。
// 玻璃本身由 StainedGlass 在執行時自動裝到作品G（見它的 InstallExhibit），這裡只負責找到它。
// Mac 的編輯器裡沒有頭盔時，StainedGlass 自己的滑鼠左鍵就能敲碎，復原一樣有效。

using UnityEngine;

[DisallowMultipleComponent]
public class GlassTouch : MonoBehaviour
{
    [Header("手把")]
    [Tooltip("從手把錨點往前多遠算是「前端」（公尺），和作品F 的銹一樣")]
    public float tipOffset = 0.07f;
    [Tooltip("前端在玻璃前方多近就算碰到（公尺）")]
    public float touchFront = 0.03f;
    [Tooltip("前端穿進玻璃多深以內仍算碰到（公尺）；玻璃後面幾公分就是真的牆")]
    public float touchBehind = 0.06f;
    [Range(0f, 1f)] public float vibration = 0.7f;
    public float vibrationSeconds = 0.08f;

    [Header("復原")]
    [Tooltip("最後一次碎掉後幾秒沒有再碎，就整片復原（要比碎片存在的時間長，舊碎片才會先消失）")]
    public float restoreDelay = 30f;

    StainedGlass glass;
    OVRCameraRig rig;
    int total, intact;
    float lastBreak, nextCount;
    bool restoreOnShow;
    readonly RaycastHit[] hits = new RaycastHit[8];
    readonly Hand left = new Hand { ctrl = OVRInput.Controller.LTouch };
    readonly Hand right = new Hand { ctrl = OVRInput.Controller.RTouch };

    class Hand
    {
        public OVRInput.Controller ctrl;
        public float? lastDepth;
        public float buzz;
    }

    public StainedGlass Glass => glass != null ? glass : glass = GetComponentInChildren<StainedGlass>();

    void Update()
    {
        if (Glass == null) return;
        if (restoreOnShow) { restoreOnShow = false; RestoreNow(); return; }

        if (UnityEngine.XR.XRSettings.isDeviceActive)
        {
            if (rig == null) rig = FindAnyObjectByType<OVRCameraRig>();
            if (rig != null)
            {
                Controller(rig.leftControllerAnchor, left);
                Controller(rig.rightControllerAnchor, right);
            }
        }

        // 不管是手把、滑鼠還是之後別的方式敲碎的，都靠數完整的玻璃片來判斷要不要復原
        if (Time.time >= nextCount)
        {
            nextCount = Time.time + 0.5f;
            int n = CountIntact();
            if (n > total) total = n;              // StainedGlass 的 Start 可能比這裡晚一幀才建好
            if (n < intact) lastBreak = Time.time;
            intact = n;
            if (total > 0 && intact < total && Time.time - lastBreak > restoreDelay) RestoreNow();
        }
    }

    void Controller(Transform anchor, Hand h)
    {
        if (anchor == null || !OVRInput.IsControllerConnected(h.ctrl)) { Stop(h); h.lastDepth = null; return; }

        var tip = anchor.position + anchor.forward * tipOffset;
        if (TouchAt(tip, h.lastDepth, out float depth)) { OVRInput.SetControllerVibration(1f, vibration, h.ctrl); h.buzz = vibrationSeconds; }
        h.lastDepth = depth;

        if (h.buzz > 0f && (h.buzz -= Time.deltaTime) <= 0f) Stop(h);
    }

    /// <summary>
    /// 前端在 tip：貼著玻璃（或這一幀從前方穿過玻璃）就把前端底下那一片打碎。
    /// 有碎到東西回傳 true。depth 是前端到玻璃面的距離，正值 = 在展場這一側。
    /// </summary>
    public bool TouchAt(Vector3 tip, float? lastDepth, out float depth)
    {
        depth = float.PositiveInfinity;
        if (Glass == null) return false;
        var t = glass.transform;
        var n = t.forward;   // 玻璃朝展場那一面
        depth = Vector3.Dot(tip - t.position, n);
        bool touching = depth < touchFront && depth > -touchBehind;
        bool swept = lastDepth.HasValue && lastDepth.Value >= touchFront && depth <= -touchBehind;   // 揮太快，一幀就穿過去
        if (!touching && !swept) return false;

        // 從前端正前方往玻璃打一條短射線，找前端底下那一片（略過正在掉的碎片）
        var onGlass = tip - n * depth;
        int count = Physics.RaycastNonAlloc(new Ray(onGlass + n * 0.2f, -n), hits, 0.4f, ~0, QueryTriggerInteraction.Ignore);
        for (int i = 0; i < count; i++)
        {
            var c = hits[i].collider;
            if (c == null || c.transform.parent != t) continue;
            glass.Break(c, hits[i].point);
            lastBreak = Time.time;
            return true;
        }
        return false;
    }

    /// <summary>把整片玻璃換成一片新的。舊的先藏起來，等它的碎片都消失了才刪掉（碎片還在用它的材質）。</summary>
    public void RestoreNow()
    {
        if (Glass == null) return;
        var old = glass;
        var mount = old.transform;
        var fresh = new GameObject(mount.name).transform;
        fresh.SetParent(mount.parent, false);
        fresh.SetLocalPositionAndRotation(mount.localPosition, mount.localRotation);
        fresh.localScale = mount.localScale;
        var g = fresh.gameObject.AddComponent<StainedGlass>();
        JsonUtility.FromJsonOverwrite(JsonUtility.ToJson(old), g);   // 尺寸、顏色等公開設定照抄

        mount.gameObject.SetActive(false);
        if (Application.isPlaying) Destroy(mount.gameObject, old.shardLifetime + 1f);
        else DestroyImmediate(mount.gameObject);

        glass = g;
        intact = total;   // 新的那片下一幀建好
        nextCount = Time.time + 0.5f;
    }

    int CountIntact()
    {
        int n = 0;
        foreach (Transform c in glass.transform)
            if (c.gameObject.activeSelf && c.TryGetComponent<MeshCollider>(out _)) n++;
        return n;
    }

    // 切換到其他組：這時不能改階層，記下來，下次這組顯示時第一幀再復原
    void OnDisable()
    {
        Stop(left); Stop(right);
        left.lastDepth = right.lastDepth = null;
        if (glass != null && total > 0 && CountIntact() < total) restoreOnShow = true;
    }

    static void Stop(Hand h)
    {
        if (h.buzz != 0f) { OVRInput.SetControllerVibration(0f, 0f, h.ctrl); h.buzz = 0f; }
    }
}
