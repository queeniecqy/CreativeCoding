// 展場裡的「走進作品」入口：觀眾走到金色圓圈上、站幾秒，頭盔就用瀏覽器打開《天人合壹》。
// 不需要接任何按鈕或互動元件，掛上去就會動。只用到 Unity 內建功能，沒有用到其他套件。
//
// 怎麼用（在 Unity 裡）：
//   1. 把同一個資料夾裡的「入口」prefab 拖到 Hierarchy 的 group3 → 作品C 上面（變成它的子物件）。
//      「入口」裡面已經有四樣東西，這支腳本掛在最外層的「入口」上，網址也填好了：
//        圓圈   ── 地上的金色圓圈，觀眾要站上來的地方
//        箭頭   ── 浮在圓圈上方，一直上下跳、慢慢轉，吸引觀眾走過來
//        立牌   ── 圓圈後面的說明牌，寫「站上圓圈 3 秒，走進《天人合壹》」
//        提示牌 ── 平常是關掉的（灰色）。觀眾一站進圓圈，它會自己出現在觀眾眼前，
//                  上面有倒數條，並且告訴觀眾接下來會跳出瀏覽器、要按哪一顆按鈕
//   2. 位置不對的話，選最外層的「入口」，用移動工具整組移到展板旁邊的空地（圓圈要貼著地板）。
//      立牌要跟展板朝同一個方向（面向觀眾）。只有圓圈的水平位置會影響觸發，高度不影響。
//   3. Ctrl+S 存檔，重新 Build 到頭盔（這是程式，不像圖片可以直接換，一定要重新打包才會生效）。
//
// 如果「入口」prefab 匯入有問題，也可以自己做一個最簡單的，兩分鐘：
//   Hierarchy 在 作品C 上按右鍵 → 3D Object → Cylinder，Scale 設成 1.1 / 0.01 / 1.1，
//   移除它的 Capsule Collider，再把這支腳本拖上去就好
//   （Circle、Arrow、Prompt、Progress Bar 四個欄位留空沒關係，只是少了箭頭和提示牌）。
//
// 先在電腦上測：按 Play，在 Scene 視窗把攝影機（Hierarchy 裡的 [BuildingBlock] Camera Rig）
//   「從圓圈外面」拖到圓圈上，等 3 秒，電腦的瀏覽器跳出作品網頁就代表成功。
//   （一開始就站在圈裡不會觸發，要先在圈外待 1 秒以上。）
//   如果站上去沒反應：把 Camera Rig 底下的 CenterEyeAnchor 拖到這個腳本的 Visitor Head 欄位。
//
// 想改成「按按鈕才打開」也可以：把下面的 Radius 設成 0，再把按鈕的按下事件接到 Open()。
//
// 觀眾走進圓圈之後：展場會暫停，頭盔跳出瀏覽器；按網頁上的「走進天人合壹」就進入作品。
// 看完按右手把的 Meta 鍵，再點展場 App，就能回到展場。
// 前提：頭盔要連得上網路。
using UnityEngine;

public class OpenMyWorld : MonoBehaviour
{
    // ───────── 設定（在 Inspector 也能改）─────────
    [Tooltip("作品的網址，一定要是 https:// 開頭")]
    public string url = "https://ryan234r32.github.io/tian-ren-he-yi/";

    [Tooltip("觀眾的頭離圓圈中心多近算「站進來了」（公尺，只算水平距離）。設成 0 = 關掉走近觸發，只靠按鈕呼叫 Open()")]
    public float radius = 0.55f;

    [Tooltip("要站幾秒才打開")]
    public float holdSeconds = 3f;

    [Tooltip("要連續離開圓圈幾秒，才算「真的走開了」。避免頭盔定位跳一下就重複打開")]
    public float leaveSeconds = 1f;

    [Tooltip("觀眾的頭（Camera Rig 裡的 CenterEyeAnchor）。留空會自動用場景的 Main Camera")]
    public Transform visitorHead;

    [Tooltip("倒數時讓圓圈慢慢變大，觀眾才知道有反應。不想要就取消勾選")]
    public bool growWhileWaiting = true;

    [Header("畫面上的提示（四個都可以留空）")]
    [Tooltip("地上的圓圈。留空 = 用這個物件自己")]
    public Transform circle;

    [Tooltip("圓圈上方的箭頭：會一直上下跳、慢慢轉，吸引觀眾走過來")]
    public Transform arrow;

    [Tooltip("提示牌：觀眾一站進圓圈，就出現在他眼前，並且慢慢跟著他的視線")]
    public Transform prompt;

    [Tooltip("提示牌上的倒數條：倒數時由左往右長出來")]
    public Transform progressBar;

    [Tooltip("倒數到最後，圓圈會變成這個比較亮的顏色")]
    public Color brightColor = new Color(1f, 0.95f, 0.75f, 1f);

    // ───────── 以下是程式自己用的，不用改 ─────────
    float timer;          // 已經在圈裡站了幾秒
    float outsideTimer;   // 已經連續在圈外幾秒
    bool waitForLeave;    // 打開過一次後，要先走出去再走回來，才會再打開
    bool warned;          // 「找不到觀眾的頭」的提示只講一次

    Vector3 circleStartScale;   // 圓圈原本的大小
    Material circleMaterial;    // 圓圈自己專用的一份材質（改它的顏色不會影響箭頭和倒數條）
    bool hasBaseColor;          // 這個材質有沒有「底色」可以改
    bool hasGlow;               // 這個材質有沒有「自發光」可以改
    Color circleStartColor;     // 圓圈原本的底色
    Color circleStartGlow;      // 圓圈原本的自發光
    Vector3 barFullScale;       // 倒數條跑滿時的大小
    Vector3 barStartPos;        // 倒數條跑滿時的位置
    Vector3 arrowStartPos;      // 箭頭原本的位置

    void Awake()
    {
        if (circle == null) circle = transform;
        circleStartScale = circle.localScale;

        Renderer circleRenderer = circle.GetComponent<Renderer>();
        if (circleRenderer != null)
        {
            circleMaterial = circleRenderer.material;
            hasBaseColor = circleMaterial.HasProperty("_BaseColor");
            hasGlow = circleMaterial.HasProperty("_EmissionColor");
            if (hasBaseColor) circleStartColor = circleMaterial.GetColor("_BaseColor");
            if (hasGlow) circleStartGlow = circleMaterial.GetColor("_EmissionColor");
        }

        if (progressBar != null)
        {
            barFullScale = progressBar.localScale;
            barStartPos = progressBar.localPosition;
        }
        if (arrow != null) arrowStartPos = arrow.localPosition;

        ShowProgress(0f);
        HidePrompt();
    }

    void OnEnable()
    {
        timer = 0f;
        outsideTimer = 0f;
        waitForLeave = true;
    }

    void OnDisable()
    {
        // 提示牌不在這裡關：Unity 不允許在物件被停用的當下再去開關它的子物件。
        // 重新啟用後倒數一定從 0 開始，Update 第一格就會把提示牌關掉。
        ShowProgress(0f);
    }

    void OnDestroy()
    {
        if (circleMaterial != null) Destroy(circleMaterial);
    }

    void Update()
    {
        AnimateArrow();

        Transform head = radius > 0f ? FindHead() : null; // Radius 設成 0 = 關掉走近觸發
        float progress = UpdateTimer(head);
        ShowProgress(progress);
        UpdatePrompt(head, progress);
    }

    // 找出觀眾的頭。找不到就回傳 null，並且在 Console 提醒一次。
    Transform FindHead()
    {
        if (visitorHead != null) return visitorHead;
        if (Camera.main != null) return Camera.main.transform;

        if (!warned)
        {
            warned = true;
            Debug.LogWarning("[OpenMyWorld] 找不到觀眾的頭：請把 Camera Rig 底下的 CenterEyeAnchor 拖到 Visitor Head 欄位。", this);
        }
        return null;
    }

    // 算出倒數進度：0 = 還沒開始，1 = 站滿了。站滿的那一刻會打開網頁。
    float UpdateTimer(Transform head)
    {
        if (head == null) return 0f;

        Vector3 offset = head.position - circle.position;
        offset.y = 0f;
        bool inside = offset.magnitude <= radius;

        if (!inside)
        {
            timer = 0f;
            outsideTimer += Time.deltaTime;
            if (outsideTimer >= leaveSeconds) waitForLeave = false;
        }
        else
        {
            outsideTimer = 0f;
            if (!waitForLeave)
            {
                timer += Time.deltaTime;
                if (timer >= holdSeconds) Open();
            }
        }

        return holdSeconds > 0f ? Mathf.Clamp01(timer / holdSeconds) : 0f;
    }

    // 把倒數進度畫出來：圓圈變大變亮、倒數條變長。progress 是 0 到 1。
    void ShowProgress(float progress)
    {
        if (circle == null) return;

        if (growWhileWaiting) circle.localScale = circleStartScale * (1f + 0.25f * progress);

        if (circleMaterial != null)
        {
            if (hasBaseColor) circleMaterial.SetColor("_BaseColor", Color.Lerp(circleStartColor, brightColor, progress));
            if (hasGlow) circleMaterial.SetColor("_EmissionColor", Color.Lerp(circleStartGlow, brightColor, progress));
        }

        if (progressBar != null)
        {
            // 寬度從 0 長到原本的寬度；觀眾看過去的左邊固定不動，往右長。
            // （提示牌是面向觀眾的，所以觀眾的左邊是提示牌自己的 +X 那一側。）
            Vector3 barScale = barFullScale;
            barScale.x = barFullScale.x * progress;
            progressBar.localScale = barScale;

            Vector3 barPos = barStartPos;
            barPos.x = barStartPos.x + barFullScale.x * (1f - progress) * 0.5f;
            progressBar.localPosition = barPos;
        }
    }

    // 提示牌：倒數中才出現，放在觀眾眼前 0.8 公尺、比眼睛低一點的地方，慢慢跟著視線轉。
    void UpdatePrompt(Transform head, float progress)
    {
        if (prompt == null) return;

        if (head == null || progress <= 0f)
        {
            HidePrompt();
            return;
        }

        Vector3 forward = head.forward; // 觀眾面向哪邊（只看水平方向）
        forward.y = 0f;
        if (forward.sqrMagnitude < 0.0001f) forward = transform.forward;
        forward.Normalize();

        Vector3 target = head.position + forward * 0.8f;
        target.y = head.position.y - 0.12f;

        if (!prompt.gameObject.activeSelf)
        {
            prompt.gameObject.SetActive(true);
            prompt.position = target; // 剛出現：直接放到眼前
        }
        else
        {
            prompt.position = Vector3.Lerp(prompt.position, target, 1f - Mathf.Exp(-6f * Time.deltaTime)); // 之後：慢慢跟上
        }

        Vector3 toHead = head.position - prompt.position; // 讓有字的那一面朝向觀眾
        toHead.y = 0f;
        if (toHead.sqrMagnitude > 0.0001f) prompt.rotation = Quaternion.LookRotation(toHead);
    }

    void HidePrompt()
    {
        if (prompt != null && prompt.gameObject.activeSelf) prompt.gameObject.SetActive(false);
    }

    // 箭頭一直上下跳、慢慢轉，從哪個方向走過來都看得到
    void AnimateArrow()
    {
        if (arrow == null) return;

        float hop = Mathf.Abs(Mathf.Sin(Time.time * 3f)) * 0.12f; // 往上彈 12 公分再落下，大約一秒一次
        arrow.localPosition = arrowStartPos + new Vector3(0f, hop, 0f);
        arrow.localRotation = Quaternion.Euler(0f, Mathf.Repeat(Time.time * 60f, 360f), 0f); // 六秒轉一圈
    }

    // 打開作品網頁。也可以接到按鈕的按下事件上。
    public void Open()
    {
        timer = 0f;
        outsideTimer = 0f;
        waitForLeave = true;
        Application.OpenURL(url);
    }
}
