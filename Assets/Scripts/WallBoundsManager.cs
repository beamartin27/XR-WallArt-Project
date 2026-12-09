using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

/// <summary>
/// Bounded 2D region of a vertical wall plane in world space, clipped against
/// intersecting walls (corners), floors, and ceilings so planes never overestimate wall size.
/// </summary>
public struct WallBounds
{
    public ARPlane plane;
    public Vector3 origin;
    public Vector3 normal;   // horizontal, pointing out of the wall into the room
    public Vector3 uAxis;    // horizontal along the wall (Cross(up, normal))
    public Vector3 vAxis;    // Vector3.up

    public float minU;
    public float maxU;
    public float minV;
    public float maxV;

    public bool clippedLeft;
    public bool clippedRight;
    public bool clippedBottom;
    public bool clippedTop;

    public float Width => Mathf.Max(0f, maxU - minU);
    public float Height => Mathf.Max(0f, maxV - minV);
    public bool HasAnyIntersection => clippedLeft || clippedRight || clippedBottom || clippedTop;
}

/// <summary>
/// Computes true physical wall boundaries by intersecting vertical ARPlanes with each other
/// (to find corners) and with horizontal ARPlanes (floor and ceiling).
/// Clips each wall's mesh and MeshCollider to those intersected edges so raycasts, collisions,
/// and wall overlays stop cleanly at room corners instead of overshooting.
/// </summary>
public class WallBoundsManager : MonoBehaviour
{
    public static WallBoundsManager Instance { get; private set; }

    const float k_RefreshInterval = 0.2f;
    const float k_MinCornerAngle = 20f;
    const float k_MaxCornerAngle = 160f;
    const float k_MinWallWidth = 0.25f;
    const float k_MinWallHeight = 0.25f;
    /// <summary>
    /// A mapped wall patch usually stops a little short of the corner. A corner found within this
    /// distance of the patch closes that gap; further away, nothing says the wall reaches it.
    /// </summary>
    const float k_CornerGap = 0.6f;
    const float k_OtherWallMaxReach = 1.8f;
    const float k_InteriorWallMargin = 0.45f;
    const float k_VerticalOverlapTolerance = 0.6f;
    const float k_HorizontalPlaneReachTolerance = 0.05f;
    const float k_MinFloorArea = 0.4f;
    const float k_MergeNormalAngle = 14f;
    const float k_MergePlaneDistance = 0.18f;
    const float k_MergeHorizontalGap = 1.5f;
    const float k_MergeVerticalGap = 0.8f;

    class LogicalWall
    {
        public WallBounds bounds;
        public readonly List<ARPlane> members = new List<ARPlane>();
    }

    ARPlaneManager m_PlaneManager;
    readonly Dictionary<TrackableId, WallBounds> m_Bounds = new Dictionary<TrackableId, WallBounds>();
    readonly HashSet<TrackableId> m_SubscribedPlanes = new HashSet<TrackableId>();
    readonly List<ARPlane> m_Walls = new List<ARPlane>();
    readonly List<ARPlane> m_Horizontals = new List<ARPlane>();
    readonly List<LogicalWall> m_LogicalWalls = new List<LogicalWall>();
    // The patch that stands for each wall's surface (see GetMainPlane)
    readonly Dictionary<TrackableId, ARPlane> m_MainPlanes = new Dictionary<TrackableId, ARPlane>();
    readonly HashSet<TrackableId> m_MainPlaneIds = new HashSet<TrackableId>();
    readonly Dictionary<TrackableId, float> m_Trust = new Dictionary<TrackableId, float>();

    float m_NextRefresh;
    bool m_Dirty = true;

    /// <summary>Number of logical walls after merging coplanar patches.</summary>
    public int LogicalWallCount => m_LogicalWalls.Count;

    /// <summary>Number of wall-to-wall corner intersections currently resolved.</summary>
    public int CornerIntersectionCount { get; private set; }

    /// <summary>Number of vertical walls that have at least one clipped edge (corner, floor, or ceiling).</summary>
    public int BoundedWallCount { get; private set; }

    /// <summary>True if at least one floor (HorizontalUp) plane has been detected.</summary>
    public bool HasFloorPlane { get; private set; }

    public static WallBoundsManager Ensure()
    {
        if (Instance != null) return Instance;
        var go = new GameObject("WallBoundsManager");
        DontDestroyOnLoad(go);
        Instance = go.AddComponent<WallBoundsManager>();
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

    void Start()
    {
        EnsurePlaneManagerMode();
    }

    void OnDestroy()
    {
        if (Instance == this) Instance = null;
        if (m_PlaneManager != null)
        {
            foreach (ARPlane plane in m_PlaneManager.trackables)
            {
                if (plane != null) plane.boundaryChanged -= OnPlaneBoundaryChanged;
            }
        }
        m_SubscribedPlanes.Clear();
    }

    void EnsurePlaneManagerMode()
    {
        if (m_PlaneManager == null) m_PlaneManager = WallDetection.PlaneManager;
        if (m_PlaneManager == null) return;

        // Ensure both vertical (walls) and horizontal (floor/ceiling) planes are detected for intersections
        PlaneDetectionMode desired = m_PlaneManager.requestedDetectionMode
            | PlaneDetectionMode.Vertical
            | PlaneDetectionMode.Horizontal;
        if (m_PlaneManager.requestedDetectionMode != desired)
        {
            m_PlaneManager.requestedDetectionMode = desired;
        }
    }

    void OnPlaneBoundaryChanged(ARPlaneBoundaryChangedEventArgs args)
    {
        m_Dirty = true;
    }

    public void MarkDirty()
    {
        m_Dirty = true;
    }

    public void RefreshAllBounds()
    {
        EnsurePlaneManagerMode();
        if (m_PlaneManager == null) return;

        m_Walls.Clear();
        m_Horizontals.Clear();
        HasFloorPlane = false;

        foreach (ARPlane plane in m_PlaneManager.trackables)
        {
            if (plane == null || !plane.gameObject.activeInHierarchy || plane.subsumedBy != null || plane.trackingState == TrackingState.None)
                continue;

            if (!m_SubscribedPlanes.Contains(plane.trackableId))
            {
                plane.boundaryChanged += OnPlaneBoundaryChanged;
                m_SubscribedPlanes.Add(plane.trackableId);
            }

            if (WallDetection.IsWall(plane))
            {
                m_Walls.Add(plane);
            }
            else if (plane.alignment == PlaneAlignment.HorizontalUp || plane.alignment == PlaneAlignment.HorizontalDown)
            {
                m_Horizontals.Add(plane);
                if (plane.alignment == PlaneAlignment.HorizontalUp && (plane.extents.x * plane.extents.y * 4f) >= k_MinFloorArea)
                {
                    HasFloorPlane = true;
                }
            }
        }

        m_Bounds.Clear();
        m_LogicalWalls.Clear();

        // Most trusted patch first, so each wall is built around it: the biggest patch, with a
        // bonus for the one the device itself calls a wall and for the one already in use (so the
        // wall's surface does not flip between two patches of similar size).
        m_Trust.Clear();
        for (int i = 0; i < m_Walls.Count; i++)
        {
            ARPlane wall = m_Walls[i];
            float trust = wall.extents.x * wall.extents.y;
            if ((wall.classifications & (PlaneClassifications.WallFace | PlaneClassifications.InvisibleWallFace)) != 0) trust *= 1.5f;
            if (m_MainPlaneIds.Contains(wall.trackableId)) trust *= 1.5f;
            m_Trust[wall.trackableId] = trust;
        }
        m_Walls.Sort(CompareTrust);
        m_MainPlanes.Clear();
        m_MainPlaneIds.Clear();

        // 1. Merge coplanar, nearby wall patches into single logical walls
        for (int i = 0; i < m_Walls.Count; i++)
        {
            ARPlane wall = m_Walls[i];
            WallBounds raw = ComputeRawBounds(wall);

            LogicalWall targetGroup = null;
            for (int g = 0; g < m_LogicalWalls.Count; g++)
            {
                if (CanMergeInto(m_LogicalWalls[g].bounds, raw))
                {
                    targetGroup = m_LogicalWalls[g];
                    break;
                }
            }

            if (targetGroup == null)
            {
                targetGroup = new LogicalWall { bounds = raw };
                targetGroup.members.Add(wall);
                m_LogicalWalls.Add(targetGroup);
            }
            else
            {
                MergeBoundsInto(ref targetGroup.bounds, raw);
                targetGroup.members.Add(wall);
            }
        }

        // Re-center each logical wall's origin to the middle of its merged span,
        // keeping rawMinU/rawMaxU as the fallback bounds if no corner intersection is found.
        var rawMinU = new float[m_LogicalWalls.Count];
        var rawMaxU = new float[m_LogicalWalls.Count];
        for (int g = 0; g < m_LogicalWalls.Count; g++)
        {
            RecenterBounds(ref m_LogicalWalls[g].bounds);
            rawMinU[g] = m_LogicalWalls[g].bounds.minU;
            rawMaxU[g] = m_LogicalWalls[g].bounds.maxU;
            m_LogicalWalls[g].bounds.minU -= k_CornerGap;
            m_LogicalWalls[g].bounds.maxU += k_CornerGap;
        }

        int cornerCount = 0;
        int boundedWalls = 0;

        // 2. Intersect logical walls with each other (corners) and with floor/ceiling
        for (int i = 0; i < m_LogicalWalls.Count; i++)
        {
            LogicalWall group = m_LogicalWalls[i];
            WallBounds wb = group.bounds;

            for (int j = 0; j < m_LogicalWalls.Count; j++)
            {
                if (i == j) continue;
                if (TryClipWallWithWall(ref wb, rawMinU[i], rawMaxU[i], m_LogicalWalls[j].bounds, rawMinU[j], rawMaxU[j]))
                {
                    cornerCount++;
                }
            }

            // On any side without a corner intersection, restore the actual detected wall edge
            // so artwork never hangs off the visible plane into empty space.
            if (!wb.clippedLeft) wb.minU = rawMinU[i];
            if (!wb.clippedRight) wb.maxU = rawMaxU[i];

            ClipWallWithHorizontals(ref wb);
            group.bounds = wb;

            if (wb.HasAnyIntersection) boundedWalls++;

            // The first member is the most trusted patch: it is the wall's surface. The others are
            // laid flat onto it, so a patch mapped a few centimetres in front of the wall neither
            // shows as a second wall nor catches pictures.
            ARPlane main = group.members[0];
            m_MainPlaneIds.Add(main.trackableId);
            Vector3 mainPoint = main.transform.position;
            Vector3 mainNormal = main.transform.up.normalized;

            for (int m = 0; m < group.members.Count; m++)
            {
                ARPlane member = group.members[m];
                m_Bounds[member.trackableId] = wb;
                m_MainPlanes[member.trackableId] = main;
                if (wb.HasAnyIntersection || member != main)
                {
                    ApplyMeshAndColliderClip(member, wb, member != main, mainPoint, mainNormal);
                }
            }
        }

        CornerIntersectionCount = cornerCount / 2;
        BoundedWallCount = boundedWalls;
        m_Dirty = false;
    }

    int CompareTrust(ARPlane a, ARPlane b)
    {
        return m_Trust[b.trackableId].CompareTo(m_Trust[a.trackableId]);
    }

    /// <summary>
    /// The device sometimes maps one wall as several patches, next to or slightly in front of each
    /// other. Returns the patch that stands for the wall's surface (the given one if it is alone).
    /// </summary>
    public ARPlane GetMainPlane(ARPlane plane)
    {
        if (plane != null && m_MainPlanes.TryGetValue(plane.trackableId, out ARPlane main) && main != null && WallDetection.IsWall(main))
            return main;
        return plane;
    }

    static bool CanMergeInto(WallBounds existing, WallBounds candidate)
    {
        if (Vector3.Angle(existing.normal, candidate.normal) > k_MergeNormalAngle)
            return false;

        float perpDist = Mathf.Abs(Vector3.Dot(candidate.origin - existing.origin, existing.normal));
        if (perpDist > k_MergePlaneDistance)
            return false;

        // Project candidate's 4 corners into existing's (u, v) frame
        GetProjectedSpan(candidate, existing, out float cMinU, out float cMaxU, out float cMinV, out float cMaxV);

        bool overlapU = cMaxU >= existing.minU - k_MergeHorizontalGap && cMinU <= existing.maxU + k_MergeHorizontalGap;
        bool overlapV = cMaxV >= existing.minV - k_MergeVerticalGap && cMinV <= existing.maxV + k_MergeVerticalGap;
        return overlapU && overlapV;
    }

    static void MergeBoundsInto(ref WallBounds existing, WallBounds candidate)
    {
        GetProjectedSpan(candidate, existing, out float cMinU, out float cMaxU, out float cMinV, out float cMaxV);
        existing.minU = Mathf.Min(existing.minU, cMinU);
        existing.maxU = Mathf.Max(existing.maxU, cMaxU);
        existing.minV = Mathf.Min(existing.minV, cMinV);
        existing.maxV = Mathf.Max(existing.maxV, cMaxV);
    }

    static void GetProjectedSpan(WallBounds source, WallBounds targetFrame, out float minU, out float maxU, out float minV, out float maxV)
    {
        Vector3[] corners =
        {
            source.origin + source.uAxis * source.minU + source.vAxis * source.minV,
            source.origin + source.uAxis * source.maxU + source.vAxis * source.minV,
            source.origin + source.uAxis * source.maxU + source.vAxis * source.maxV,
            source.origin + source.uAxis * source.minU + source.vAxis * source.maxV
        };

        minU = float.MaxValue; maxU = float.MinValue;
        minV = float.MaxValue; maxV = float.MinValue;
        for (int i = 0; i < 4; i++)
        {
            Vector3 d = corners[i] - targetFrame.origin;
            float u = Vector3.Dot(d, targetFrame.uAxis);
            float v = Vector3.Dot(d, targetFrame.vAxis);
            if (u < minU) minU = u;
            if (u > maxU) maxU = u;
            if (v < minV) minV = v;
            if (v > maxV) maxV = v;
        }
    }

    static void RecenterBounds(ref WallBounds wb)
    {
        float midU = 0.5f * (wb.minU + wb.maxU);
        float midV = 0.5f * (wb.minV + wb.maxV);
        wb.origin += wb.uAxis * midU + wb.vAxis * midV;
        wb.minU -= midU;
        wb.maxU -= midU;
        wb.minV -= midV;
        wb.maxV -= midV;
    }

    void LateUpdate()
    {
        if (Time.unscaledTime >= m_NextRefresh)
        {
            m_NextRefresh = Time.unscaledTime + k_RefreshInterval;
            m_Dirty = true;
        }

        if (m_Dirty)
        {
            RefreshAllBounds();
        }
    }

    static WallBounds ComputeRawBounds(ARPlane wall)
    {
        Vector3 n = Vector3.ProjectOnPlane(wall.transform.up, Vector3.up);
        if (n.sqrMagnitude < 1e-5f) n = Vector3.forward;
        n.Normalize();

        Vector3 vAxis = Vector3.up;
        Vector3 uAxis = Vector3.Cross(vAxis, n).normalized;
        Vector3 origin = wall.transform.TransformPoint(new Vector3(wall.centerInPlaneSpace.x, 0f, wall.centerInPlaneSpace.y));

        float minU = float.MaxValue, maxU = float.MinValue;
        float minV = float.MaxValue, maxV = float.MinValue;

        var boundary = wall.boundary;
        if (boundary.IsCreated && boundary.Length > 0)
        {
            for (int k = 0; k < boundary.Length; k++)
            {
                Vector2 b = boundary[k];
                Vector3 wp = wall.transform.TransformPoint(new Vector3(b.x, 0f, b.y));
                Vector3 delta = wp - origin;
                float u = Vector3.Dot(delta, uAxis);
                float v = Vector3.Dot(delta, vAxis);
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }
        }
        else
        {
            Vector2 c = wall.centerInPlaneSpace;
            Vector2 e = wall.extents;
            Vector2[] corners =
            {
                new Vector2(c.x - e.x, c.y - e.y),
                new Vector2(c.x + e.x, c.y - e.y),
                new Vector2(c.x + e.x, c.y + e.y),
                new Vector2(c.x - e.x, c.y + e.y)
            };
            for (int k = 0; k < 4; k++)
            {
                Vector3 wp = wall.transform.TransformPoint(new Vector3(corners[k].x, 0f, corners[k].y));
                Vector3 delta = wp - origin;
                float u = Vector3.Dot(delta, uAxis);
                float v = Vector3.Dot(delta, vAxis);
                if (u < minU) minU = u;
                if (u > maxU) maxU = u;
                if (v < minV) minV = v;
                if (v > maxV) maxV = v;
            }
        }

        if (minU > maxU) { minU = -0.5f; maxU = 0.5f; }
        if (minV > maxV) { minV = -0.5f; maxV = 0.5f; }

        return new WallBounds
        {
            plane = wall,
            origin = origin,
            normal = n,
            uAxis = uAxis,
            vAxis = vAxis,
            minU = minU,
            maxU = maxU,
            minV = minV,
            maxV = maxV
        };
    }

    static bool TryClipWallWithWall(ref WallBounds wb, float wbRawMinU, float wbRawMaxU, WallBounds otherRaw, float otherRawMinU, float otherRawMaxU)
    {
        Vector3 n2 = otherRaw.normal;

        float angle = Vector3.Angle(wb.normal, n2);
        if (angle < k_MinCornerAngle || angle > k_MaxCornerAngle) return false;

        // Solve 2D XZ intersection between line (P1, n1) and line (P2, n2)
        Vector3 p1 = wb.origin;
        Vector3 p2 = otherRaw.origin;

        float a1 = wb.normal.x, b1 = wb.normal.z, c1 = a1 * p1.x + b1 * p1.z;
        float a2 = n2.x, b2 = n2.z, c2 = a2 * p2.x + b2 * p2.z;
        float det = a1 * b2 - a2 * b1;
        if (Mathf.Abs(det) < 1e-4f) return false;

        float ix = (c1 * b2 - c2 * b1) / det;
        float iz = (a1 * c2 - a2 * c1) / det;
        Vector3 intersectionXZ = new Vector3(ix, p1.y, iz);

        // Verify vertical overlap between the two walls
        float wMinY = wb.origin.y + wb.minV;
        float wMaxY = wb.origin.y + wb.maxV;
        float oMinY = otherRaw.origin.y + otherRaw.minV;
        float oMaxY = otherRaw.origin.y + otherRaw.maxV;
        if (wMaxY + k_VerticalOverlapTolerance < oMinY || oMaxY + k_VerticalOverlapTolerance < wMinY)
            return false;

        // The other wall must actually reach near the intersection (prevents far walls from slicing this wall)
        float uOther = Vector3.Dot(intersectionXZ - otherRaw.origin, otherRaw.uAxis);
        if (uOther < otherRawMinU - k_OtherWallMaxReach || uOther > otherRawMaxU + k_OtherWallMaxReach)
            return false;

        // Check where the intersection falls along this wall's overestimated horizontal span
        float uCorner = Vector3.Dot(intersectionXZ - wb.origin, wb.uAxis);
        if (uCorner < wb.minU || uCorner > wb.maxU)
            return false;

        // Don't slice through the interior of a wall that is already continuously mapped across this point
        if (uCorner > wbRawMinU + k_InteriorWallMargin && uCorner < wbRawMaxU - k_InteriorWallMargin)
            return false;

        // Avoid collapsing the wall if the intersection passes right through its center
        if (Mathf.Abs(uCorner) < k_MinWallWidth * 0.5f)
            return false;

        if (uCorner > 0f)
        {
            if (uCorner - wb.minU >= k_MinWallWidth)
            {
                wb.maxU = Mathf.Min(wb.maxU, uCorner);
                wb.clippedRight = true;
                return true;
            }
        }
        else
        {
            if (wb.maxU - uCorner >= k_MinWallWidth)
            {
                wb.minU = Mathf.Max(wb.minU, uCorner);
                wb.clippedLeft = true;
                return true;
            }
        }

        return false;
    }

    void ClipWallWithHorizontals(ref WallBounds wb)
    {
        float wallY = wb.origin.y;
        float bestFloorY = float.MinValue;
        float bestCeilingY = float.MaxValue;

        for (int i = 0; i < m_Horizontals.Count; i++)
        {
            ARPlane hPlane = m_Horizontals[i];
            float hY = hPlane.transform.position.y;

            // Check horizontal proximity of hPlane to this wall
            Vector3 hCenter = hPlane.transform.TransformPoint(new Vector3(hPlane.centerInPlaneSpace.x, 0f, hPlane.centerInPlaneSpace.y));
            float distToWallPlane = Mathf.Abs(Vector3.Dot(hCenter - wb.origin, wb.normal));
            float hRadius = Mathf.Max(hPlane.extents.x, hPlane.extents.y);
            if (distToWallPlane > hRadius + k_HorizontalPlaneReachTolerance) continue;

            float area = hPlane.extents.x * hPlane.extents.y * 4f;

            if (hPlane.alignment == PlaneAlignment.HorizontalUp)
            {
                // Only treat sufficiently large surfaces below the wall center as the floor
                if (hY < wallY - 0.1f && area >= k_MinFloorArea)
                {
                    if (hY > bestFloorY) bestFloorY = hY;
                }
            }
            else if (hPlane.alignment == PlaneAlignment.HorizontalDown)
            {
                if (hY > wallY + 0.1f)
                {
                    if (hY < bestCeilingY) bestCeilingY = hY;
                }
            }
        }

        if (bestFloorY > float.MinValue)
        {
            float floorV = bestFloorY - wallY;
            if (wb.maxV - floorV >= k_MinWallHeight)
            {
                wb.minV = Mathf.Max(wb.minV, floorV);
                wb.clippedBottom = true;
            }
        }

        if (bestCeilingY < float.MaxValue)
        {
            float ceilV = bestCeilingY - wallY;
            if (ceilV - wb.minV >= k_MinWallHeight)
            {
                wb.maxV = Mathf.Min(wb.maxV, ceilV);
                wb.clippedTop = true;
            }
        }
    }

    static void ApplyMeshAndColliderClip(ARPlane wall, WallBounds wb, bool flatten, Vector3 surfacePoint, Vector3 surfaceNormal)
    {
        MeshFilter mf = wall.GetComponent<MeshFilter>();
        if (mf == null || mf.sharedMesh == null) return;

        Mesh mesh = mf.sharedMesh;
        if (mesh.vertexCount == 0) return;

        Vector3[] verts = mesh.vertices;
        bool changed = false;

        for (int i = 0; i < verts.Length; i++)
        {
            Vector3 wp = wall.transform.TransformPoint(verts[i]);
            Vector3 delta = wp - wb.origin;
            float u = Vector3.Dot(delta, wb.uAxis);
            float v = Vector3.Dot(delta, wb.vAxis);
            float dn = Vector3.Dot(delta, wb.normal);

            float cu = Mathf.Clamp(u, wb.minU, wb.maxU);
            float cv = Mathf.Clamp(v, wb.minV, wb.maxV);

            Vector3 clampedWorld = wb.origin + wb.uAxis * cu + wb.vAxis * cv + wb.normal * dn;
            float off = flatten ? Vector3.Dot(clampedWorld - surfacePoint, surfaceNormal) : 0f;

            if (Mathf.Abs(cu - u) > 0.002f || Mathf.Abs(cv - v) > 0.002f || Mathf.Abs(off) > 0.002f)
            {
                verts[i] = wall.transform.InverseTransformPoint(clampedWorld - surfaceNormal * off);
                changed = true;
            }
        }

        if (changed)
        {
            mesh.vertices = verts;
            mesh.RecalculateBounds();

            MeshCollider mc = wall.GetComponent<MeshCollider>();
            if (mc != null)
            {
                mc.sharedMesh = null;
                mc.sharedMesh = mesh;
            }
        }
    }

    public bool TryGetBounds(ARPlane plane, out WallBounds bounds)
    {
        if (plane != null && m_Bounds.TryGetValue(plane.trackableId, out bounds))
            return true;
        bounds = default;
        return false;
    }

    public bool IsWithinBounds(ARPlane plane, Vector3 worldPoint, float margin = 0.02f)
    {
        if (!TryGetBounds(plane, out WallBounds wb)) return true;
        Vector3 delta = worldPoint - wb.origin;
        float u = Vector3.Dot(delta, wb.uAxis);
        float v = Vector3.Dot(delta, wb.vAxis);
        return u >= wb.minU - margin && u <= wb.maxU + margin
            && v >= wb.minV - margin && v <= wb.maxV + margin;
    }

    /// <summary>
    /// Clamps a world point on a wall plane so an artwork of size (halfWidth, halfHeight) stays
    /// inside the wall on every side: at corners, floor and ceiling, and equally at an edge where
    /// the scanned part of the wall simply ends. Nothing is known about the wall past that edge.
    /// </summary>
    public Vector3 ClampPointToWall(ARPlane plane, Vector3 worldPoint, float halfWidth, float halfHeight, out bool wasClamped)
    {
        wasClamped = false;
        if (!TryGetBounds(plane, out WallBounds wb)) return worldPoint;

        Vector3 delta = worldPoint - wb.origin;
        float u = Vector3.Dot(delta, wb.uAxis);
        float v = Vector3.Dot(delta, wb.vAxis);
        float dn = Vector3.Dot(delta, wb.normal);

        float padU = Mathf.Min(halfWidth, wb.Width * 0.45f);
        float padV = Mathf.Min(halfHeight, wb.Height * 0.45f);

        float clampedU = Mathf.Clamp(u, wb.minU + padU, wb.maxU - padU);
        float clampedV = Mathf.Clamp(v, wb.minV + padV, wb.maxV - padV);

        if (Mathf.Abs(clampedU - u) > 0.002f || Mathf.Abs(clampedV - v) > 0.002f)
        {
            wasClamped = true;
            return wb.origin + wb.uAxis * clampedU + wb.vAxis * clampedV + wb.normal * dn;
        }

        return worldPoint;
    }

    /// <summary>
    /// Returns a human-readable distance readout (e.g., "Floor: 135 cm · Edge: 42 cm")
    /// while placing or dragging artwork on a bounded wall.
    /// </summary>
    public string FormatEdgeReadout(ARPlane plane, Vector3 worldPoint, float halfWidth, float halfHeight)
    {
        if (!TryGetBounds(plane, out WallBounds wb)) return string.Empty;

        Vector3 delta = worldPoint - wb.origin;
        float u = Vector3.Dot(delta, wb.uAxis);
        float v = Vector3.Dot(delta, wb.vAxis);

        float distLeft = Mathf.Max(0f, (u - halfWidth) - wb.minU);
        float distRight = Mathf.Max(0f, wb.maxU - (u + halfWidth));
        float distBottom = Mathf.Max(0f, (v - halfHeight) - wb.minV);

        int bottomCm = Mathf.RoundToInt(distBottom * 100f);
        int nearestSideCm = Mathf.RoundToInt(Mathf.Min(distLeft, distRight) * 100f);
        string bottomLabel = wb.clippedBottom ? "Floor" : "Bottom";
        // u runs along Cross(up, normal): for someone facing the wall that is towards their left,
        // so the low-u edge is the one on their right.
        string sideLabel = distLeft <= distRight ? "Right edge" : "Left edge";

        return $"{bottomLabel}: {bottomCm} cm  ·  {sideLabel}: {nearestSideCm} cm";
    }
}
