using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// Guides the user through an initial full-room scan at startup so the app gathers
/// walls, corners, and floor/ceiling planes before artwork placement begins.
/// </summary>
public class RoomScanManager : MonoBehaviour
{
    public static RoomScanManager Instance { get; private set; }

    public bool IsScanning { get; private set; } = true;

    WallArtUIController m_Controller;
    GameObject m_Root;
    TextMeshProUGUI m_TitleLabel;
    TextMeshProUGUI m_StatsLabel;
    TextMeshProUGUI m_HintLabel;
    Button m_DoneButton;
    Image m_DoneButtonBg;
    TextMeshProUGUI m_DoneButtonLabel;
    float m_NextUpdate;

    /// <param name="startScanning">
    /// False skips the scan step, e.g. when the app was opened with a picture from the Share menu
    /// and should go straight to hanging it. Walls keep being detected in the background either way.
    /// </param>
    public static RoomScanManager Create(Canvas canvas, WallArtUIController controller, bool startScanning = true)
    {
        if (Instance != null) return Instance;
        var go = new GameObject("RoomScanManager");
        var mgr = go.AddComponent<RoomScanManager>();
        mgr.m_Controller = controller;
        mgr.BuildUI(canvas);
        Instance = mgr;
        if (startScanning)
        {
            mgr.BeginScan();
        }
        else
        {
            mgr.IsScanning = false;
            mgr.m_Root.SetActive(false);
        }
        return mgr;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    public void BeginScan()
    {
        IsScanning = true;
        if (m_Root != null) m_Root.SetActive(true);
        if (m_Controller != null)
        {
            m_Controller.CloseDrawer();
            m_Controller.SetToolbarVisible(false);
        }
        if (ScreenRayInteractor.Instance != null)
        {
            ScreenRayInteractor.Instance.ClearSelection();
            ScreenRayInteractor.Instance.SetTargetPrefab(null);
        }
        RefreshStats();
    }

    public void FinishScan()
    {
        FinishScan(true);
    }

    /// <param name="announce">Show the "Room ready" confirmation.</param>
    public void FinishScan(bool announce)
    {
        if (!IsScanning) return;
        IsScanning = false;
        if (m_Root != null) m_Root.SetActive(false);

        if (WallBoundsManager.Instance != null)
        {
            WallBoundsManager.Instance.RefreshAllBounds();
        }

        if (m_Controller != null)
        {
            m_Controller.SetToolbarVisible(true);
        }

        if (!announce) return;
        int walls = WallDetection.WallCount;
        WallArtCoach.Toast(walls > 0 ? "Room ready" : "You can scan walls anytime");
    }

    void BuildUI(Canvas canvas)
    {
        RectTransform root = WallArtUI.CreateRect("RoomScanOverlay", canvas.transform);
        WallArtUI.Stretch(root);
        m_Root = root.gameObject;

        // Bottom scan card, clear of home indicator
        Image card = WallArtUI.CreateImage("ScanCard", root, WallArtUI.Bar, 36);
        RectTransform cardRect = card.rectTransform;
        WallArtUI.Place(cardRect, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
            new Vector2(0f, WallArtUI.BottomInset + 24f), new Vector2(980f, 360f));

        m_TitleLabel = WallArtUI.CreateLabel("Title", cardRect, "Scan Your Room", 42f, WallArtUI.Text);
        m_TitleLabel.fontStyle = FontStyles.Bold;
        WallArtUI.Place(m_TitleLabel.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
            new Vector2(0f, -34f), new Vector2(900f, 54f));

        m_HintLabel = WallArtUI.CreateLabel("Hint", cardRect,
            "Pan slowly across your walls, corners, and floor", 28f, WallArtUI.TextDim);
        WallArtUI.Place(m_HintLabel.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
            new Vector2(0f, -92f), new Vector2(900f, 40f));

        m_StatsLabel = WallArtUI.CreateLabel("Stats", cardRect, "", 30f, WallArtUI.Text);
        WallArtUI.Place(m_StatsLabel.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f),
            new Vector2(0f, -152f), new Vector2(900f, 46f));

        // Primary Finish Scan button
        m_DoneButton = WallArtUI.CreateButton("DoneScanButton", cardRect, "Start Placing Art", 34f, 28);
        m_DoneButtonBg = m_DoneButton.GetComponent<Image>();
        m_DoneButtonLabel = m_DoneButton.GetComponentInChildren<TextMeshProUGUI>(true);
        WallArtUI.Place((RectTransform)m_DoneButton.transform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
            new Vector2(-95f, 32f), new Vector2(520f, 96f));
        m_DoneButton.onClick.AddListener(FinishScan);

        // Secondary Skip button for quick testing
        Button skipBtn = WallArtUI.CreateButton("SkipScanButton", cardRect, "Skip", 30f, 28);
        WallArtUI.Place((RectTransform)skipBtn.transform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f),
            new Vector2(285f, 32f), new Vector2(200f, 96f));
        skipBtn.onClick.AddListener(FinishScan);
    }

    void Update()
    {
        if (!IsScanning) return;
        if (Time.unscaledTime < m_NextUpdate) return;
        m_NextUpdate = Time.unscaledTime + 0.25f;
        RefreshStats();
    }

    void RefreshStats()
    {
        int walls = WallDetection.WallCount;
        bool hasFloor = WallBoundsManager.Instance != null && WallBoundsManager.Instance.HasFloorPlane;

        if (m_StatsLabel != null)
        {
            if (walls == 0)
                m_StatsLabel.text = "Scanning for walls...";
            else if (!hasFloor)
                m_StatsLabel.text = "Walls detected — scan corners and floor";
            else
                m_StatsLabel.text = "Room mapped — ready to place art";
        }

        if (m_DoneButton != null && m_DoneButtonBg != null && m_DoneButtonLabel != null)
        {
            bool ready = walls > 0;
            m_DoneButton.interactable = ready;
            m_DoneButtonBg.color = ready ? WallArtUI.Accent : WallArtUI.Control;
            m_DoneButtonLabel.color = ready ? Color.white : WallArtUI.TextDim;
            m_DoneButtonLabel.text = ready ? "Start Placing Art" : "Looking for walls...";
        }
    }
}
