using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Takes a clean photo of the wall: the camera picture with the artwork on it and nothing else.
/// For the one frame that is captured, every button, hint, selection outline, wall highlight and
/// alignment guide is hidden.
///
/// <see cref="TakePhoto"/> saves the result to the phone's photo library.
/// <see cref="Capture"/> hands the picture to the caller (saved setups use it as their thumbnail).
/// </summary>
public class WallSnapshot : MonoBehaviour
{
    static WallSnapshot s_Instance;

    Image m_Flash;

    /// <summary>True while a capture is in progress.</summary>
    public static bool IsBusy { get; private set; }

    static WallSnapshot Ensure()
    {
        if (s_Instance != null) return s_Instance;
        var go = new GameObject("WallSnapshot");
        s_Instance = go.AddComponent<WallSnapshot>();
        return s_Instance;
    }

    void OnDestroy()
    {
        if (s_Instance == this)
        {
            s_Instance = null;
            IsBusy = false;
        }
    }

    /// <summary>Takes a clean photo and saves it to the photo library.</summary>
    public static void TakePhoto()
    {
        if (IsBusy || NativePhotoSaver.IsBusy) return;
        Ensure().StartCoroutine(s_Instance.PhotoRoutine());
    }

    /// <summary>
    /// Captures the clean picture and passes it to <paramref name="onDone"/> (null if the capture
    /// failed). The caller owns the texture and must destroy it.
    /// </summary>
    public static void Capture(Action<Texture2D> onDone, bool flash = true)
    {
        if (IsBusy)
        {
            onDone?.Invoke(null);
            return;
        }
        Ensure().StartCoroutine(s_Instance.CaptureRoutine(onDone, flash));
    }

    IEnumerator PhotoRoutine()
    {
        Texture2D shot = null;
        yield return CaptureRoutine(texture => shot = texture, true);

        if (shot == null)
        {
            WallArtCoach.Toast("The photo could not be taken", true);
            yield break;
        }

        string path = null;
        try
        {
            path = Path.Combine(Application.temporaryCachePath,
                "WallArt_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".jpg");
            File.WriteAllBytes(path, shot.EncodeToJPG(92));
        }
        catch (Exception e)
        {
            Debug.LogWarning("WallSnapshot: could not write photo: " + e.Message);
            path = null;
        }
        Destroy(shot);

        if (path == null)
        {
            WallArtCoach.Toast("The photo could not be saved", true);
            yield break;
        }

        NativePhotoSaver.Save(path, error =>
        {
            try { File.Delete(path); } catch (Exception) { /* temp file */ }
            if (string.IsNullOrEmpty(error))
            {
                Haptics.Success();
                WallArtCoach.Toast("Photo saved to your library");
            }
            else
            {
                WallArtCoach.Toast("Not saved: " + error, true, 4.5f);
            }
        });
    }

    IEnumerator CaptureRoutine(Action<Texture2D> onDone, bool flash)
    {
        IsBusy = true;

        // ---- hide everything that is not the wall and the artwork
        var hiddenCanvases = new List<Canvas>();
        foreach (Canvas canvas in FindObjectsByType<Canvas>(FindObjectsSortMode.None))
        {
            if (!canvas.enabled || !canvas.isRootCanvas) continue;
            canvas.enabled = false;
            hiddenCanvases.Add(canvas);
        }

        ScreenRayInteractor interactor = ScreenRayInteractor.Instance;
        ARInteractable selected = interactor != null ? interactor.currentSelectedObject : null;
        if (selected != null) selected.SetSelfEmission(false);

        // A half-placed preview is not part of the wall yet
        GameObject preview = interactor != null ? interactor.previewInstance : null;
        bool previewWasActive = preview != null && preview.activeSelf;
        if (previewWasActive) preview.SetActive(false);

        if (WallLayoutManager.Instance != null) WallLayoutManager.Instance.HideGuides();
        WallArtCoach.SuppressWallTint = true;
        ARDebugHUD.Suppressed = true;

        // ---- capture the next rendered frame
        Texture2D shot = null;
        yield return null;
        yield return new WaitForEndOfFrame();
        try
        {
            int width = Screen.width;
            int height = Screen.height;
            if (width > 0 && height > 0)
            {
                // Read the finished frame as displayed (correct colours in linear colour space too)
                shot = new Texture2D(width, height, TextureFormat.RGB24, false);
                shot.ReadPixels(new Rect(0, 0, width, height), 0, 0, false);
                shot.Apply(false, false);
            }
        }
        catch (Exception e)
        {
            Debug.LogWarning("WallSnapshot: capture failed: " + e.Message);
            if (shot != null) Destroy(shot);
            shot = null;
        }

        // ---- put everything back
        ARDebugHUD.Suppressed = false;
        WallArtCoach.SuppressWallTint = false;
        if (previewWasActive && preview != null) preview.SetActive(true);
        if (selected != null && interactor != null && interactor.currentSelectedObject == selected)
            selected.SetSelfEmission(true);
        foreach (Canvas canvas in hiddenCanvases)
            if (canvas != null) canvas.enabled = true;

        IsBusy = false;

        if (shot != null && flash) StartCoroutine(FlashRoutine(hiddenCanvases));
        onDone?.Invoke(shot);
    }

    /// <summary>A short white flash, like a camera shutter, so the user knows the photo was taken.</summary>
    IEnumerator FlashRoutine(List<Canvas> canvases)
    {
        if (m_Flash == null)
        {
            Canvas host = null;
            foreach (Canvas canvas in canvases)
                if (canvas != null && canvas.renderMode != RenderMode.WorldSpace) { host = canvas; break; }
            if (host == null) yield break;

            m_Flash = WallArtUI.CreateImage("PhotoFlash", host.transform, Color.white);
            m_Flash.raycastTarget = false;
            WallArtUI.Stretch(m_Flash.rectTransform);
        }

        m_Flash.transform.SetAsLastSibling();
        m_Flash.gameObject.SetActive(true);
        Haptics.Medium();

        const float duration = 0.28f;
        for (float t = 0f; t < duration; t += Time.unscaledDeltaTime)
        {
            m_Flash.color = new Color(1f, 1f, 1f, 0.85f * (1f - t / duration));
            yield return null;
        }
        m_Flash.gameObject.SetActive(false);
    }

    /// <summary>
    /// Returns a smaller copy of <paramref name="source"/> (at most <paramref name="maxSize"/>
    /// pixels on its longest side). The caller owns the result.
    /// </summary>
    public static Texture2D Downscale(Texture2D source, int maxSize)
    {
        if (source == null) return null;
        float factor = Mathf.Min(1f, (float)maxSize / Mathf.Max(source.width, source.height));
        int width = Mathf.Max(8, Mathf.RoundToInt(source.width * factor));
        int height = Mathf.Max(8, Mathf.RoundToInt(source.height * factor));

        RenderTexture target = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32, RenderTextureReadWrite.sRGB);
        RenderTexture previous = RenderTexture.active;
        Graphics.Blit(source, target);
        RenderTexture.active = target;
        var result = new Texture2D(width, height, TextureFormat.RGB24, false);
        result.ReadPixels(new Rect(0, 0, width, height), 0, 0);
        result.Apply(false, false);
        RenderTexture.active = previous;
        RenderTexture.ReleaseTemporary(target);
        return result;
    }
}
