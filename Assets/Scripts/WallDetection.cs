using System.Collections.Generic;
using UnityEngine;
using UnityEngine.XR.ARFoundation;
using UnityEngine.XR.ARSubsystems;

/// <summary>How a wall hit was found, from most to least certain.</summary>
public enum WallHitSource
{
    None,
    /// <summary>Inside the boundary of a detected vertical plane.</summary>
    DetectedPlane,
    /// <summary>
    /// Inside a scanned wall's edges but not on its mapped mesh: the short gap between the mapped
    /// patch and a corner, or between two patches of the same wall.
    /// </summary>
    ExtendedPlane,
    /// <summary>No longer produced: pictures only hang on scanned walls.</summary>
    EstimatedSurface
}

public struct WallHit
{
    public bool valid;
    public Vector3 point;
    /// <summary>Points out of the wall, into the room.</summary>
    public Vector3 normal;
    /// <summary>The detected plane, or null for <see cref="WallHitSource.EstimatedSurface"/>.</summary>
    public GameObject plane;
    public WallHitSource source;
}

/// <summary>
/// Finds the wall under a screen position.
///
/// A wall is only as big as what has been scanned: a hit is accepted only inside the edges
/// <see cref="WallBoundsManager"/> worked out for that wall (its mapped patch, cut or closed at
/// corners, floor and ceiling). Nothing is guessed past those edges, so a picture can never hang
/// in the air beside a wall or in a doorway. To use more of a wall, scan more of it.
///
/// The device sometimes maps one wall as several patches, also slightly in front of each other.
/// Those are one wall: every hit is moved onto that wall's main surface.
/// </summary>
public static class WallDetection
{
    const float k_MaxRayDistance = 12f;
    /// <summary>Slack at a wall's edges, for rounding only.</summary>
    const float k_EdgeTolerance = 0.02f;
    /// <summary>
    /// How far outside a wall's edges a picture that is already hanging may be and still be matched
    /// to that wall (the wall's edges move while the room is being scanned). Not used for placing.
    /// </summary>
    const float k_MaxReattachDistance = 2.5f;
    /// <summary>A wall's normal is horizontal; allow this much |y| for noise.</summary>
    const float k_MaxNormalY = 0.3f;
    /// <summary>Minimum cosine between the view ray and the wall normal (rejects grazing angles).</summary>
    const float k_MinFacing = 0.2f;
    const float k_CoplanarDistance = 0.10f;
    const float k_CoplanarAngle = 12f;

    const PlaneClassifications k_NotAWall =
        PlaneClassifications.DoorFrame | PlaneClassifications.WindowFrame |
        PlaneClassifications.Couch | PlaneClassifications.Seat | PlaneClassifications.Table |
        PlaneClassifications.Floor | PlaneClassifications.Ceiling;
    const PlaneClassifications k_DefinitelyAWall =
        PlaneClassifications.WallFace | PlaneClassifications.InvisibleWallFace;
    const float k_MinUnclassifiedWallHeight = 1.15f;
    const float k_MinUnclassifiedWallArea = 0.65f;

    static ARRaycastManager s_RaycastManager;
    static ARPlaneManager s_PlaneManager;
    static float s_NextManagerLookup;
    static readonly List<ARRaycastHit> s_ARHits = new List<ARRaycastHit>();
    static readonly RaycastHit[] s_PhysicsHits = new RaycastHit[32];

    static Vector3 s_SmoothedNormal;
    static Vector3 s_SmoothedPoint;
    static float s_SmoothedTime = -10f;

    /// <summary>Source of the most recent successful <see cref="Raycast"/> (for diagnostics).</summary>
    public static WallHitSource LastSource { get; private set; }

    /// <summary>Set to false to fall back to detected planes only.</summary>
    public static bool UseEstimatedSurfaces = true;

    public static ARPlaneManager PlaneManager
    {
        get
        {
            FindManagers();
            return s_PlaneManager;
        }
    }

    static void FindManagers()
    {
        if (s_PlaneManager != null && s_RaycastManager != null) return;
        if (Time.unscaledTime < s_NextManagerLookup) return;
        s_NextManagerLookup = Time.unscaledTime + 1f;
        if (s_PlaneManager == null) s_PlaneManager = Object.FindFirstObjectByType<ARPlaneManager>();
        if (s_RaycastManager == null) s_RaycastManager = Object.FindFirstObjectByType<ARRaycastManager>();
    }

    public static bool IsWall(ARPlane plane)
    {
        if (plane == null
            || !plane.gameObject.activeInHierarchy
            || plane.alignment != PlaneAlignment.Vertical
            || plane.subsumedBy != null
            || plane.trackingState == TrackingState.None)
            return false;

        // Explicitly reject ceilings, floors, and classified furniture/openings
        if ((plane.classifications & k_NotAWall) != 0)
            return false;

        // If the device did not classify this plane as a wall, filter out small vertical
        // surfaces such as sides of desks, cabinets, chairs, or props.
        if ((plane.classifications & k_DefinitelyAWall) == 0)
        {
            Vector2 half = plane.extents;
            float area = 4f * half.x * half.y;
            float worldHeight = VerticalHeight(plane);
            if (worldHeight < k_MinUnclassifiedWallHeight && area < k_MinUnclassifiedWallArea)
                return false;
        }

        return true;
    }

    static float VerticalHeight(ARPlane plane)
    {
        Vector3 right = plane.transform.right * (plane.extents.x * 2f);
        Vector3 forward = plane.transform.forward * (plane.extents.y * 2f);
        return Mathf.Abs(right.y) + Mathf.Abs(forward.y);
    }

    /// <summary>Number of logical walls detected so far (coplanar patches merged).</summary>
    public static int WallCount
    {
        get
        {
            if (WallBoundsManager.Instance != null)
                return WallBoundsManager.Instance.LogicalWallCount;

            FindManagers();
            if (s_PlaneManager == null) return 0;
            int count = 0;
            foreach (var plane in s_PlaneManager.trackables)
                if (IsWall(plane)) count++;
            return count;
        }
    }

    /// <summary>Finds the wall under <paramref name="screenPosition"/> (pixels).</summary>
    public static WallHit Raycast(Vector2 screenPosition, Camera camera = null)
    {
        if (camera == null) camera = Camera.main;
        if (camera == null) return default;
        FindManagers();

        Ray ray = camera.ScreenPointToRay(screenPosition);

        // 1. On the mapped mesh of a scanned wall
        WallHit hit = RaycastDetectedPlanes(ray);

        // 2. Off the mesh but inside a scanned wall's edges. The depth the device senses under the
        //    finger says which wall that is; a sensed surface that is not a scanned wall is ignored.
        if (!hit.valid && UseEstimatedSurfaces)
        {
            WallHit estimated = RaycastEstimatedSurface(screenPosition, ray);
            if (estimated.valid)
            {
                ARPlane wall = FindCoplanarWall(estimated.point, estimated.normal, k_CoplanarDistance, k_EdgeTolerance);
                if (wall != null)
                {
                    Vector3 n = wall.transform.up.normalized;
                    float d = Vector3.Dot(estimated.point - wall.transform.position, n);
                    hit = new WallHit
                    {
                        valid = true,
                        point = estimated.point - n * d,
                        normal = n,
                        plane = wall.gameObject,
                        source = WallHitSource.ExtendedPlane
                    };
                }
            }
        }

        // 3. The same, from geometry alone
        if (!hit.valid) hit = RaycastWithinWallEdges(ray);

        if (hit.valid) LastSource = hit.source;
        return hit;
    }

    static WallHit RaycastDetectedPlanes(Ray ray)
    {
        int count = Physics.RaycastNonAlloc(ray, s_PhysicsHits, k_MaxRayDistance);
        ARPlane best = null;
        Vector3 bestPoint = default;
        float bestDistance = Mathf.Infinity;
        for (int i = 0; i < count; i++)
        {
            RaycastHit h = s_PhysicsHits[i];
            if (h.distance >= bestDistance) continue;
            ARPlane plane = h.collider.GetComponentInParent<ARPlane>();
            if (!IsWall(plane)) continue;
            if (WallBoundsManager.Instance != null && !WallBoundsManager.Instance.IsWithinBounds(plane, h.point, 0.02f))
                continue;
            best = plane;
            bestPoint = h.point;
            bestDistance = h.distance;
        }
        if (best == null) return default;
        return OnMainSurface(best, ray, bestPoint, WallHitSource.DetectedPlane);
    }

    /// <summary>
    /// A wall mapped as several patches is still one wall: returns the hit on that wall's main
    /// surface, whichever of its patches the ray met first.
    /// </summary>
    static WallHit OnMainSurface(ARPlane plane, Ray ray, Vector3 point, WallHitSource source)
    {
        ARPlane surface = WallBoundsManager.Instance != null ? WallBoundsManager.Instance.GetMainPlane(plane) : plane;
        Vector3 normal = surface.transform.up.normalized;
        if (surface != plane)
        {
            float denominator = Vector3.Dot(normal, ray.direction);
            float t = Mathf.Abs(denominator) > 1e-4f
                ? Vector3.Dot(surface.transform.position - ray.origin, normal) / denominator
                : -1f;
            point = t > 0f
                ? ray.GetPoint(t)
                : point - normal * Vector3.Dot(point - surface.transform.position, normal);
        }
        return new WallHit
        {
            valid = true,
            point = point,
            normal = normal,
            plane = surface.gameObject,
            source = source
        };
    }

    static WallHit RaycastEstimatedSurface(Vector2 screenPosition, Ray ray)
    {
        if (s_RaycastManager == null || !s_RaycastManager.isActiveAndEnabled || s_RaycastManager.subsystem == null)
            return default;

        s_ARHits.Clear();
        if (!s_RaycastManager.Raycast(screenPosition, s_ARHits, TrackableType.PlaneEstimated))
            return default;

        // Hits are sorted closest-first; the closest one is the surface the user sees.
        foreach (ARRaycastHit arHit in s_ARHits)
        {
            Vector3 point = arHit.pose.position;
            Vector3 toPoint = point - ray.origin;
            if (toPoint.sqrMagnitude < 0.01f || toPoint.magnitude > k_MaxRayDistance) continue;

            // The native raycast works from the camera image; make sure it agrees with the ray
            // through the same pixel of our (possibly orientation-corrected) virtual camera.
            if (Vector3.Angle(ray.direction, toPoint) > 5f) continue;

            Vector3 normal = arHit.pose.up;
            if (Mathf.Abs(normal.y) > k_MaxNormalY) return default; // floor, table, sofa... not a wall

            normal.y = 0f; // walls are vertical: drop the noisy tilt component
            normal.Normalize();
            if (Vector3.Dot(normal, ray.direction) > 0f) normal = -normal; // face the viewer
            if (Vector3.Dot(normal, -ray.direction) < k_MinFacing) return default;

            // Estimates jitter from frame to frame; smooth the normal while the finger stays on one wall
            if (Time.unscaledTime - s_SmoothedTime < 0.5f
                && Vector3.Angle(s_SmoothedNormal, normal) < 20f
                && Mathf.Abs(Vector3.Dot(point - s_SmoothedPoint, s_SmoothedNormal)) < 0.15f)
            {
                normal = Vector3.Slerp(s_SmoothedNormal, normal, 0.2f).normalized;
            }
            s_SmoothedNormal = normal;
            s_SmoothedPoint = point;
            s_SmoothedTime = Time.unscaledTime;

            return new WallHit
            {
                valid = true,
                point = point,
                normal = normal,
                plane = null,
                source = WallHitSource.EstimatedSurface
            };
        }
        return default;
    }

    static WallHit RaycastWithinWallEdges(Ray ray)
    {
        if (s_PlaneManager == null) return default;

        ARPlane best = null;
        Vector3 bestPoint = default;
        float bestDistance = Mathf.Infinity;

        foreach (ARPlane plane in s_PlaneManager.trackables)
        {
            if (!IsWall(plane)) continue;

            Vector3 n = plane.transform.up;
            float denominator = Vector3.Dot(n, ray.direction);
            if (denominator > -k_MinFacing) continue; // behind the wall, or looking along it

            float t = Vector3.Dot(plane.transform.position - ray.origin, n) / denominator;
            if (t < 0.1f || t > k_MaxRayDistance || t >= bestDistance) continue;

            // Never past the wall's edges: nothing says the wall goes on there
            Vector3 point = ray.GetPoint(t);
            if (DistanceOutsideBounds(plane, point) > k_EdgeTolerance) continue;

            best = plane;
            bestPoint = point;
            bestDistance = t;
        }

        if (best == null) return default;
        return OnMainSurface(best, ray, bestPoint, WallHitSource.ExtendedPlane);
    }

    /// <summary>Distance (meters, along the wall) from a point to the plane's mapped rectangle. 0 if inside.</summary>
    public static float DistanceOutsideBounds(ARPlane plane, Vector3 worldPoint)
    {
        if (WallBoundsManager.Instance != null && WallBoundsManager.Instance.TryGetBounds(plane, out WallBounds wb))
        {
            Vector3 delta = worldPoint - wb.origin;
            float u = Vector3.Dot(delta, wb.uAxis);
            float v = Vector3.Dot(delta, wb.vAxis);
            float du = u < wb.minU ? wb.minU - u : (u > wb.maxU ? u - wb.maxU : 0f);
            float dv = v < wb.minV ? wb.minV - v : (v > wb.maxV ? v - wb.maxV : 0f);
            return Mathf.Sqrt(du * du + dv * dv);
        }

        Vector3 local = plane.transform.InverseTransformPoint(worldPoint);
        Vector2 center = plane.centerInPlaneSpace;
        Vector2 half = plane.extents;
        float dx = Mathf.Max(0f, Mathf.Abs(local.x - center.x) - half.x);
        float dz = Mathf.Max(0f, Mathf.Abs(local.z - center.y) - half.y);
        return Mathf.Sqrt(dx * dx + dz * dz);
    }

    /// <summary>
    /// Finds a detected wall that the given point lies on (same surface, same facing), or null.
    /// The result is the wall's main surface when the wall was mapped as several patches.
    /// </summary>
    /// <param name="maxOutside">How far outside the wall's edges the point may be, along the wall.</param>
    public static ARPlane FindCoplanarWall(Vector3 point, Vector3 normal, float maxDistance = k_CoplanarDistance,
        float maxOutside = k_MaxReattachDistance)
    {
        FindManagers();
        if (s_PlaneManager == null) return null;

        ARPlane best = null;
        float bestScore = Mathf.Infinity;
        foreach (ARPlane plane in s_PlaneManager.trackables)
        {
            if (!IsWall(plane)) continue;
            Vector3 n = plane.transform.up;
            if (Vector3.Angle(n, normal) > k_CoplanarAngle) continue;
            float distance = Mathf.Abs(Vector3.Dot(point - plane.transform.position, n));
            if (distance > maxDistance) continue;
            float outside = DistanceOutsideBounds(plane, point);
            if (outside > maxOutside) continue;
            float score = distance + 0.05f * outside;
            if (score < bestScore)
            {
                bestScore = score;
                best = plane;
            }
        }
        if (best != null && WallBoundsManager.Instance != null) best = WallBoundsManager.Instance.GetMainPlane(best);
        return best;
    }
}
