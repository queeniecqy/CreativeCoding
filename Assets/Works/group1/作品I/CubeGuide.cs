// 作品I：帶路的立方體（第 1 組的導覽）
//   原位：入口旁慢慢翻轉的大立方體，六面貼著組員的作品（圖片在「面/」，用同名檔案覆蓋就會更新）。
//   領取：觀眾走近（activateRadius 內）就縮小跟上，開始導覽。
//   帶路：照 stops 的順序飛到每件作品前方等觀眾；觀眾走到了（arriveRadius 內），就把那件作品的面轉向觀眾，
//         停留 dwellSeconds 秒後前往下一件。全部看完後帶觀眾回入口。
//   歸位：觀眾走回入口（dockRadius 內），或切換到其他組（group1 被關掉）時，回到原位。
// 觀眾位置用 OVRCameraRig 的中央眼；沒有頭盔時（編輯器測試）用 Camera.main。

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
    [Tooltip("觀眾走到停留點多近算到達")]
    public float arriveRadius = 1.8f;
    [Tooltip("到達後停留幾秒再前往下一件")]
    public float dwellSeconds = 10f;
    [Tooltip("帶路時立方體的邊長（公尺）")]
    public float guideSize = 0.25f;
    [Tooltip("移動的最高速度（公尺／秒）")]
    public float maxSpeed = 1.2f;
    public float bobAmplitude = 0.03f;

    [Header("原位")]
    public Vector3 tumbleDegreesPerSecond = new Vector3(5f, 14f, 3f);

    enum State { Docked, Leading, Returning }
    State state = State.Docked;
    int stopIndex;
    float dwell;
    bool armed = true, leftEntrance, recorded;
    Vector3 dockLocalPos, dockLocalScale, velocity;
    Quaternion dockLocalRot;
    Transform head;

    public string StateName => state == State.Leading && stopIndex < stops.Count ? "帶路：" + stops[stopIndex].name : state.ToString();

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
    }

    Vector3 DockWorld => transform.parent != null ? transform.parent.TransformPoint(dockLocalPos) : dockLocalPos;

    Transform Head()
    {
        if (head != null && head.gameObject.activeInHierarchy) return head;
        var rig = FindAnyObjectByType<OVRCameraRig>();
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
        if (leftEntrance && toDock < dockRadius) { state = State.Docked; return; }

        Vector3 target;
        Transform show;
        if (state == State.Leading)
        {
            var s = stops[stopIndex];
            if (s.work == null) { Next(); return; }
            target = s.work.position + s.work.forward * s.standOff;   // 展板 +Z 朝向觀眾
            show = s.face != null ? s.face : titleFace;
            if (Flat(headPos, target) < arriveRadius && Vector3.Distance(transform.position, target) < 0.3f)
            {
                dwell += dt;
                if (dwell >= dwellSeconds) Next();
            }
        }
        else
        {
            target = DockWorld + Vector3.up * 0.25f;   // 在入口上方等觀眾走回來
            show = titleFace;
        }

        target += Vector3.up * (Mathf.Sin(Time.time * 1.6f) * bobAmplitude);
        transform.position = Vector3.SmoothDamp(transform.position, target, ref velocity, 0.7f, maxSpeed);
        transform.localScale = Vector3.Lerp(transform.localScale, Vector3.one * guideSize, 1f - Mathf.Exp(-4f * dt));
        if (show != null) FaceToward(show, headPos - transform.position, dt);
    }

    void Next()
    {
        dwell = 0f;
        stopIndex++;
        if (stopIndex >= stops.Count) state = State.Returning;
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
