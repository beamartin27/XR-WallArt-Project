using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

/// <summary>
/// "Share to XR Wall Art": receives pictures sent to the app from the phone's Share menu and
/// takes the user straight to hanging them.
///
/// When a picture arrives - at launch or while the app is in the background - this:
///   1. skips the room-scan step and closes any open drawer, so the camera is all that is showing,
///   2. adds the picture to the user's library (it also appears in the Art drawer from then on),
///   3. arms it, so the next touch on a wall hangs it.
///
/// The pictures come from the share extension through <see cref="NativeShareInbox"/>. The inbox is
/// checked at startup, whenever the app returns to the foreground, and when it is opened through
/// its URL (which is how the extension brings it to the front).
/// </summary>
public class SharedImageInbox : MonoBehaviour
{
    public static SharedImageInbox Instance { get; private set; }

    static readonly Queue<string> s_Queued = new Queue<string>();

    WallArtUIController m_Controller;
    bool m_CheckRequested = true;
    bool m_Busy;

    /// <summary>
    /// True if a shared picture is waiting. Checked at startup to decide whether to show the
    /// room-scan step.
    /// </summary>
    public static bool HasPending => s_Queued.Count > 0 || NativeShareInbox.PendingCount > 0;

    public static SharedImageInbox Ensure(WallArtUIController controller)
    {
        if (Instance != null) return Instance;
        var go = new GameObject("SharedImageInbox");
        Instance = go.AddComponent<SharedImageInbox>();
        Instance.m_Controller = controller;
        return Instance;
    }

    /// <summary>
    /// Hands the app a picture as if it had been shared to it. <paramref name="path"/> is an
    /// image file; it is left in place. Lets the flow be tried in the Editor.
    /// </summary>
    public static void Receive(string path)
    {
        if (string.IsNullOrEmpty(path)) return;
        s_Queued.Enqueue(path);
        if (Instance != null) Instance.m_CheckRequested = true;
    }

    void OnEnable()
    {
        Application.deepLinkActivated += OnDeepLink;
    }

    void OnDisable()
    {
        Application.deepLinkActivated -= OnDeepLink;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    void OnDeepLink(string url)
    {
        m_CheckRequested = true;
    }

    void OnApplicationFocus(bool hasFocus)
    {
        if (hasFocus) m_CheckRequested = true;
    }

    void OnApplicationPause(bool paused)
    {
        if (!paused) m_CheckRequested = true;
    }

    void Update()
    {
        if (!m_CheckRequested || m_Busy) return;

        // The library builds its drawer tiles during the first frames
        UserArtworkLibrary library = UserArtworkLibrary.Instance;
        if (library == null || !library.IsReady || ScreenRayInteractor.Instance == null) return;

        m_CheckRequested = false;
        if (HasPending) StartCoroutine(ProcessPending(library));
    }

    IEnumerator ProcessPending(UserArtworkLibrary library)
    {
        m_Busy = true;

        GameObject newest = null;
        int failed = 0;

        while (true)
        {
            string path;
            bool temporary;
            if (s_Queued.Count > 0)
            {
                path = s_Queued.Dequeue();
                temporary = false;
            }
            else
            {
                path = NativeShareInbox.TakeNext();
                temporary = true;
            }
            if (string.IsNullOrEmpty(path)) break;

            GameObject template = library.ImportShared(path);
            if (temporary)
            {
                try { File.Delete(path); } catch (Exception) { /* the OS clears temp files anyway */ }
            }

            if (template != null) newest = template;
            else failed++;

            yield return null; // decoding a picture takes a moment: one per frame
        }

        m_Busy = false;

        if (newest == null)
        {
            if (failed > 0) WallArtCoach.Toast("That picture could not be opened", true, 4f);
            yield break;
        }

        // Straight to the camera: no scan step, no drawer, nothing selected
        if (RoomScanManager.Instance != null && RoomScanManager.Instance.IsScanning)
            RoomScanManager.Instance.FinishScan(false);
        if (m_Controller != null) m_Controller.CloseDrawer();
        if (WallLayoutManager.Instance != null) WallLayoutManager.Instance.HideGuides();

        // Closing the drawer disarms placement, so arm after it
        library.ArmForPlacement(newest, "Picture ready. Tap your wall to hang it");
    }
}
