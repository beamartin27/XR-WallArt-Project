using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using UnityEngine.XR.ARFoundation;

/// <summary>
/// Remembers which picture from the drawer a placed artwork was made from, so a saved setup can
/// recreate it later. Added to every artwork when it is spawned.
/// </summary>
public class ArtworkSource : MonoBehaviour
{
    /// <summary>Identifies the picture across launches (see <see cref="SavedLayouts.KeyFor"/>).</summary>
    public string key;

    public static void Tag(GameObject instance, GameObject prefab)
    {
        if (instance == null) return;
        ArtworkSource source = instance.GetComponent<ArtworkSource>();
        if (source == null) source = instance.AddComponent<ArtworkSource>();
        source.key = SavedLayouts.KeyFor(prefab);
    }
}

[Serializable]
public class SavedArtwork
{
    public string key;
    /// <summary>Where the artwork touches the wall, and which way the wall faces (world space).</summary>
    public Vector3 anchor;
    public Vector3 normal;
    /// <summary>The artwork's "up" on the wall: keeps any turn the user gave it.</summary>
    public Vector3 up;
    public float scale = 1f;
    public int frame;
    public int preset;
    public int generalPreset;
    public int orientation;
}

[Serializable]
public class SavedLayout
{
    public string id;
    public string name;
    public string createdUtc;
    /// <summary>The app run this was saved in. World positions only mean something within one run.</summary>
    public string session;
    public List<SavedArtwork> items = new List<SavedArtwork>();

    /// <summary>Small photo of the wall taken when the setup was saved (may be null).</summary>
    [NonSerialized] public Texture2D thumbnail;
}

/// <summary>
/// Saved setups: snapshots of everything hanging on the walls, so the user can try another
/// arrangement and switch back to compare.
///
/// Within one run of the app a setup is restored exactly where it was. In a later run the AR
/// world has a new origin, so the setup is hung again on the wall the phone is pointing at,
/// keeping the pictures' positions relative to each other.
/// </summary>
public static class SavedLayouts
{
    public const int MaxSetups = 8;

    const string k_Folder = "Setups";
    const float k_SameWallAngle = 15f;
    const float k_SameWallDistance = 0.18f;

    static readonly string s_Session = Guid.NewGuid().ToString("N");
    static readonly List<SavedLayout> s_All = new List<SavedLayout>();
    static bool s_Loaded;

    /// <summary>Raised when a setup is saved or deleted.</summary>
    public static event Action Changed;

    static string Folder => Path.Combine(Application.persistentDataPath, k_Folder);

    /// <summary>Saved setups, oldest first.</summary>
    public static IReadOnlyList<SavedLayout> All
    {
        get
        {
            Load();
            return s_All;
        }
    }

    // ---------------------------------------------------------------- identifying pictures

    /// <summary>
    /// A name that identifies a picture from the drawer across launches: the file name for the
    /// user's own photos, the title for built-in artwork. Null if it cannot be found again later.
    /// </summary>
    public static string KeyFor(GameObject prefab)
    {
        if (prefab == null) return null;

        UserArtworkLibrary library = UserArtworkLibrary.Instance;
        if (library != null && library.Owns(prefab)) return library.KeyFor(prefab);

        ArtworkProperties properties = prefab.GetComponent<ArtworkProperties>();
        string title = properties != null && !string.IsNullOrEmpty(properties.artworkTitle) ? properties.artworkTitle : prefab.name;
        return "art:" + title;
    }

    static GameObject FindPrefab(string key)
    {
        if (string.IsNullOrEmpty(key)) return null;

        if (key.StartsWith("photo:"))
            return UserArtworkLibrary.Instance != null ? UserArtworkLibrary.Instance.FindTemplate(key) : null;

        ObjectListController drawer = ObjectListController.Instance;
        if (drawer == null || drawer.buttonsContent == null) return null;
        foreach (UISelectionButton tile in drawer.buttonsContent.GetComponentsInChildren<UISelectionButton>(true))
        {
            if (tile.targetPrefab != null && KeyFor(tile.targetPrefab) == key) return tile.targetPrefab;
        }
        return null;
    }

    /// <summary>Everything currently hanging on the walls.</summary>
    static List<ARInteractable> PlacedArtworks()
    {
        var placed = new List<ARInteractable>();
        GameObject preview = ScreenRayInteractor.Instance != null ? ScreenRayInteractor.Instance.previewInstance : null;
        foreach (ArtworkSource source in UnityEngine.Object.FindObjectsByType<ArtworkSource>(FindObjectsSortMode.None))
        {
            if (source.gameObject == preview) continue;
            ARInteractable interactable = source.GetComponent<ARInteractable>();
            if (interactable != null && interactable.currentNormalDirectionInWorld.sqrMagnitude > 1e-6f)
                placed.Add(interactable);
        }
        return placed;
    }

    /// <summary>Number of pictures currently on the walls.</summary>
    public static int PlacedCount => PlacedArtworks().Count;

    /// <summary>
    /// True if what is on the walls now is exactly one of the setups saved during this run, i.e.
    /// replacing it loses nothing. (Small tolerances: pictures are nudged as walls are refined.)
    /// </summary>
    public static bool CurrentWallIsSaved()
    {
        Load();
        List<ARInteractable> placed = PlacedArtworks();
        foreach (SavedLayout layout in s_All)
        {
            if (layout.session != s_Session || layout.items.Count != placed.Count) continue;

            var unmatched = new List<ARInteractable>(placed);
            foreach (SavedArtwork item in layout.items)
            {
                for (int i = 0; i < unmatched.Count; i++)
                {
                    ARInteractable candidate = unmatched[i];
                    ArtworkSource source = candidate.GetComponent<ArtworkSource>();
                    ArtworkFrame frame = candidate.GetComponent<ArtworkFrame>();
                    if (source == null || source.key != item.key) continue;
                    if ((int)(frame != null ? frame.Style : FrameStyle.None) != item.frame) continue;
                    if (Mathf.Abs(candidate.transform.localScale.x - item.scale) > 0.02f * Mathf.Max(0.1f, item.scale)) continue;
                    if ((candidate.currentAnchorPointInWorld - item.anchor).sqrMagnitude > 0.03f * 0.03f) continue;
                    Vector3 up = candidate.transform.TransformDirection(ObjectUp(candidate));
                    if (Vector3.Angle(up, item.up) > 5f) continue;

                    unmatched.RemoveAt(i);
                    break;
                }
            }
            if (unmatched.Count == 0) return true;
        }
        return false;
    }

    // ---------------------------------------------------------------- saving

    /// <summary>
    /// Saves what is on the walls now. <paramref name="thumbnail"/> (optional) becomes the
    /// setup's picture; this class takes ownership of it. Returns null, with a message for the
    /// user, when there is nothing to save or no room for another setup.
    /// </summary>
    public static SavedLayout SaveCurrent(Texture2D thumbnail, out string problem)
    {
        Load();
        problem = null;

        if (s_All.Count >= MaxSetups)
        {
            problem = "Delete a saved setup first (max " + MaxSetups + ")";
            return null;
        }

        var layout = new SavedLayout
        {
            id = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss_fff"),
            name = NextName(),
            createdUtc = DateTime.UtcNow.ToString("o"),
            session = s_Session,
            thumbnail = thumbnail
        };

        foreach (ARInteractable interactable in PlacedArtworks())
        {
            ArtworkSource source = interactable.GetComponent<ArtworkSource>();
            if (source == null || string.IsNullOrEmpty(source.key)) continue;

            ArtworkFrame frame = interactable.GetComponent<ArtworkFrame>();
            ArtworkProperties properties = interactable.GetComponent<ArtworkProperties>();
            layout.items.Add(new SavedArtwork
            {
                key = source.key,
                anchor = interactable.currentAnchorPointInWorld,
                normal = interactable.currentNormalDirectionInWorld.normalized,
                up = interactable.transform.TransformDirection(ObjectUp(interactable)).normalized,
                scale = interactable.transform.localScale.x,
                frame = (int)(frame != null ? frame.Style : FrameStyle.None),
                preset = properties != null ? (int)properties.currentPreset : (int)ArtworkSizePreset.A3,
                generalPreset = properties != null ? (int)properties.currentGeneralPreset : (int)GeneralSizePreset.Medium,
                orientation = properties != null ? (int)properties.currentOrientation : (int)ArtworkOrientation.Portrait
            });
        }

        if (layout.items.Count == 0)
        {
            problem = "Hang a picture first, then save the setup";
            return null;
        }

        try
        {
            Directory.CreateDirectory(Folder);
            File.WriteAllText(Path.Combine(Folder, layout.id + ".json"), JsonUtility.ToJson(layout));
            if (thumbnail != null)
                File.WriteAllBytes(Path.Combine(Folder, layout.id + ".jpg"), thumbnail.EncodeToJPG(80));
        }
        catch (Exception e)
        {
            // Still usable until the app closes
            Debug.LogWarning("SavedLayouts: could not write setup: " + e.Message);
        }

        s_All.Add(layout);
        Changed?.Invoke();
        return layout;
    }

    static string NextName()
    {
        int highest = 0;
        foreach (SavedLayout layout in s_All)
        {
            if (layout.name == null || !layout.name.StartsWith("Setup ")) continue;
            if (int.TryParse(layout.name.Substring("Setup ".Length), out int number)) highest = Mathf.Max(highest, number);
        }
        return "Setup " + (highest + 1);
    }

    public static void Delete(SavedLayout layout)
    {
        if (layout == null || !s_All.Remove(layout)) return;
        try
        {
            File.Delete(Path.Combine(Folder, layout.id + ".json"));
            File.Delete(Path.Combine(Folder, layout.id + ".jpg"));
        }
        catch (Exception e)
        {
            Debug.LogWarning("SavedLayouts: could not delete setup: " + e.Message);
        }
        if (layout.thumbnail != null) UnityEngine.Object.Destroy(layout.thumbnail);
        Changed?.Invoke();
    }

    static void Load()
    {
        if (s_Loaded) return;
        s_Loaded = true;

        string[] files = Array.Empty<string>();
        try
        {
            if (Directory.Exists(Folder)) files = Directory.GetFiles(Folder, "*.json");
        }
        catch (Exception e)
        {
            Debug.LogWarning("SavedLayouts: could not read saved setups: " + e.Message);
        }
        Array.Sort(files, StringComparer.Ordinal); // ids are timestamps: oldest first

        foreach (string file in files)
        {
            try
            {
                SavedLayout layout = JsonUtility.FromJson<SavedLayout>(File.ReadAllText(file));
                if (layout == null || layout.items == null || layout.items.Count == 0) continue;
                if (string.IsNullOrEmpty(layout.id)) layout.id = Path.GetFileNameWithoutExtension(file);

                string picture = Path.Combine(Folder, layout.id + ".jpg");
                if (File.Exists(picture))
                {
                    var texture = new Texture2D(2, 2, TextureFormat.RGB24, false);
                    if (texture.LoadImage(File.ReadAllBytes(picture), true)) layout.thumbnail = texture;
                    else UnityEngine.Object.Destroy(texture);
                }
                s_All.Add(layout);
            }
            catch (Exception e)
            {
                Debug.LogWarning("SavedLayouts: skipped " + file + ": " + e.Message);
            }
        }
    }

    // ---------------------------------------------------------------- restoring

    /// <summary>
    /// Replaces what is on the walls with a saved setup. Returns false, with a message for the
    /// user, if it could not be done (nothing is changed in that case).
    /// </summary>
    public static bool Restore(SavedLayout layout, out string message)
    {
        message = null;
        ScreenRayInteractor interactor = ScreenRayInteractor.Instance;
        if (layout == null || layout.items.Count == 0 || interactor == null || AssignmentScript.Instance == null)
        {
            message = "That setup could not be opened";
            return false;
        }

        bool sameRun = layout.session == s_Session;

        // From an earlier run: hang it on the wall the phone is pointing at
        WallHit target = default;
        Quaternion turn = Quaternion.identity;
        Vector3 savedCenter = Vector3.zero;
        Vector3 savedWallNormal = Vector3.forward;
        if (!sameRun)
        {
            target = WallDetection.Raycast(new Vector2(Screen.width * 0.5f, Screen.height * 0.55f));
            if (!target.valid)
            {
                message = "Point your phone at the wall first";
                return false;
            }

            MainWall(layout, out savedCenter, out savedWallNormal);
            Vector3 targetNormal = Flat(target.normal);
            turn = Quaternion.AngleAxis(Vector3.SignedAngle(savedWallNormal, targetNormal, Vector3.up), Vector3.up);

            // Keep the whole group inside the wall's known edges
            ARPlane targetPlane = target.plane != null ? target.plane.GetComponent<ARPlane>() : null;
            if (targetPlane != null && WallBoundsManager.Instance != null)
            {
                GroupHalfSize(layout, savedCenter, savedWallNormal, out float halfWidth, out float halfHeight);
                target.point = WallBoundsManager.Instance.ClampPointToWall(targetPlane, target.point, halfWidth, halfHeight, out _);
            }
        }

        // Work out where every picture goes before touching the wall
        var prefabs = new List<GameObject>();
        var anchors = new List<Vector3>();
        var normals = new List<Vector3>();
        var ups = new List<Vector3>();
        var planes = new List<GameObject>();
        var items = new List<SavedArtwork>();

        foreach (SavedArtwork item in layout.items)
        {
            GameObject prefab = FindPrefab(item.key);
            if (prefab == null) continue; // e.g. a photo the user has since removed

            Vector3 anchor = item.anchor;
            Vector3 normal = item.normal.normalized;
            Vector3 up = item.up;
            GameObject plane = null;

            if (sameRun)
            {
                ARPlane wall = WallDetection.FindCoplanarWall(anchor, normal);
                if (wall != null) plane = wall.gameObject;
            }
            else
            {
                anchor = target.point + turn * (anchor - savedCenter);
                normal = turn * normal;
                up = turn * up;

                if (Vector3.Angle(Flat(item.normal), savedWallNormal) <= k_SameWallAngle)
                {
                    // On the wall the user is pointing at
                    normal = target.normal.normalized;
                    anchor -= normal * Vector3.Dot(anchor - target.point, normal);
                    plane = target.plane;
                }
                else
                {
                    // On another wall of the room: only if that wall has been found there too
                    ARPlane wall = WallDetection.FindCoplanarWall(anchor, normal, 0.4f);
                    if (wall == null) continue;
                    normal = wall.transform.up.normalized;
                    anchor -= normal * Vector3.Dot(anchor - wall.transform.position, normal);
                    plane = wall.gameObject;
                }
            }

            prefabs.Add(prefab);
            anchors.Add(anchor);
            normals.Add(normal);
            ups.Add(up);
            planes.Add(plane);
            items.Add(item);
        }

        if (prefabs.Count == 0)
        {
            message = "The pictures in that setup are no longer available";
            return false;
        }

        ClearWalls();

        for (int i = 0; i < prefabs.Count; i++)
            Spawn(prefabs[i], items[i], anchors[i], normals[i], ups[i], planes[i]);

        Haptics.Medium();
        message = prefabs.Count == layout.items.Count
            ? layout.name + " is back on your wall"
            : "Restored " + prefabs.Count + " of " + layout.items.Count + " pictures";
        return true;
    }

    /// <summary>Takes down everything that is hanging on the walls.</summary>
    public static void ClearWalls()
    {
        ScreenRayInteractor interactor = ScreenRayInteractor.Instance;
        if (interactor != null)
        {
            interactor.CancelPlacementPreview();
            interactor.ClearSelection();
        }
        if (WallLayoutManager.Instance != null) WallLayoutManager.Instance.HideGuides();

        foreach (ARInteractable interactable in PlacedArtworks())
        {
            if (interactor != null && !string.IsNullOrEmpty(interactable.objectName))
                interactor.arObjects.Remove(interactable.objectName);
            // Out of the way at once: Destroy only takes effect at the end of the frame
            interactable.gameObject.SetActive(false);
            UnityEngine.Object.Destroy(interactable.gameObject);
        }
    }

    static void Spawn(GameObject prefab, SavedArtwork item, Vector3 anchor, Vector3 normal, Vector3 up, GameObject plane)
    {
        GameObject clone = UnityEngine.Object.Instantiate(prefab, anchor, Quaternion.identity);
        clone.SetActive(true);
        ArtworkSource.Tag(clone, prefab);

        ARInteractable interactable = clone.GetComponent<ARInteractable>();
        if (interactable == null)
        {
            UnityEngine.Object.Destroy(clone);
            return;
        }

        ArtworkSizeManager.SetArtworkScale(clone, item.scale > 0.01f ? item.scale : 1f);
        if (ArtworkFrame.CanFrame(clone))
            ArtworkFrame.GetOrAdd(clone).Apply((FrameStyle)item.frame);

        // Registration keeps the artwork's current "up", so give it the saved one first
        Vector3 objectNormal = interactable.NormalDirectionOfObject.normalized;
        Vector3 upOnWall = Vector3.ProjectOnPlane(up, normal);
        if (objectNormal.sqrMagnitude > 1e-6f && upOnWall.sqrMagnitude > 1e-6f)
        {
            clone.transform.rotation = Quaternion.LookRotation(normal, upOnWall.normalized)
                * Quaternion.Inverse(Quaternion.LookRotation(objectNormal, ObjectUp(interactable)));
        }
        AssignmentScript.Instance.GeometricRegistration(clone, anchor, normal, plane);

        ArtworkProperties properties = clone.GetComponent<ArtworkProperties>();
        if (properties != null)
        {
            properties.currentPreset = (ArtworkSizePreset)item.preset;
            properties.currentGeneralPreset = (GeneralSizePreset)item.generalPreset;
            properties.currentOrientation = (ArtworkOrientation)item.orientation;
        }

        string baseName = properties != null && !string.IsNullOrEmpty(properties.artworkTitle) ? properties.artworkTitle : "Artwork";
        string instanceName = baseName + "_" + clone.GetInstanceID();
        interactable.objectName = instanceName;
        clone.name = instanceName;
        if (clone.GetComponent<WallAttachment>() == null) clone.AddComponent<WallAttachment>();
        if (ScreenRayInteractor.Instance != null) ScreenRayInteractor.Instance.arObjects.Add(instanceName);
    }

    // ---------------------------------------------------------------- geometry helpers

    /// <summary>The artwork's own "up" in its local space, as used by wall registration.</summary>
    static Vector3 ObjectUp(ARInteractable interactable)
    {
        Vector3 objectNormal = interactable.NormalDirectionOfObject.normalized;
        Vector3 objectUp = Vector3.ProjectOnPlane(Vector3.up, objectNormal);
        if (objectUp.sqrMagnitude < 1e-6f) objectUp = Vector3.ProjectOnPlane(Vector3.forward, objectNormal);
        return objectUp.normalized;
    }

    static Vector3 Flat(Vector3 direction)
    {
        direction.y = 0f;
        return direction.sqrMagnitude > 1e-6f ? direction.normalized : Vector3.forward;
    }

    static bool OnSameWall(SavedArtwork a, SavedArtwork b)
    {
        return Vector3.Angle(a.normal, b.normal) <= k_SameWallAngle
            && Mathf.Abs(Vector3.Dot(b.anchor - a.anchor, a.normal)) <= k_SameWallDistance;
    }

    /// <summary>
    /// The wall holding the most pictures of a setup: the centre of those pictures and the
    /// direction the wall faces. A setup from an earlier run is positioned by this wall.
    /// </summary>
    static void MainWall(SavedLayout layout, out Vector3 center, out Vector3 normal)
    {
        SavedArtwork best = layout.items[0];
        int bestCount = 0;
        foreach (SavedArtwork candidate in layout.items)
        {
            int count = 0;
            foreach (SavedArtwork other in layout.items)
                if (OnSameWall(candidate, other)) count++;
            if (count > bestCount)
            {
                bestCount = count;
                best = candidate;
            }
        }

        Vector3 min = best.anchor, max = best.anchor;
        foreach (SavedArtwork item in layout.items)
        {
            if (!OnSameWall(best, item)) continue;
            min = Vector3.Min(min, item.anchor);
            max = Vector3.Max(max, item.anchor);
        }
        center = (min + max) * 0.5f;
        normal = Flat(best.normal);
    }

    /// <summary>Half the width and height the main wall's pictures take up, frames included (roughly).</summary>
    static void GroupHalfSize(SavedLayout layout, Vector3 center, Vector3 wallNormal, out float halfWidth, out float halfHeight)
    {
        Vector3 along = Vector3.Cross(Vector3.up, wallNormal).normalized;
        halfWidth = 0.1f;
        halfHeight = 0.1f;
        foreach (SavedArtwork item in layout.items)
        {
            if (Vector3.Angle(Flat(item.normal), wallNormal) > k_SameWallAngle) continue;
            // A3 is 0.30 x 0.42 m at scale 1; take the larger side so turned pictures fit too
            float reach = 0.25f * Mathf.Max(0.1f, item.scale);
            Vector3 offset = item.anchor - center;
            halfWidth = Mathf.Max(halfWidth, Mathf.Abs(Vector3.Dot(offset, along)) + reach);
            halfHeight = Mathf.Max(halfHeight, Mathf.Abs(offset.y) + reach);
        }
    }
}
