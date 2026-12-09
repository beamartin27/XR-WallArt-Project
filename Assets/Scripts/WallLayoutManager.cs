using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

public enum WallLayoutKind
{
    SideBySidePair = 0,
    TriptychRow = 1,
    VerticalStack = 2,
    Grid2x2 = 3,
    GalleryTrio = 4,
    MixedPair = 5
}

public struct LayoutSlotSpec
{
    public Vector2 offsetUV;        // offset from Slot 0 center in meters (along wall u, v)
    public float scaleMultiplier;   // relative to Slot 0 scale
    public bool? forceLandscape;    // null = keep Slot 0 orientation
}

public struct EvaluatedLayout
{
    public WallLayoutKind kind;
    public string title;
    public bool fitsWall;
    public bool buildsOffExisting;
    public int existingCountOnWall;
    public List<LayoutSlotSpec> slots;
}

/// <summary>
/// Suggests and places multi-poster wall layouts based on wall dimensions, poster size,
/// and any already-placed artwork on the wall. Reuses existing posters on the wall,
/// hides layouts that would overlap on the wall, and assigns distinct images to new slots.
/// Also provides magnetic alignment guides (snap lines) while dragging posters.
/// </summary>
public class WallLayoutManager : MonoBehaviour
{
    public static WallLayoutManager Instance { get; private set; }

    const float k_GapMeters = 0.09f;
    const float k_SnapThreshold = 0.035f;

    LineRenderer m_HGuide;
    LineRenderer m_VGuide;
    static Material s_GuideMaterial;

    public static WallLayoutManager Ensure()
    {
        if (Instance != null) return Instance;
        var go = new GameObject("WallLayoutManager");
        DontDestroyOnLoad(go);
        Instance = go.AddComponent<WallLayoutManager>();
        return Instance;
    }

    void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
    }

    // ------------------------------------------------------------------ Layout Evaluation

    public List<EvaluatedLayout> EvaluateLayoutsForCurrentWall()
    {
        ResolveTargetContext(
            out List<ARInteractable> postersOnWall,
            out Vector3 wallPoint,
            out Vector3 wallNormal,
            out ARPlane wallPlane,
            out WallBounds bounds,
            out bool hasBounds);

        ARInteractable anchorPoster = postersOnWall.Count > 0 ? postersOnWall[0] : null;
        GetPosterSize(anchorPoster != null ? anchorPoster.gameObject : null, out float w, out float h, out bool isLandscape);

        float wallW = hasBounds ? bounds.Width : 3.2f;
        float wallH = hasBounds ? bounds.Height : 2.4f;

        var results = new List<EvaluatedLayout>
        {
            EvaluateKind(WallLayoutKind.SideBySidePair, "Pair", postersOnWall, wallPoint, bounds, hasBounds, w, h, isLandscape, wallW, wallH),
            EvaluateKind(WallLayoutKind.TriptychRow, "Triptych", postersOnWall, wallPoint, bounds, hasBounds, w, h, isLandscape, wallW, wallH),
            EvaluateKind(WallLayoutKind.VerticalStack, "Stack", postersOnWall, wallPoint, bounds, hasBounds, w, h, isLandscape, wallW, wallH),
            EvaluateKind(WallLayoutKind.Grid2x2, "2x2 Grid", postersOnWall, wallPoint, bounds, hasBounds, w, h, isLandscape, wallW, wallH),
            EvaluateKind(WallLayoutKind.GalleryTrio, "Gallery", postersOnWall, wallPoint, bounds, hasBounds, w, h, isLandscape, wallW, wallH),
            EvaluateKind(WallLayoutKind.MixedPair, "Mixed", postersOnWall, wallPoint, bounds, hasBounds, w, h, isLandscape, wallW, wallH)
        };
        return results;
    }

    EvaluatedLayout EvaluateKind(
        WallLayoutKind kind,
        string title,
        List<ARInteractable> postersOnWall,
        Vector3 wallPoint,
        WallBounds bounds,
        bool hasBounds,
        float w,
        float h,
        bool isLandscape,
        float wallW,
        float wallH)
    {
        ARInteractable anchorPoster = postersOnWall.Count > 0 ? postersOnWall[0] : null;

        float dirU = 1f;
        float dirV = -1f; // default expand downward when above eye level
        if (anchorPoster != null)
        {
            Camera cam = Camera.main;
            float eyeY = cam != null ? cam.transform.position.y : 1.6f;
            bool atOrBelowEyeLevel = anchorPoster.currentAnchorPointInWorld.y <= eyeY + 0.02f;

            if (hasBounds)
            {
                float u = Vector3.Dot(anchorPoster.currentAnchorPointInWorld - bounds.origin, bounds.uAxis);
                float v = Vector3.Dot(anchorPoster.currentAnchorPointInWorld - bounds.origin, bounds.vAxis);
                float spaceRight = bounds.maxU - u;
                float spaceLeft = u - bounds.minU;
                if (spaceLeft > spaceRight) dirU = -1f;

                float spaceBelow = v - bounds.minV;
                float spaceAbove = bounds.maxV - v;
                float neededV = h * 1.5f + k_GapMeters;

                if (atOrBelowEyeLevel && spaceAbove >= neededV)
                {
                    dirV = 1f; // at or below eye level: place above
                }
                else if (spaceBelow < neededV && spaceAbove >= neededV)
                {
                    dirV = 1f; // near floor: expand upward
                }
            }
            else if (atOrBelowEyeLevel)
            {
                dirV = 1f;
            }
        }

        var slots = new List<LayoutSlotSpec>();
        float stepU = (w + k_GapMeters) * dirU;
        float stepV = (h + k_GapMeters) * dirV;

        switch (kind)
        {
            case WallLayoutKind.SideBySidePair:
                slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(stepU, 0f), scaleMultiplier = 1f });
                break;

            case WallLayoutKind.TriptychRow:
                if (anchorPoster != null && hasBounds)
                {
                    float u = Vector3.Dot(anchorPoster.currentAnchorPointInWorld - bounds.origin, bounds.uAxis);
                    float spaceRight = bounds.maxU - u;
                    float spaceLeft = u - bounds.minU;
                    float oneSideSpan = w * 1.5f + k_GapMeters;
                    float twoSideSpan = w * 2.5f + k_GapMeters * 2f;

                    if (spaceLeft >= twoSideSpan && spaceRight < oneSideSpan)
                    {
                        // Anchor is near the right edge: place the other two to the left
                        float leftStep = -(w + k_GapMeters);
                        slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                        slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(leftStep, 0f), scaleMultiplier = 1f });
                        slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(2f * leftStep, 0f), scaleMultiplier = 1f });
                    }
                    else if (spaceRight >= twoSideSpan && spaceLeft < oneSideSpan)
                    {
                        // Anchor is near the left edge: place the other two to the right
                        float rightStep = (w + k_GapMeters);
                        slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                        slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(rightStep, 0f), scaleMultiplier = 1f });
                        slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(2f * rightStep, 0f), scaleMultiplier = 1f });
                    }
                    else
                    {
                        slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                        slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(stepU, 0f), scaleMultiplier = 1f });
                        slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(-stepU, 0f), scaleMultiplier = 1f });
                    }
                }
                else
                {
                    slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                    slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(stepU, 0f), scaleMultiplier = 1f });
                    slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(-stepU, 0f), scaleMultiplier = 1f });
                }
                break;

            case WallLayoutKind.VerticalStack:
                slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(0f, stepV), scaleMultiplier = 1f });
                break;

            case WallLayoutKind.Grid2x2:
                slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(stepU, 0f), scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(0f, stepV), scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(stepU, stepV), scaleMultiplier = 1f });
                break;

            case WallLayoutKind.GalleryTrio:
            {
                float smallScale = 0.62f;
                float smallW = w * smallScale;
                float smallH = h * smallScale;
                float sideU = (w * 0.5f + k_GapMeters + smallW * 0.5f) * dirU;
                float halfSmallStepV = (smallH + k_GapMeters * 0.8f) * 0.5f;
                slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(sideU, halfSmallStepV), scaleMultiplier = smallScale });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(sideU, -halfSmallStepV), scaleMultiplier = smallScale });
                break;
            }

            case WallLayoutKind.MixedPair:
            {
                float otherW = h;
                float sideU = (w * 0.5f + k_GapMeters + otherW * 0.5f) * dirU;
                slots.Add(new LayoutSlotSpec { offsetUV = Vector2.zero, scaleMultiplier = 1f });
                slots.Add(new LayoutSlotSpec { offsetUV = new Vector2(sideU, 0f), scaleMultiplier = 1f, forceLandscape = !isLandscape });
                break;
            }
        }

        // Compute total bounding footprint of all slots
        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;
        var slotRects = new List<Rect>(slots.Count);

        for (int i = 0; i < slots.Count; i++)
        {
            LayoutSlotSpec s = slots[i];
            float sw = (s.forceLandscape.HasValue && s.forceLandscape.Value != isLandscape ? h : w) * s.scaleMultiplier;
            float sh = (s.forceLandscape.HasValue && s.forceLandscape.Value != isLandscape ? w : h) * s.scaleMultiplier;
            minU = Mathf.Min(minU, s.offsetUV.x - sw * 0.5f);
            maxU = Mathf.Max(maxU, s.offsetUV.x + sw * 0.5f);
            minV = Mathf.Min(minV, s.offsetUV.y - sh * 0.5f);
            maxV = Mathf.Max(maxV, s.offsetUV.y + sh * 0.5f);
            slotRects.Add(new Rect(s.offsetUV.x - sw * 0.5f, s.offsetUV.y - sh * 0.5f, sw, sh));
        }

        float totalW = maxU - minU;
        float totalH = maxV - minV;

        // Must fit inside the wall without squeezing/overlapping
        bool fits = totalW <= wallW + 0.01f && totalH <= wallH + 0.01f;

        if (fits)
        {
            for (int i = 0; i < slotRects.Count; i++)
            {
                for (int j = i + 1; j < slotRects.Count; j++)
                {
                    if (slotRects[i].Overlaps(slotRects[j]))
                    {
                        fits = false;
                        break;
                    }
                }
                if (!fits) break;
            }
        }

        return new EvaluatedLayout
        {
            kind = kind,
            title = title,
            fitsWall = fits,
            buildsOffExisting = anchorPoster != null,
            existingCountOnWall = postersOnWall.Count,
            slots = slots
        };
    }

    // ------------------------------------------------------------------ Apply Layout

    public bool ApplyLayout(WallLayoutKind kind)
    {
        ResolveTargetContext(
            out List<ARInteractable> postersOnWall,
            out Vector3 wallPoint,
            out Vector3 wallNormal,
            out ARPlane wallPlane,
            out WallBounds bounds,
            out bool hasBounds);

        if (wallNormal.sqrMagnitude < 1e-5f)
        {
            WallArtCoach.Toast("Point camera at a wall first", true);
            return false;
        }

        List<EvaluatedLayout> all = EvaluateLayoutsForCurrentWall();
        EvaluatedLayout chosen = default;
        bool found = false;
        for (int i = 0; i < all.Count; i++)
        {
            if (all[i].kind == kind) { chosen = all[i]; found = true; break; }
        }
        if (!found || !chosen.fitsWall)
        {
            WallArtCoach.Toast("Layout doesn't fit on this wall", true);
            return false;
        }

        List<GameObject> availablePrefabs = CollectAvailablePrefabs();
        if (postersOnWall.Count == 0 && availablePrefabs.Count == 0)
        {
            WallArtCoach.Toast("No artwork available to place", true);
            return false;
        }

        ARInteractable anchorPoster = postersOnWall.Count > 0 ? postersOnWall[0] : null;
        Vector3 vAxis = Vector3.up;
        Vector3 uAxis = Vector3.Cross(vAxis, wallNormal).normalized;

        GetPosterSize(anchorPoster != null ? anchorPoster.gameObject : availablePrefabs[0], out float w, out float h, out bool isLandscape);
        float baseScale = anchorPoster != null ? anchorPoster.transform.localScale.x : 1f;
        FrameStyle frameStyle = ArtworkFrame.DefaultStyle;
        if (anchorPoster != null)
        {
            var existingFrame = anchorPoster.GetComponent<ArtworkFrame>();
            if (existingFrame != null) frameStyle = existingFrame.Style;
        }
        ArtworkOrientation baseOrientation = ArtworkSizeManager.Instance != null
            ? ArtworkSizeManager.Instance.GetCurrentOrientation()
            : ArtworkOrientation.Portrait;

        // Compute layout footprint in slot-relative UV so we can shift the group to fit inside WallBounds
        float minRelU = float.MaxValue, maxRelU = float.MinValue;
        float minRelV = float.MaxValue, maxRelV = float.MinValue;
        for (int i = 0; i < chosen.slots.Count; i++)
        {
            LayoutSlotSpec s = chosen.slots[i];
            float sw = (s.forceLandscape.HasValue && s.forceLandscape.Value != isLandscape ? h : w) * s.scaleMultiplier;
            float sh = (s.forceLandscape.HasValue && s.forceLandscape.Value != isLandscape ? w : h) * s.scaleMultiplier;
            minRelU = Mathf.Min(minRelU, s.offsetUV.x - sw * 0.5f);
            maxRelU = Mathf.Max(maxRelU, s.offsetUV.x + sw * 0.5f);
            minRelV = Mathf.Min(minRelV, s.offsetUV.y - sh * 0.5f);
            maxRelV = Mathf.Max(maxRelV, s.offsetUV.y + sh * 0.5f);
        }

        Vector3 baseCenter = anchorPoster != null ? anchorPoster.currentAnchorPointInWorld : wallPoint;
        if (anchorPoster == null)
        {
            baseCenter -= uAxis * (0.5f * (minRelU + maxRelU)) + vAxis * (0.5f * (minRelV + maxRelV));
        }

        // Shift baseCenter inside WallBounds so no slot gets pushed into another slot
        if (hasBounds)
        {
            Vector3 d = baseCenter - bounds.origin;
            float cu = Vector3.Dot(d, bounds.uAxis);
            float cv = Vector3.Dot(d, bounds.vAxis);
            float dn = Vector3.Dot(d, bounds.normal);

            float minAllowedU = bounds.minU - minRelU;
            float maxAllowedU = bounds.maxU - maxRelU;
            float minAllowedV = bounds.minV - minRelV;
            float maxAllowedV = bounds.maxV - maxRelV;

            if (minAllowedU <= maxAllowedU) cu = Mathf.Clamp(cu, minAllowedU, maxAllowedU);
            if (minAllowedV <= maxAllowedV) cv = Mathf.Clamp(cv, minAllowedV, maxAllowedV);

            baseCenter = bounds.origin + bounds.uAxis * cu + bounds.vAxis * cv + bounds.normal * dn;
        }

        // Track already-used artwork titles/textures so newly spawned slots get different images
        var usedTitles = new HashSet<string>();
        for (int i = 0; i < postersOnWall.Count; i++)
        {
            var props = postersOnWall[i].GetComponent<ArtworkProperties>();
            if (props != null && !string.IsNullOrEmpty(props.artworkTitle))
            {
                usedTitles.Add(props.artworkTitle);
            }
        }

        int prefabCursor = 0;
        ARInteractable lastInteracted = null;

        for (int i = 0; i < chosen.slots.Count; i++)
        {
            LayoutSlotSpec slot = chosen.slots[i];
            Vector3 targetPos = baseCenter + uAxis * slot.offsetUV.x + vAxis * slot.offsetUV.y;
            ArtworkOrientation targetOrient = slot.forceLandscape.HasValue
                ? (slot.forceLandscape.Value ? ArtworkOrientation.Landscape : ArtworkOrientation.Portrait)
                : baseOrientation;

            if (i < postersOnWall.Count)
            {
                // Reuse existing poster on this wall and move/scale it into this slot
                ARInteractable existing = postersOnWall[i];
                ArtworkSizeManager.SetArtworkScale(existing.gameObject, baseScale * slot.scaleMultiplier);
                AssignmentScript.Instance.GeometricRegistration(
                    existing.gameObject,
                    targetPos,
                    wallNormal,
                    wallPlane != null ? wallPlane.gameObject : existing.currentARPlane);

                if (ArtworkSizeManager.Instance != null)
                {
                    ArtworkSizeManager.Instance.SetOrientationForObject(existing.gameObject, targetOrient);
                }
                lastInteracted = existing;
            }
            else
            {
                // Pick a different image for each additional slot
                GameObject prefab = PickNextDifferentPrefab(availablePrefabs, usedTitles, ref prefabCursor);
                if (prefab == null) continue;

                GameObject clone = Instantiate(prefab, targetPos, Quaternion.identity);
                ArtworkSource.Tag(clone, prefab);
                clone.SetActive(true);
                ArtworkSizeManager.SetArtworkScale(clone, baseScale * slot.scaleMultiplier);

                if (ArtworkFrame.CanFrame(clone))
                {
                    ArtworkFrame.GetOrAdd(clone).Apply(frameStyle);
                }

                AssignmentScript.Instance.GeometricRegistration(
                    clone,
                    targetPos,
                    wallNormal,
                    wallPlane != null ? wallPlane.gameObject : null);

                if (ArtworkSizeManager.Instance != null)
                {
                    ArtworkSizeManager.Instance.SetOrientationForObject(clone, targetOrient);
                }

                ARInteractable interactable = clone.GetComponent<ARInteractable>();
                if (interactable != null)
                {
                    string instanceName = "LayoutArt_" + clone.GetInstanceID();
                    interactable.objectName = instanceName;
                    clone.name = instanceName;
                    if (clone.GetComponent<WallAttachment>() == null) clone.AddComponent<WallAttachment>();
                    if (ScreenRayInteractor.Instance != null)
                    {
                        ScreenRayInteractor.Instance.arObjects.Add(instanceName);
                    }
                    lastInteracted = interactable;
                }
            }
        }

        // Remove any extra posters if switching from a larger layout (e.g. 4 -> 3)
        for (int i = chosen.slots.Count; i < postersOnWall.Count; i++)
        {
            ARInteractable extra = postersOnWall[i];
            if (extra == null) continue;
            if (ScreenRayInteractor.Instance != null)
            {
                if (ScreenRayInteractor.Instance.currentSelectedObject == extra)
                {
                    ScreenRayInteractor.Instance.ClearSelection();
                }
                if (!string.IsNullOrEmpty(extra.objectName))
                {
                    ScreenRayInteractor.Instance.arObjects.Remove(extra.objectName);
                }
            }
            Destroy(extra.gameObject);
        }

        if (lastInteracted != null)
        {
            Haptics.Medium();
            if (anchorPoster == null && ScreenRayInteractor.Instance != null)
            {
                ScreenRayInteractor.Instance.SetSelection(lastInteracted);
            }
            WallArtCoach.Toast("Layout applied — tap any poster to swap its picture");
            return true;
        }
        return false;
    }

    static List<GameObject> CollectAvailablePrefabs()
    {
        var list = new List<GameObject>();
        if (ObjectListController.Instance != null && ObjectListController.Instance.buttonsContent != null)
        {
            UISelectionButton[] tiles = ObjectListController.Instance.buttonsContent.GetComponentsInChildren<UISelectionButton>(true);
            for (int i = 0; i < tiles.Length; i++)
            {
                if (tiles[i] != null && tiles[i].targetPrefab != null && !list.Contains(tiles[i].targetPrefab))
                {
                    list.Add(tiles[i].targetPrefab);
                }
            }
        }
        return list;
    }

    static GameObject PickNextDifferentPrefab(List<GameObject> prefabs, HashSet<string> usedTitles, ref int cursor)
    {
        if (prefabs == null || prefabs.Count == 0) return null;

        // First try to find one whose title hasn't been used yet
        for (int attempt = 0; attempt < prefabs.Count; attempt++)
        {
            int idx = (cursor + attempt) % prefabs.Count;
            GameObject candidate = prefabs[idx];
            var props = candidate.GetComponent<ArtworkProperties>();
            string title = props != null && !string.IsNullOrEmpty(props.artworkTitle) ? props.artworkTitle : candidate.name;
            if (!usedTitles.Contains(title))
            {
                usedTitles.Add(title);
                cursor = (idx + 1) % prefabs.Count;
                return candidate;
            }
        }

        // All available images are already used; cycle cleanly to the next distinct index
        GameObject fallback = prefabs[cursor % prefabs.Count];
        cursor = (cursor + 1) % prefabs.Count;
        return fallback;
    }

    // ------------------------------------------------------------------ Optional: Alignment Guides

    public Vector3 SnapAndShowGuides(ARInteractable dragging, ARPlane plane, Vector3 candidatePos, float halfW, float halfH)
    {
        if (dragging == null || plane == null || WallBoundsManager.Instance == null)
        {
            HideGuides();
            return candidatePos;
        }

        if (!WallBoundsManager.Instance.TryGetBounds(plane, out WallBounds wb))
        {
            HideGuides();
            return candidatePos;
        }

        Vector3 d = candidatePos - wb.origin;
        float u = Vector3.Dot(d, wb.uAxis);
        float v = Vector3.Dot(d, wb.vAxis);
        float dn = Vector3.Dot(d, wb.normal);

        float bestU = u, bestV = v;
        float bestUDiff = k_SnapThreshold, bestVDiff = k_SnapThreshold;
        bool snapU = false, snapV = false;
        Vector3 uRefPos = Vector3.zero, vRefPos = Vector3.zero;
        float uGuideLevel = u, vGuideLevel = v;

        ARInteractable[] all = FindObjectsByType<ARInteractable>(FindObjectsSortMode.None);
        for (int i = 0; i < all.Length; i++)
        {
            ARInteractable other = all[i];
            if (other == null || other == dragging || !other.gameObject.activeInHierarchy) continue;

            float normalAngle = Vector3.Angle(other.currentNormalDirectionInWorld, wb.normal);
            if (normalAngle > 15f) continue;
            float planeDist = Mathf.Abs(Vector3.Dot(other.currentAnchorPointInWorld - wb.origin, wb.normal));
            if (planeDist > 0.18f) continue;

            Vector3 od = other.currentAnchorPointInWorld - wb.origin;
            float ou = Vector3.Dot(od, wb.uAxis);
            float ov = Vector3.Dot(od, wb.vAxis);

            // Use outside of the frame (including mat + molding), never just the inner picture
            ArtworkFrame.GetOuterWorldHalfExtents(other.gameObject, wb.uAxis, wb.vAxis, out float oHalfW, out float oHalfH);

            // Horizontal (U) alignment: center, left outer frame edge, right outer frame edge
            float uCenterDiff = Mathf.Abs(u - ou);
            if (uCenterDiff < bestUDiff)
            {
                bestUDiff = uCenterDiff;
                bestU = ou;
                snapU = true;
                uRefPos = other.currentAnchorPointInWorld;
                uGuideLevel = ou;
            }

            float leftDiff = Mathf.Abs((u - halfW) - (ou - oHalfW));
            if (leftDiff < bestUDiff)
            {
                bestUDiff = leftDiff;
                bestU = (ou - oHalfW) + halfW;
                snapU = true;
                uRefPos = other.currentAnchorPointInWorld;
                uGuideLevel = ou - oHalfW;
            }

            float rightDiff = Mathf.Abs((u + halfW) - (ou + oHalfW));
            if (rightDiff < bestUDiff)
            {
                bestUDiff = rightDiff;
                bestU = (ou + oHalfW) - halfW;
                snapU = true;
                uRefPos = other.currentAnchorPointInWorld;
                uGuideLevel = ou + oHalfW;
            }

            // Vertical (V) alignment: center, top outer frame edge, bottom outer frame edge
            float vCenterDiff = Mathf.Abs(v - ov);
            if (vCenterDiff < bestVDiff)
            {
                bestVDiff = vCenterDiff;
                bestV = ov;
                snapV = true;
                vRefPos = other.currentAnchorPointInWorld;
                vGuideLevel = ov;
            }

            float topDiff = Mathf.Abs((v + halfH) - (ov + oHalfH));
            if (topDiff < bestVDiff)
            {
                bestVDiff = topDiff;
                bestV = (ov + oHalfH) - halfH;
                snapV = true;
                vRefPos = other.currentAnchorPointInWorld;
                vGuideLevel = ov + oHalfH;
            }

            float botDiff = Mathf.Abs((v - halfH) - (ov - oHalfH));
            if (botDiff < bestVDiff)
            {
                bestVDiff = botDiff;
                bestV = (ov - oHalfH) + halfH;
                snapV = true;
                vRefPos = other.currentAnchorPointInWorld;
                vGuideLevel = ov - oHalfH;
            }
        }

        Vector3 snappedPos = wb.origin + wb.uAxis * bestU + wb.vAxis * bestV + wb.normal * dn;

        if (snapV)
        {
            Vector3 pA = wb.origin + wb.uAxis * bestU + wb.vAxis * vGuideLevel + wb.normal * (dn + 0.004f);
            float refU = Vector3.Dot(vRefPos - wb.origin, wb.uAxis);
            Vector3 pB = wb.origin + wb.uAxis * refU + wb.vAxis * vGuideLevel + wb.normal * (dn + 0.004f);
            ShowGuideLine(ref m_HGuide, "HGuide", pA, pB);
        }
        else if (m_HGuide != null) m_HGuide.enabled = false;

        if (snapU)
        {
            Vector3 pA = wb.origin + wb.uAxis * uGuideLevel + wb.vAxis * bestV + wb.normal * (dn + 0.004f);
            float refV = Vector3.Dot(uRefPos - wb.origin, wb.vAxis);
            Vector3 pB = wb.origin + wb.uAxis * uGuideLevel + wb.vAxis * refV + wb.normal * (dn + 0.004f);
            ShowGuideLine(ref m_VGuide, "VGuide", pA, pB);
        }
        else if (m_VGuide != null) m_VGuide.enabled = false;

        return snappedPos;
    }

    // ------------------------------------------------------------------ Overlap Prevention & Resize Pushing

    /// <summary>
    /// Prevents a placed or dragged poster from overlapping any other poster on the same wall.
    /// The result is always inside the wall's confirmed edges: when the spot the user points at
    /// is taken (or would be once pulled back inside the wall), the poster goes to the nearest
    /// free spot right next to the poster that is in the way.
    /// </summary>
    public Vector3 ResolveOverlapForMovedPoster(ARInteractable moved, ARPlane plane, Vector3 candidatePos, float halfW, float halfH)
    {
        if (plane == null || WallBoundsManager.Instance == null) return candidatePos;
        if (!WallBoundsManager.Instance.TryGetBounds(plane, out WallBounds wb)) return candidatePos;

        const float minGap = 0.02f;

        // Inside the wall first: clamping afterwards could push the poster back onto another one
        Vector3 start = WallBoundsManager.Instance.ClampPointToWall(plane, candidatePos, halfW, halfH, out _);
        Vector3 d = start - wb.origin;
        float u = Vector3.Dot(d, wb.uAxis);
        float v = Vector3.Dot(d, wb.vAxis);
        float dn = Vector3.Dot(d, wb.normal);

        // Everything else hanging on this wall: centre (u, v) and the space each needs around it
        var others = new List<Vector4>();
        bool movedIsOnThisWall = false;
        ARInteractable[] all = FindObjectsByType<ARInteractable>(FindObjectsSortMode.None);
        for (int i = 0; i < all.Length; i++)
        {
            ARInteractable other = all[i];
            if (other == null || !other.gameObject.activeInHierarchy) continue;
            if (other.currentNormalDirectionInWorld.sqrMagnitude < 1e-6f) continue; // not on a wall (e.g. a preview being set up)
            if (Vector3.Angle(other.currentNormalDirectionInWorld, wb.normal) > 15f) continue;
            if (Mathf.Abs(Vector3.Dot(other.currentAnchorPointInWorld - wb.origin, wb.normal)) > 0.18f) continue;
            if (other == moved)
            {
                movedIsOnThisWall = true;
                continue;
            }
            if (ScreenRayInteractor.Instance != null && other.gameObject == ScreenRayInteractor.Instance.previewInstance) continue;

            Vector3 od = other.currentAnchorPointInWorld - wb.origin;
            ArtworkFrame.GetOuterWorldHalfExtents(other.gameObject, wb.uAxis, wb.vAxis, out float oHalfW, out float oHalfH);
            others.Add(new Vector4(Vector3.Dot(od, wb.uAxis), Vector3.Dot(od, wb.vAxis),
                halfW + oHalfW + minGap, halfH + oHalfH + minGap));
        }

        if (!OverlapsAny(others, u, v)) return start;

        // Free spots right beside each poster: slide out sideways or up/down, keeping the other coordinate
        bool found = false;
        float bestU = u, bestV = v, bestDistance = float.MaxValue;
        for (int i = 0; i < others.Count; i++)
        {
            Vector4 o = others[i];
            for (int side = 0; side < 4; side++)
            {
                float cu = side == 0 ? o.x - o.z : side == 1 ? o.x + o.z : u;
                float cv = side == 2 ? o.y - o.w : side == 3 ? o.y + o.w : v;

                Vector3 world = wb.origin + wb.uAxis * cu + wb.vAxis * cv + wb.normal * dn;
                WallBoundsManager.Instance.ClampPointToWall(plane, world, halfW, halfH, out bool outsideWall);
                if (outsideWall || OverlapsAny(others, cu, cv)) continue;

                float distance = (cu - u) * (cu - u) + (cv - v) * (cv - v);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    bestU = cu;
                    bestV = cv;
                    found = true;
                }
            }
        }

        if (found) return wb.origin + wb.uAxis * bestU + wb.vAxis * bestV + wb.normal * dn;

        // Nowhere free nearby: a poster being moved stays where it is; a new one goes where asked
        return moved != null && movedIsOnThisWall ? moved.currentAnchorPointInWorld : start;
    }

    /// <summary>others: x, y = centre on the wall; z, w = centre distance needed to clear it (u, v).</summary>
    static bool OverlapsAny(List<Vector4> others, float u, float v)
    {
        for (int i = 0; i < others.Count; i++)
        {
            Vector4 o = others[i];
            if (o.z - Mathf.Abs(u - o.x) > 0.001f && o.w - Mathf.Abs(v - o.y) > 0.001f) return true;
        }
        return false;
    }

    /// <summary>
    /// After resizing <paramref name="resized"/>, clamps it inside the wall (moving its center
    /// onto the edge if needed) and pushes surrounding posters outward while preserving row/column
    /// layout alignment. If the wall has no room without overlapping, reverts the resize.
    /// </summary>
    public bool ResolveResizeCollisions(ARInteractable resized, float previousScaleX, Vector3 previousPos)
    {
        if (resized == null || WallBoundsManager.Instance == null)
            return true;

        ARPlane plane = resized.currentARPlane != null
            ? resized.currentARPlane.GetComponent<ARPlane>()
            : WallDetection.FindCoplanarWall(resized.currentAnchorPointInWorld, resized.currentNormalDirectionInWorld);

        if (plane == null || !WallBoundsManager.Instance.TryGetBounds(plane, out WallBounds wb))
            return true;

        if (resized.currentARPlane == null)
            resized.currentARPlane = plane.gameObject;

        const float minGap = 0.03f;
        ArtworkFrame.GetOuterWorldHalfExtents(resized.gameObject, wb.uAxis, wb.vAxis, out float rHalfW, out float rHalfH);

        // If resizing makes the poster sit outside the wall, move its center so its outer frame sits on the edge
        Vector3 clampedResizedPos = WallBoundsManager.Instance.ClampPointToWall(
            plane, resized.currentAnchorPointInWorld, rHalfW, rHalfH, out _);

        // Collect all other posters on the same wall
        var neighbors = new List<ARInteractable>();
        var origPositions = new List<Vector3>();
        ARInteractable[] all = FindObjectsByType<ARInteractable>(FindObjectsSortMode.None);
        for (int i = 0; i < all.Length; i++)
        {
            ARInteractable item = all[i];
            if (item == null || item == resized || !item.gameObject.activeInHierarchy) continue;
            if (Vector3.Angle(item.currentNormalDirectionInWorld, wb.normal) > 15f) continue;
            if (Mathf.Abs(Vector3.Dot(item.currentAnchorPointInWorld - wb.origin, wb.normal)) > 0.18f) continue;
            neighbors.Add(item);
            origPositions.Add(item.currentAnchorPointInWorld);
        }

        if (neighbors.Count == 0)
        {
            if ((clampedResizedPos - resized.currentAnchorPointInWorld).sqrMagnitude > 1e-6f)
            {
                AssignmentScript.Instance.GeometricRegistration(resized.gameObject, clampedResizedPos, wb.normal, plane.gameObject);
            }
            return true;
        }

        Vector3 rOrigDelta = previousPos - wb.origin;
        float ruOrig = Vector3.Dot(rOrigDelta, wb.uAxis);
        float rvOrig = Vector3.Dot(rOrigDelta, wb.vAxis);

        Vector3 rDelta = clampedResizedPos - wb.origin;
        float ru = Vector3.Dot(rDelta, wb.uAxis);
        float rv = Vector3.Dot(rDelta, wb.vAxis);
        float rdn = Vector3.Dot(rDelta, wb.normal);

        int count = neighbors.Count;
        float[] origNu = new float[count];
        float[] origNv = new float[count];
        float[] nu = new float[count];
        float[] nv = new float[count];
        float[] nHalfW = new float[count];
        float[] nHalfH = new float[count];

        for (int i = 0; i < count; i++)
        {
            Vector3 nd = neighbors[i].currentAnchorPointInWorld - wb.origin;
            origNu[i] = nu[i] = Vector3.Dot(nd, wb.uAxis);
            origNv[i] = nv[i] = Vector3.Dot(nd, wb.vAxis);
            ArtworkFrame.GetOuterWorldHalfExtents(neighbors[i].gameObject, wb.uAxis, wb.vAxis, out nHalfW[i], out nHalfH[i]);
        }

        // Push neighbors away from resized, then keep same-column / same-row neighbors aligned,
        // then resolve neighbor-to-neighbor overlaps.
        for (int pass = 0; pass < 6; pass++)
        {
            for (int i = 0; i < count; i++)
            {
                float reqU = rHalfW + nHalfW[i] + minGap;
                float reqV = rHalfH + nHalfH[i] + minGap;
                float penU = reqU - Mathf.Abs(nu[i] - ru);
                float penV = reqV - Mathf.Abs(nv[i] - rv);

                if (penU > 0.001f && penV > 0.001f)
                {
                    // Prefer pushing along the axis where they were originally separated in the layout
                    bool pushHoriz = Mathf.Abs(origNu[i] - ruOrig) >= Mathf.Abs(origNv[i] - rvOrig);
                    if (pushHoriz)
                    {
                        float dir = (origNu[i] >= ruOrig) ? 1f : -1f;
                        float targetNu = ru + dir * reqU;
                        float minNu = wb.minU + nHalfW[i];
                        float maxNu = wb.maxU - nHalfW[i];
                        float clampedNu = Mathf.Clamp(targetNu, minNu, maxNu);
                        float leftover = Mathf.Abs(targetNu - clampedNu);
                        nu[i] = clampedNu;

                        if (leftover > 0.001f)
                        {
                            ru = Mathf.Clamp(ru - dir * leftover, wb.minU + rHalfW, wb.maxU - rHalfW);
                        }
                    }
                    else
                    {
                        float dir = (origNv[i] >= rvOrig) ? 1f : -1f;
                        float targetNv = rv + dir * reqV;
                        float minNv = wb.minV + nHalfH[i];
                        float maxNv = wb.maxV - nHalfH[i];
                        float clampedNv = Mathf.Clamp(targetNv, minNv, maxNv);
                        float leftover = Mathf.Abs(targetNv - clampedNv);
                        nv[i] = clampedNv;

                        if (leftover > 0.001f)
                        {
                            rv = Mathf.Clamp(rv - dir * leftover, wb.minV + rHalfH, wb.maxV - rHalfH);
                        }
                    }
                }
            }

            // Preserve column alignment for neighbors that started in the same column
            for (int i = 0; i < count; i++)
            {
                for (int j = i + 1; j < count; j++)
                {
                    if (Mathf.Abs(origNu[i] - origNu[j]) < 0.03f)
                    {
                        float shiftI = Mathf.Abs(nu[i] - origNu[i]);
                        float shiftJ = Mathf.Abs(nu[j] - origNu[j]);
                        float targetU = shiftI >= shiftJ ? nu[i] : nu[j];
                        nu[i] = Mathf.Clamp(targetU, wb.minU + nHalfW[i], wb.maxU - nHalfW[i]);
                        nu[j] = Mathf.Clamp(targetU, wb.minU + nHalfW[j], wb.maxU - nHalfW[j]);
                    }
                    if (Mathf.Abs(origNv[i] - origNv[j]) < 0.03f)
                    {
                        float shiftI = Mathf.Abs(nv[i] - origNv[i]);
                        float shiftJ = Mathf.Abs(nv[j] - origNv[j]);
                        float targetV = shiftI >= shiftJ ? nv[i] : nv[j];
                        nv[i] = Mathf.Clamp(targetV, wb.minV + nHalfH[i], wb.maxV - nHalfH[i]);
                        nv[j] = Mathf.Clamp(targetV, wb.minV + nHalfH[j], wb.maxV - nHalfH[j]);
                    }
                }
            }

            // Resolve neighbor-to-neighbor overlaps
            for (int i = 0; i < count; i++)
            {
                for (int j = i + 1; j < count; j++)
                {
                    float reqU = nHalfW[i] + nHalfW[j] + minGap;
                    float reqV = nHalfH[i] + nHalfH[j] + minGap;
                    float penU = reqU - Mathf.Abs(nu[i] - nu[j]);
                    float penV = reqV - Mathf.Abs(nv[i] - nv[j]);
                    if (penU > 0.001f && penV > 0.001f)
                    {
                        if (penU <= penV)
                        {
                            float dir = origNu[j] >= origNu[i] ? 1f : -1f;
                            nu[j] = Mathf.Clamp(nu[i] + dir * reqU, wb.minU + nHalfW[j], wb.maxU - nHalfW[j]);
                        }
                        else
                        {
                            float dir = origNv[j] >= origNv[i] ? 1f : -1f;
                            nv[j] = Mathf.Clamp(nv[i] + dir * reqV, wb.minV + nHalfH[j], wb.maxV - nHalfH[j]);
                        }
                    }
                }
            }
        }

        // Strict final check: ensure zero overlaps among resized + all neighbors
        for (int i = 0; i < count; i++)
        {
            float reqU = rHalfW + nHalfW[i] + minGap * 0.5f;
            float reqV = rHalfH + nHalfH[i] + minGap * 0.5f;
            if (Mathf.Abs(nu[i] - ru) < reqU - 0.004f && Mathf.Abs(nv[i] - rv) < reqV - 0.004f)
            {
                RevertResize(resized, previousScaleX, previousPos, wb.normal, plane.gameObject);
                return false;
            }
            for (int j = i + 1; j < count; j++)
            {
                float nReqU = nHalfW[i] + nHalfW[j] + minGap * 0.5f;
                float nReqV = nHalfH[i] + nHalfH[j] + minGap * 0.5f;
                if (Mathf.Abs(nu[i] - nu[j]) < nReqU - 0.004f && Mathf.Abs(nv[i] - nv[j]) < nReqV - 0.004f)
                {
                    RevertResize(resized, previousScaleX, previousPos, wb.normal, plane.gameObject);
                    return false;
                }
            }
        }

        // Apply final non-overlapping positions to resized and pushed neighbors
        Vector3 finalResizedPos = wb.origin + wb.uAxis * ru + wb.vAxis * rv + wb.normal * rdn;
        AssignmentScript.Instance.GeometricRegistration(resized.gameObject, finalResizedPos, wb.normal, plane.gameObject);

        for (int i = 0; i < count; i++)
        {
            Vector3 nPos = wb.origin + wb.uAxis * nu[i] + wb.vAxis * nv[i] + wb.normal * rdn;
            if ((nPos - origPositions[i]).sqrMagnitude > 1e-6f)
            {
                AssignmentScript.Instance.GeometricRegistration(neighbors[i].gameObject, nPos, wb.normal, plane.gameObject);
            }
        }
        return true;
    }

    /// <summary>
    /// After a poster was turned on the wall (orientation button or a two-finger twist): keeps it
    /// inside the wall and clear of its neighbours, nudging them aside if needed. When the wall
    /// has no room for the turned poster it is turned back and false is returned.
    /// </summary>
    public bool SettleAfterTurn(ARInteractable poster, Quaternion rotationBefore)
    {
        if (poster == null) return true;
        Vector3 anchor = poster.currentAnchorPointInWorld;
        if (ResolveResizeCollisions(poster, poster.transform.localScale.x, anchor)) return true;

        // Undo the turn, about the point where the poster touches the wall
        Quaternion back = rotationBefore * Quaternion.Inverse(poster.transform.rotation);
        poster.transform.position = anchor + back * (poster.transform.position - anchor);
        poster.transform.rotation = rotationBefore;
        return false;
    }

    static void RevertResize(ARInteractable resized, float previousScaleX, Vector3 previousPos, Vector3 normal, GameObject planeObj)
    {
        ArtworkSizeManager.SetArtworkScale(resized.gameObject, previousScaleX);
        AssignmentScript.Instance.GeometricRegistration(resized.gameObject, previousPos, normal, planeObj);
        WallArtCoach.Toast("Not enough wall space without overlapping", true);
    }

    public void HideGuides()
    {
        if (m_HGuide != null) m_HGuide.enabled = false;
        if (m_VGuide != null) m_VGuide.enabled = false;
    }

    void ShowGuideLine(ref LineRenderer lr, string lineName, Vector3 start, Vector3 end)
    {
        if (lr == null)
        {
            var go = new GameObject(lineName);
            go.transform.SetParent(transform, false);
            lr = go.AddComponent<LineRenderer>();
            lr.positionCount = 2;
            lr.startWidth = 0.005f;
            lr.endWidth = 0.005f;
            lr.useWorldSpace = true;
            if (s_GuideMaterial == null)
            {
                Shader s = Shader.Find("Sprites/Default");
                s_GuideMaterial = new Material(s) { color = new Color(0.25f, 0.72f, 1f, 0.9f) };
            }
            lr.sharedMaterial = s_GuideMaterial;
        }
        lr.enabled = true;
        lr.SetPosition(0, start);
        lr.SetPosition(1, end);
    }

    // ------------------------------------------------------------------ Helpers

    void ResolveTargetContext(
        out List<ARInteractable> postersOnWall,
        out Vector3 wallPoint,
        out Vector3 wallNormal,
        out ARPlane wallPlane,
        out WallBounds bounds,
        out bool hasBounds)
    {
        postersOnWall = new List<ARInteractable>();
        wallPoint = Vector3.zero;
        wallNormal = Vector3.zero;
        wallPlane = null;
        bounds = default;
        hasBounds = false;

        ARInteractable selected = ScreenRayInteractor.Instance != null ? ScreenRayInteractor.Instance.currentSelectedObject : null;
        if (selected != null)
        {
            wallPoint = selected.currentAnchorPointInWorld;
            wallNormal = selected.currentNormalDirectionInWorld.normalized;
            wallPlane = selected.currentARPlane != null ? selected.currentARPlane.GetComponent<ARPlane>() : null;
            postersOnWall.Add(selected);
        }
        else
        {
            WallHit hit = WallDetection.Raycast(new Vector2(Screen.width * 0.5f, Screen.height * 0.55f));
            if (hit.valid)
            {
                wallPoint = hit.point;
                wallNormal = hit.normal.normalized;
                wallPlane = hit.plane != null ? hit.plane.GetComponent<ARPlane>() : null;
            }
        }

        if (wallNormal.sqrMagnitude > 1e-5f)
        {
            ARInteractable[] all = FindObjectsByType<ARInteractable>(FindObjectsSortMode.None);
            for (int i = 0; i < all.Length; i++)
            {
                ARInteractable item = all[i];
                if (item == null || item == selected || !item.gameObject.activeInHierarchy) continue;
                if (Vector3.Angle(item.currentNormalDirectionInWorld, wallNormal) > 15f) continue;
                if (Mathf.Abs(Vector3.Dot(item.currentAnchorPointInWorld - wallPoint, wallNormal)) > 0.18f) continue;
                postersOnWall.Add(item);
            }
        }

        if (wallPlane != null && WallBoundsManager.Instance != null)
        {
            hasBounds = WallBoundsManager.Instance.TryGetBounds(wallPlane, out bounds);
        }
    }

    static void GetPosterSize(GameObject obj, out float width, out float height, out bool isLandscape)
    {
        ArtworkProperties props = obj != null ? obj.GetComponent<ArtworkProperties>() : null;
        Vector2 baseDims = props != null ? props.baseDimensionsMeters : new Vector2(0.297f, 0.420f);
        float scale = obj != null ? obj.transform.localScale.x : 1f;
        float border = 0f;
        if (obj != null && ArtworkFrame.CanFrame(obj))
        {
            var frame = obj.GetComponent<ArtworkFrame>();
            FrameStyle style = frame != null ? frame.Style : ArtworkFrame.DefaultStyle;
            if (style != FrameStyle.None)
            {
                FrameStyleInfo info = FrameCatalog.Get(style);
                border = (info.matWidth + info.moldingWidth) * 2f;
            }
        }
        isLandscape = props != null && props.IsNaturalLandscape;
        if (obj != null && (Mathf.Abs(obj.transform.localEulerAngles.z - 90f) < 35f || Mathf.Abs(obj.transform.localEulerAngles.z - 270f) < 35f))
        {
            isLandscape = !isLandscape;
        }
        width = (baseDims.x + border) * scale;
        height = (baseDims.y + border) * scale;
    }
}
