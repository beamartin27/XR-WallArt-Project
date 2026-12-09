using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

/// <summary>
/// The "Save" panel in the drawer:
///  - Take photo: a clean picture of the wall (no buttons) saved to the photo library.
///  - Save setup: remembers everything on the walls, with a small photo.
///  - One card per saved setup: tap to put it back on the wall, so two arrangements can be
///    compared by switching between them. The x removes it.
///
/// Putting a setup back replaces what is on the wall. If the wall holds an arrangement that has
/// not been saved, the first tap only asks; the second tap swaps.
/// </summary>
public class WallArtSavePanel : MonoBehaviour
{
    const float k_ConfirmSeconds = 3.5f;
    static readonly Vector2 k_CardSize = new Vector2(162f, 236f);

    TextMeshProUGUI m_Caption;
    RectTransform m_Viewport;
    RectTransform m_Content;
    ScrollRect m_Scroll;
    readonly List<GameObject> m_SetupCards = new List<GameObject>();

    SavedLayout m_Confirming;
    TextMeshProUGUI m_ConfirmingLabel;
    float m_ConfirmUntil;

    public static WallArtSavePanel Create(Transform drawer)
    {
        RectTransform root = WallArtUI.CreateRect("SavePanel", drawer);
        WallArtUI.Place(root, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), Vector2.zero, new Vector2(1040f, 340f));
        var panel = root.gameObject.AddComponent<WallArtSavePanel>();
        panel.Build(root);
        return panel;
    }

    void Build(RectTransform root)
    {
        m_Caption = WallArtUI.CreateLabel("Caption", root, "", 28f, WallArtUI.TextDim);
        WallArtUI.Place(m_Caption.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -16f), new Vector2(960f, 40f));

        // A row that scrolls sideways once there are more cards than fit
        Image catcher = WallArtUI.CreateImage("Viewport", root, new Color(0f, 0f, 0f, 0f));
        m_Viewport = catcher.rectTransform;
        WallArtUI.Place(m_Viewport, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, -24f), new Vector2(1040f, 250f));
        m_Viewport.gameObject.AddComponent<RectMask2D>();

        m_Content = WallArtUI.CreateRect("Content", m_Viewport);
        HorizontalLayoutGroup layout = m_Content.gameObject.AddComponent<HorizontalLayoutGroup>();
        layout.padding = new RectOffset(8, 8, 0, 0);
        layout.spacing = 12f;
        layout.childAlignment = TextAnchor.MiddleCenter;
        layout.childControlWidth = true;
        layout.childControlHeight = true;
        layout.childForceExpandWidth = false;
        layout.childForceExpandHeight = false;
        ContentSizeFitter fitter = m_Content.gameObject.AddComponent<ContentSizeFitter>();
        fitter.horizontalFit = ContentSizeFitter.FitMode.PreferredSize;

        m_Scroll = m_Viewport.gameObject.AddComponent<ScrollRect>();
        m_Scroll.viewport = m_Viewport;
        m_Scroll.content = m_Content;
        m_Scroll.horizontal = true;
        m_Scroll.vertical = false;
        m_Scroll.movementType = ScrollRect.MovementType.Elastic;
        m_Scroll.scrollSensitivity = 0f;

        Button photo = CreateCard("Card_Photo", "Take photo");
        BuildCameraIcon(photo.transform);
        photo.onClick.AddListener(OnTakePhoto);

        Button save = CreateCard("Card_SaveSetup", "Save setup");
        RectTransform plus = WallArtUI.CreateCross(save.transform, 70f, 11f, WallArtUI.Accent, false);
        plus.anchoredPosition = new Vector2(0f, 30f);
        save.onClick.AddListener(OnSaveSetup);

        SavedLayouts.Changed += Refresh;
        Refresh();
    }

    void OnDestroy()
    {
        SavedLayouts.Changed -= Refresh;
    }

    void OnEnable()
    {
        if (m_Content != null) Refresh();
    }

    void Update()
    {
        if (m_Confirming != null && Time.unscaledTime >= m_ConfirmUntil) ClearConfirm();
    }

    Button CreateCard(string cardName, string text)
    {
        Button card = WallArtUI.CreateButton(cardName, m_Content, null, 0f, 26);
        WallArtUI.SetPreferredSize(card.gameObject, k_CardSize.x, k_CardSize.y);
        TextMeshProUGUI label = WallArtUI.CreateLabel("Label", card.transform, text, 24f, WallArtUI.Text);
        WallArtUI.Place(label.rectTransform, new Vector2(0.5f, 0f), new Vector2(0.5f, 0f), new Vector2(0f, 16f), new Vector2(154f, 38f));
        return card;
    }

    /// <summary>A camera drawn from rounded shapes, so no icon font is needed.</summary>
    static void BuildCameraIcon(Transform parent)
    {
        RectTransform root = WallArtUI.CreateRect("IconCamera", parent);
        WallArtUI.Place(root, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, 30f), new Vector2(96f, 80f));

        Image bump = WallArtUI.CreateImage("Top", root, WallArtUI.Text, 6);
        bump.raycastTarget = false;
        WallArtUI.Place(bump.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, 30f), new Vector2(40f, 20f));

        Image body = WallArtUI.CreateImage("Body", root, WallArtUI.Text, 14);
        body.raycastTarget = false;
        WallArtUI.Place(body.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, -4f), new Vector2(92f, 62f));

        Image lens = WallArtUI.CreateImage("Lens", root, WallArtUI.Control, 19);
        lens.raycastTarget = false;
        WallArtUI.Place(lens.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, -4f), new Vector2(40f, 40f));

        Image glass = WallArtUI.CreateImage("Glass", root, WallArtUI.Accent, 9);
        glass.raycastTarget = false;
        WallArtUI.Place(glass.rectTransform, new Vector2(0.5f, 0.5f), new Vector2(0.5f, 0.5f), new Vector2(0f, -4f), new Vector2(20f, 20f));
    }

    // ---------------------------------------------------------------- saved setup cards

    public void Refresh()
    {
        if (m_Content == null) return;
        ClearConfirm();

        foreach (GameObject card in m_SetupCards)
        {
            if (card == null) continue;
            card.transform.SetParent(null, false); // out of the layout at once
            Destroy(card);
        }
        m_SetupCards.Clear();

        IReadOnlyList<SavedLayout> setups = SavedLayouts.All;
        // Newest first, right after the two action cards
        for (int i = setups.Count - 1; i >= 0; i--)
            m_SetupCards.Add(BuildSetupCard(setups[i]));

        if (m_Caption != null)
        {
            m_Caption.text = setups.Count == 0
                ? "Photograph your wall, or save this setup to compare later"
                : "Tap a saved setup to put it back on your wall";
        }

        // Few cards: centred. More than fit: start at the left and scroll.
        LayoutRebuilder.ForceRebuildLayoutImmediate(m_Content);
        bool fits = m_Content.rect.width <= m_Viewport.rect.width + 0.5f;
        float x = fits ? 0.5f : 0f;
        m_Content.anchorMin = new Vector2(x, 0f);
        m_Content.anchorMax = new Vector2(x, 1f);
        m_Content.pivot = new Vector2(x, 0.5f);
        m_Content.offsetMin = new Vector2(m_Content.offsetMin.x, 0f);
        m_Content.offsetMax = new Vector2(m_Content.offsetMax.x, 0f);
        m_Content.anchoredPosition = Vector2.zero;
        m_Scroll.enabled = !fits;
    }

    GameObject BuildSetupCard(SavedLayout setup)
    {
        Button card = CreateCard("Card_" + setup.id, setup.name);
        TextMeshProUGUI label = card.GetComponentInChildren<TextMeshProUGUI>(true);

        // The photo taken when the setup was saved, cropped to fill its window
        Image window = WallArtUI.CreateImage("Thumbnail", card.transform, new Color(0.10f, 0.11f, 0.14f, 1f), 14);
        window.raycastTarget = false;
        Vector2 windowSize = new Vector2(138f, 158f);
        WallArtUI.Place(window.rectTransform, new Vector2(0.5f, 1f), new Vector2(0.5f, 1f), new Vector2(0f, -12f), windowSize);

        if (setup.thumbnail != null)
        {
            RectTransform pictureRect = WallArtUI.CreateRect("Picture", window.transform);
            WallArtUI.Stretch(pictureRect, 3f, 3f, 3f, 3f);
            RawImage picture = pictureRect.gameObject.AddComponent<RawImage>();
            picture.texture = setup.thumbnail;
            picture.raycastTarget = false;

            float textureAspect = (float)setup.thumbnail.width / setup.thumbnail.height;
            float windowAspect = (windowSize.x - 6f) / (windowSize.y - 6f);
            picture.uvRect = textureAspect > windowAspect
                ? new Rect((1f - windowAspect / textureAspect) * 0.5f, 0f, windowAspect / textureAspect, 1f)
                : new Rect(0f, (1f - textureAspect / windowAspect) * 0.5f, 1f, textureAspect / windowAspect);
        }
        else
        {
            TextMeshProUGUI count = WallArtUI.CreateLabel("Count", window.transform, setup.items.Count.ToString(), 60f, WallArtUI.TextDim);
            WallArtUI.Stretch(count.rectTransform);
        }

        Button remove = WallArtUI.CreateButton("Remove", card.transform, null, 0f, 26);
        WallArtUI.Place((RectTransform)remove.transform, new Vector2(1f, 1f), new Vector2(1f, 1f), new Vector2(-6f, -6f), new Vector2(54f, 54f));
        remove.targetGraphic.color = new Color(0f, 0f, 0f, 0.7f);
        WallArtUI.CreateCross(remove.transform, 24f, 5f, Color.white, true);
        remove.onClick.AddListener(() =>
        {
            SavedLayouts.Delete(setup); // refreshes the panel through SavedLayouts.Changed
            WallArtCoach.Toast(setup.name + " deleted");
        });

        card.onClick.AddListener(() => OnSetupClicked(setup, label));
        // Cards sit after the two action cards, newest first
        card.transform.SetSiblingIndex(2 + m_SetupCards.Count);
        return card.gameObject;
    }

    // ---------------------------------------------------------------- actions

    void OnTakePhoto()
    {
        ClearConfirm();
        WallSnapshot.TakePhoto();
    }

    void OnSaveSetup()
    {
        ClearConfirm();
        if (WallSnapshot.IsBusy) return;

        if (SavedLayouts.PlacedCount == 0)
        {
            WallArtCoach.Toast("Hang a picture first, then save the setup", true);
            return;
        }
        if (SavedLayouts.All.Count >= SavedLayouts.MaxSetups)
        {
            WallArtCoach.Toast("Delete a saved setup first (max " + SavedLayouts.MaxSetups + ")", true);
            return;
        }

        // The setup's picture is a clean photo of the wall as it is now
        WallSnapshot.Capture(shot =>
        {
            Texture2D thumbnail = WallSnapshot.Downscale(shot, 512);
            if (shot != null) Destroy(shot);

            SavedLayout saved = SavedLayouts.SaveCurrent(thumbnail, out string problem);
            if (saved == null)
            {
                if (thumbnail != null) Destroy(thumbnail);
                WallArtCoach.Toast(problem ?? "The setup could not be saved", true);
                return;
            }
            Haptics.Success();
            WallArtCoach.Toast(saved.name + " saved. Change the wall, then tap it to compare");
        });
    }

    void OnSetupClicked(SavedLayout setup, TextMeshProUGUI label)
    {
        // Putting a setup back takes down what is on the wall: ask first if that would lose
        // an arrangement that is not saved anywhere.
        bool needsConfirm = SavedLayouts.PlacedCount > 0 && !SavedLayouts.CurrentWallIsSaved();
        if (needsConfirm && m_Confirming != setup)
        {
            ClearConfirm();
            m_Confirming = setup;
            m_ConfirmingLabel = label;
            m_ConfirmUntil = Time.unscaledTime + k_ConfirmSeconds;
            if (label != null)
            {
                label.text = "Tap to swap";
                label.color = WallArtUI.Accent;
            }
            WallArtCoach.Toast("This replaces what is on your wall. Tap again to swap", true, k_ConfirmSeconds);
            Haptics.Light();
            return;
        }

        ClearConfirm();
        bool restored = SavedLayouts.Restore(setup, out string message);
        if (!string.IsNullOrEmpty(message)) WallArtCoach.Toast(message, !restored);
    }

    void ClearConfirm()
    {
        if (m_Confirming != null && m_ConfirmingLabel != null)
        {
            m_ConfirmingLabel.text = m_Confirming.name;
            m_ConfirmingLabel.color = WallArtUI.Text;
        }
        m_Confirming = null;
        m_ConfirmingLabel = null;
    }
}
