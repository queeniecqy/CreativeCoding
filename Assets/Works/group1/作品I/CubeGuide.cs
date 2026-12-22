// 作品I：帶路的立方體（第 1 組的導覽）
//   原位：入口旁慢慢翻轉的大立方體，六面貼著組員的作品（圖片在「面/」，用同名檔案覆蓋就會更新）。
//   領取：觀眾走近（activateRadius 內）就縮小跟上，開始導覽。
//   帶路：照 stops 的順序飛到每件作品前方，把那件作品的面轉向觀眾，輕輕「呼吸」等觀眾；
//         觀眾用手把碰一下立方體（手把會震、立方體彈一下）才前往下一件。全部看完後帶觀眾回入口。
//         autoAdvanceSeconds 大於 0 時，觀眾在旁邊待這麼久也會自動前往下一件（預設 0 = 只有碰了才走）。
//   歸位：觀眾走回入口（dockRadius 內），或切換到其他組（group1 被關掉）時，回到原位。
// 觀眾位置用 OVRCameraRig 的中央眼；沒有頭盔時（編輯器測試）用 Camera.main，站在立方體旁按 E 代替用手把碰。

using System;
using System.Collections.Generic;
using UnityEngine;

[DisallowMultipleComponent]
public class CubeGuide : MonoBehaviour
{
    [Serializable]
    public class Stop
    {
        public string name;
        [Tooltip("作品的展板；立方體會停在它正面前方")] public Transform work;
        [Tooltip("立方體上代表這件作品的面（面_作品名）")] public Transform face;
        [Tooltip("停在展板正面前方多遠（公尺）")] public float standOff = 1.1f;
    }

    [Header("參觀順序")]
    public List<Stop> stops = new List<Stop>();
    [Tooltip("帶回入口時朝向觀眾的面（組名）")]
    public Transform titleFace;

    [Header("入口")]
    [Tooltip("觀眾走到原位多近（公尺，水平距離）就開始導覽")]
    public float activateRadius = 1.2f;
    [Tooltip("歸位後觀眾要先離開這麼遠，才會再被領取（避免一歸位就又跟上）")]
    public float rearmRadius = 2.5f;
    [Tooltip("導覽途中觀眾走回原位多近就歸位")]
    public float dockRadius = 1.2f;

    [Header("帶路")]
    [Tooltip("觀眾走到停留點多近算在旁邊（自動前往與編輯器按 E 用）")]
    public float arriveRadius = 1.8f;
    [Tooltip("大於 0：觀眾在旁邊待這麼多秒也會自動前往下一件。0 = 只有碰了才走")]
    public float autoAdvanceSeconds = 0f;
    [Tooltip("帶路時立方體的邊長（公尺）")]
    public float guideSize = 0.18f;
    [Tooltip("停留點最高到 group1 座標的這個高度（地板 y≈0.32；2.0 約離地 1.7 m，手把碰得到）。天花板的作品H 靠這個降下來")]
    public float maxStopHeight = 2.0f;
    [Tooltip("移動的最高速度（公尺／秒）")]
    public float maxSpeed = 1.2f;
    public float bobAmplitude = 0.03f;

    [Header("接觸")]
    [Tooltip("從手把錨點往前多遠算是「前端」（公尺），和作品F、G 一樣")]
    public float tipOffset = 0.07f;
    [Tooltip("前端離立方體表面多近就算碰到（公尺）")]
    public float touchMargin = 0.05f;
    [Range(0f, 1f)] public float touchVibration = 0.6f;
    [Tooltip("等觀眾碰的時候，立方體一縮一放的幅度")]
    public float waitPulse = 0.06f;

    [Header("原位")]
    public Vector3 tumbleDegreesPerSecond = new Vector3(5f, 14f, 3f);

    enum State { Docked, Leading, Returning }
    State state = State.Docked;
    int stopIndex;
    float dwell;
    bool armed = true, leftEntrance, recorded, waiting, wasTouching;
    Vector3 dockLocalPos, dockLocalScale, velocity;
    Quaternion dockLocalRot;
    Transform head;
    OVRCameraRig rig;
    OVRInput.Controller buzzing = OVRInput.Controller.None;
    float buzzTime;

    public string StateName => state == State.Leading && stopIndex < stops.Count
        ? "帶路：" + stops[stopIndex].name + (waiting ? "（等觀眾碰一下）" : "")
        : state.ToString();

    void Awake()
    {
        dockLocalPos = transform.localPosition;
        dockLocalRot = transform.localRotation;
        dockLocalScale = transform.localScale;
        recorded = true;
    }

    // 切換到其他組（group1 被關掉）：回到原位，等下一位觀眾
    void OnDisable()
    {
        if (!recorded) return;
        transform.localPosition = dockLocalPos;
        transform.localRotation = dockLocalRot;
        transform.localScale = dockLocalScale;
        state = State.Docked;
        velocity = Vector3.zero;
        armed = true;
        waiting = wasTouching = false;
        StopBuzz();
    }

    Vector3 DockWorld => transform.parent != null ? transform.parent.TransformPoint(dockLocalPos) : dockLocalPos;

    Transform Head()
    {
        if (head != null && head.gameObject.activeInHierarchy) return head;
        if (rig == null) rig = FindAnyObjectByType<OVRCameraRig>();
        if (UnityEngine.XR.XRSettings.isDeviceActive && rig != null && rig.centerEyeAnchor != null) head = rig.centerEyeAnchor;
        else if (Camera.main != null) head = Camera.main.transform;
        return head;
    }

    static float Flat(Vector3 a, Vector3 b) { a.y = 0f; b.y = 0f; return Vector3.Distance(a, b); }

    void Update()
    {
        var h = Head();
        if (h == null) return;
        var headPos = h.position;
        float toDock = Flat(headPos, DockWorld);
        float dt = Time.deltaTime;
        if (buzzing != OVRInput.Controller.None && (buzzTime -= dt) <= 0f) StopBuzz();

        if (state == State.Docked)
        {
            // 回到原位的大小與位置，慢慢翻轉
            transform.position = Vector3.SmoothDamp(transform.position, DockWorld, ref velocity, 0.6f, maxSpeed * 2f);
            transform.localScale = Vector3.Lerp(transform.localScale, dockLocalScale, 1f - Mathf.Exp(-3f * dt));
            transform.Rotate(tumbleDegreesPerSecond * dt, Space.Self);

            if (!armed && toDock > rearmRadius) armed = true;
            if (armed && toDock < activateRadius && stops.Count > 0)
            {
                state = State.Leading;
                stopIndex = 0;
                dwell = 0f;
                armed = false;
                leftEntrance = false;
            }
            return;
        }

        // 觀眾離開過入口之後再走回來：歸位
        if (toDock > rearmRadius) leftEntrance = true;
        if (leftEntrance && toDock < dockRadius) { state = State.Docked; waiting = false; return; }

        Vector3 target;
        Transform show;
        if (state == State.Leading)
        {
            var s = stops[stopIndex];
            if (s.work == null) { Next(); return; }
            target = ReachableHeight(s.work.position + s.work.forward * s.standOff);   // 展板 +Z 朝向觀眾
            show = s.face != null ? s.face : titleFace;
            waiting = Vector3.Distance(transform.position, target) < 0.3f;   // 到站了，等觀眾碰
            bool touched = Touched(headPos);
            if (waiting && touched)
            {
                Next();
                transform.localScale = Vector3.one * guideSize * 1.35f;   // 彈一下，之後縮回帶路的大小
            }
            else if (waiting && autoAdvanceSeconds > 0f && Flat(headPos, target) < arriveRadius)
            {
                dwell += dt;
                if (dwell >= autoAdvanceSeconds) Next();
            }
        }
        else
        {
            target = DockWorld + Vector3.up * 0.25f;   // 在入口上方等觀眾走回來
            show = titleFace;
        }

        target += Vector3.up * (Mathf.Sin(Time.time * 1.6f) * bobAmplitude);
        transform.position = Vector3.SmoothDamp(transform.position, target, ref velocity, 0.7f, maxSpeed);
        float size = guideSize * (waiting && state == State.Leading ? 1f + waitPulse * Mathf.Sin(Time.time * 4f) : 1f);   // 等人時輕輕呼吸
        transform.localScale = Vector3.Lerp(transform.localScale, Vector3.one * size, 1f - Mathf.Exp(-4f * dt));
        if (show != null) FaceToward(show, headPos - transform.position, dt);
    }

    void Next()
    {
        dwell = 0f;
        waiting = false;
        stopIndex++;
        if (stopIndex >= stops.Count) state = State.Returning;
    }

    // 停留點不要高過 maxStopHeight（group1 座標），觀眾才碰得到
    Vector3 ReachableHeight(Vector3 world)
    {
        var group = transform.parent != null ? transform.parent.parent : null;   // 展板 → 作品I → group1
        if (group == null) return world;
        var local = group.InverseTransformPoint(world);
        local.y = Mathf.Min(local.y, maxStopHeight);
        return group.TransformPoint(local);
    }

    // 這一幀「剛碰到」立方體（手把前端進入立方體表面外 touchMargin 內；一直貼著不會重複算）
    bool Touched(Vector3 headPos)
    {
        bool now = false;
        var who = OVRInput.Controller.None;
        float reach = transform.lossyScale.x * 0.6f + touchMargin;   // 立方體半邊長多一點（角落也碰得到）
        if (UnityEngine.XR.XRSettings.isDeviceActive && rig != null)
        {
            foreach (var (anchor, ctrl) in new[] { (rig.leftControllerAnchor, OVRInput.Controller.LTouch), (rig.rightControllerAnchor, OVRInput.Controller.RTouch) })
            {
                if (anchor == null || !OVRInput.IsControllerConnected(ctrl)) continue;
                var tip = anchor.position + anchor.forward * tipOffset;
                if (Vector3.Distance(tip, transform.position) < reach) { now = true; who = ctrl; break; }
            }
        }
#if ENABLE_INPUT_SYSTEM
        else if (Application.isEditor)
        {
            var k = UnityEngine.InputSystem.Keyboard.current;
            now = k != null && k.eKey.isPressed && Flat(headPos, transform.position) < arriveRadius;   // 編輯器：站在旁邊按 E
        }
#endif
        bool rising = now && !wasTouching;
        wasTouching = now;
        if (rising && who != OVRInput.Controller.None)
        {
            StopBuzz();
            OVRInput.SetControllerVibration(1f, touchVibration, who);
            buzzing = who;
            buzzTime = 0.12f;
        }
        return rising;
    }

    void StopBuzz()
    {
        if (buzzing == OVRInput.Controller.None) return;
        OVRInput.SetControllerVibration(0f, 0f, buzzing);
        buzzing = OVRInput.Controller.None;
    }

    // 讓指定的面朝向觀眾，而且圖片保持正立
    void FaceToward(Transform face, Vector3 dir, float dt)
    {
        if (dir.sqrMagnitude < 1e-4f) return;
        var n = face.localPosition.normalized;              // 面在立方體上的朝外方向
        var up = face.localRotation * Vector3.up;           // 面上圖片的「上」
        var want = Quaternion.LookRotation(dir.normalized, Vector3.up) * Quaternion.Inverse(Quaternion.LookRotation(n, up));
        transform.rotation = Quaternion.Slerp(transform.rotation, want, 1f - Mathf.Exp(-3f * dt));
    }
}
