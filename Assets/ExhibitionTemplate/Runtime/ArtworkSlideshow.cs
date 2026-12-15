using System.Collections;
using UnityEngine;

[DisallowMultipleComponent]
public class ArtworkSlideshow : MonoBehaviour
{
    static readonly int BaseMap = Shader.PropertyToID("_BaseMap");
    static readonly int BaseColor = Shader.PropertyToID("_BaseColor");

    [SerializeField] Texture2D[] slides;
    [SerializeField] float secondsPerSlide = 10f;

    Renderer targetRenderer;
    MaterialPropertyBlock propertyBlock;
    int index;
    bool ready;

    void Start()
    {
        targetRenderer = GetComponent<Renderer>();
        if (targetRenderer == null)
        {
            Debug.LogError("Artwork slideshow requires a Renderer on the same object.", this);
            enabled = false;
            return;
        }

        var material = targetRenderer.sharedMaterial;
        if (material == null || !material.HasProperty(BaseMap))
        {
            Debug.LogError("Artwork slideshow requires a material with a _BaseMap property.", this);
            enabled = false;
            return;
        }

        if (slides == null || slides.Length == 0 || secondsPerSlide <= 0f)
        {
            Debug.LogError("Artwork slideshow requires at least one image and a positive slide duration.", this);
            enabled = false;
            return;
        }

        for (var i = 0; i < slides.Length; i++)
        {
            if (slides[i] == null)
            {
                Debug.LogError($"Artwork slideshow image {i} is missing.", this);
                enabled = false;
                return;
            }
        }

        propertyBlock = new MaterialPropertyBlock();
        targetRenderer.GetPropertyBlock(propertyBlock);
        propertyBlock.SetColor(BaseColor, Color.white);
        ready = true;
        OnEnable();
    }

    // 後台幫這個展板貼圖時會停用本元件、移除貼圖後再啟用。
    // 停用元件不會自動停掉 coroutine，要自己停，否則下一張輪播會蓋掉後台的圖。
    void OnEnable()
    {
        if (!ready) return;
        ApplySlide(index);
        StartCoroutine(PlaySlides());
    }

    void OnDisable()
    {
        StopAllCoroutines();
    }

    IEnumerator PlaySlides()
    {
        var wait = new WaitForSecondsRealtime(secondsPerSlide);
        while (true)
        {
            yield return wait;
            index = (index + 1) % slides.Length;
            ApplySlide(index);
        }
    }

    void ApplySlide(int index)
    {
        propertyBlock.SetTexture(BaseMap, slides[index]);
        targetRenderer.SetPropertyBlock(propertyBlock);
    }
}
