// 銹 —— 觀眾在頭盔裡的操作
//   刮漆：手把前端碰到鐵皮就刮掉油漆，手把會跟著震動。
//   滴水：手把在鐵皮前方時按住 A（右手）或 X（左手），水會從對準的位置往下流。
//         不用扳機：助教把「切換展廳」綁在右手扳機（GroupSwitcherOVR），按扳機會被切到下一組。
// 在 Mac 的 Unity 編輯器裡沒有頭盔時，改用滑鼠：左鍵拖曳刮漆、右鍵按住滴水。

using UnityEngine;

[RequireComponent(typeof(RustSheet))]
public class RustInput : MonoBehaviour
{
    [Header("手把")]
    [Tooltip("從手把錨點往前多遠算是「前端」（公尺）")]
    public float tipOffset = 0.07f;
    [Tooltip("前端在鐵皮前方多近就算碰到（公尺）")]
    public float touchFront = 0.03f;
    [Tooltip("前端穿進鐵皮多深以內仍算在刮（公尺）")]
    public float touchBehind = 0.06f;
    [Tooltip("滴水時手把離鐵皮最遠多少（公尺）")]
    public float dripReach = 0.8f;
    public float dripInterval = 0.1f;
    [Range(0f, 1f)] public float scratchVibration = 0.35f;

    [Header("編輯器")]
    public bool mouseInEditor = true;

    RustSheet sheet;
    OVRCameraRig rig;
    readonly Hand left = new Hand { ctrl = OVRInput.Controller.LTouch };
    readonly Hand right = new Hand { ctrl = OVRInput.Controller.RTouch };
    readonly Hand mouse = new Hand();

    class Hand
    {
        public OVRInput.Controller ctrl;
        public Vector3? last;
        public float dripTimer;
        public bool buzzing;
    }

    void Awake() => sheet = GetComponent<RustSheet>();

    void Update()
    {
        if (!sheet.Ready) return;
        if (rig == null) rig = FindAnyObjectByType<OVRCameraRig>();

        if (UnityEngine.XR.XRSettings.isDeviceActive && rig != null)
        {
            Controller(rig.leftControllerAnchor, left);
            Controller(rig.rightControllerAnchor, right);
        }
#if UNITY_EDITOR
        else if (mouseInEditor) Mouse();
#endif
    }

    void Controller(Transform anchor, Hand h)
    {
        if (anchor == null || !OVRInput.IsControllerConnected(h.ctrl)) { Release(h); return; }

        var tip = anchor.position + anchor.forward * tipOffset;
        bool inside = sheet.WorldToGrid(tip, out _, out float depth);

        // 刮漆：前端貼著鐵皮
        if (inside && depth < touchFront && depth > -touchBehind)
        {
            sheet.Scratch(h.last ?? tip, tip);
            h.last = tip;
            OVRInput.SetControllerVibration(0.5f, scratchVibration, h.ctrl);
            h.buzzing = true;
        }
        else Release(h);

        // 滴水：前端在鐵皮前方，按住 A／X（Button.One 對左手是 X、對右手是 A）
        bool dripHeld = OVRInput.Get(OVRInput.Button.One, h.ctrl);
        Drip(h, dripHeld && inside && depth > -touchBehind && depth < dripReach, tip);
    }

    void Release(Hand h)
    {
        h.last = null;
        if (h.buzzing) { OVRInput.SetControllerVibration(0f, 0f, h.ctrl); h.buzzing = false; }
    }

    void Drip(Hand h, bool held, Vector3 at)
    {
        if (!held) { h.dripTimer = dripInterval; return; }   // 一按下就先滴一顆
        h.dripTimer += Time.deltaTime;
        if (h.dripTimer < dripInterval) return;
        h.dripTimer = 0f;
        sheet.Drip(at);
    }

#if UNITY_EDITOR
    void Mouse()
    {
        var cam = Camera.main;
        var m = UnityEngine.InputSystem.Mouse.current;
        if (cam == null || m == null) return;

        var ray = cam.ScreenPointToRay(m.position.ReadValue());
        var plane = new Plane(transform.forward, transform.position);
        if (!plane.Raycast(ray, out float dist)) { mouse.last = null; return; }
        var p = ray.GetPoint(dist);

        if (m.leftButton.isPressed) { sheet.Scratch(mouse.last ?? p, p); mouse.last = p; }
        else mouse.last = null;
        Drip(mouse, m.rightButton.isPressed, p);
    }
#endif

    void OnDisable()
    {
        Release(left);
        Release(right);
    }
}
