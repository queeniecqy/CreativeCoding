using UnityEngine;

/// <summary>
/// 切換組別：抓起「Group n」海報再鬆開手，就顯示 obj1、隱藏 obj2 和 obj3。
/// </summary>
public class GrabTriggerController: MonoBehaviour
{
    [Header("鬆手後要顯示的物體")]
    public GameObject obj1;

    [Header("鬆手後要隱藏的物體")]
    public GameObject obj2;
    public GameObject obj3;

    /// <summary>
    /// 供海報的 Unselect（鬆手）事件調用
    /// </summary>
    public void OnObjectReleased()
    {
        if (obj1 != null) obj1.SetActive(true);
        if (obj2 != null) obj2.SetActive(false);
        if (obj3 != null) obj3.SetActive(false);

        Debug.Log("鬆開海報：切換到 " + (obj1 != null ? obj1.name : "(未設定)"));
    }
}
