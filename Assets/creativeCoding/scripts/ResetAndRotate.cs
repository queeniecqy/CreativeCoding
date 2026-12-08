using UnityEngine;

/// <summary>
/// 鬆手後讓海報回到原位。
/// </summary>
public class ResetAndRotate : MonoBehaviour
{
    // 記區域座標：展場會被地板對齊、搖桿高度、後台微調移動，記世界座標會歸到錯的地方
    // 不記旋轉：海報由 SelfSpinThreeObjects 持續自轉，抓取時也只會平移
    private Vector3 startLocalPosition;

    void Awake()
    {
        startLocalPosition = transform.localPosition;
    }

    /// <summary>
    /// 供 Unselect（鬆手）事件調用
    /// </summary>
    public void OnUnselect()
    {
        transform.localPosition = startLocalPosition;
    }
}
