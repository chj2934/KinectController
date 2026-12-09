using System.Numerics;

namespace KinectController.Core;

public static class Geo
{
    public const float Rad2Deg = 180f / MathF.PI;

    public static float AngleDeg(Vector3 a, Vector3 b)
    {
        float la = a.Length(), lb = b.Length();
        if (la < 1e-6f || lb < 1e-6f) return 180f;
        return MathF.Acos(Math.Clamp(Vector3.Dot(a, b) / (la * lb), -1f, 1f)) * Rad2Deg;
    }

    public static Vector3 SafeNormalize(Vector3 v, Vector3 fallback)
    {
        float l = v.Length();
        return l > 1e-6f ? v / l : fallback;
    }

    /// <summary>
    /// Least-squares point closest to a set of rays (minimises the summed squared perpendicular distance).
    /// Fails when the rays are too close to parallel to pin down a depth, or the answer lies behind a ray.
    /// </summary>
    public static bool IntersectRays(IReadOnlyList<Ray> rays, out Vector3 point, out float rms)
    {
        point = default;
        rms = 0;
        if (rays.Count < 2) return false;

        float maxAngle = 0;
        for (int i = 0; i < rays.Count; i++)
            for (int j = i + 1; j < rays.Count; j++)
                maxAngle = MathF.Max(maxAngle, AngleDeg(rays[i].Dir, rays[j].Dir));
        if (maxAngle < 4f) return false;

        // A p = b with A = sum(I - d d^T), b = sum((I - d d^T) o)
        double a00 = 0, a01 = 0, a02 = 0, a11 = 0, a12 = 0, a22 = 0, b0 = 0, b1 = 0, b2 = 0;
        foreach (var r in rays)
        {
            var d = SafeNormalize(r.Dir, Vector3.UnitZ);
            double dx = d.X, dy = d.Y, dz = d.Z, ox = r.Origin.X, oy = r.Origin.Y, oz = r.Origin.Z;
            double m00 = 1 - dx * dx, m01 = -dx * dy, m02 = -dx * dz, m11 = 1 - dy * dy, m12 = -dy * dz, m22 = 1 - dz * dz;
            a00 += m00; a01 += m01; a02 += m02; a11 += m11; a12 += m12; a22 += m22;
            b0 += m00 * ox + m01 * oy + m02 * oz;
            b1 += m01 * ox + m11 * oy + m12 * oz;
            b2 += m02 * ox + m12 * oy + m22 * oz;
        }

        double det = a00 * (a11 * a22 - a12 * a12) - a01 * (a01 * a22 - a12 * a02) + a02 * (a01 * a12 - a11 * a02);
        if (Math.Abs(det) < 1e-9) return false;

        double px = (b0 * (a11 * a22 - a12 * a12) - a01 * (b1 * a22 - a12 * b2) + a02 * (b1 * a12 - a11 * b2)) / det;
        double py = (a00 * (b1 * a22 - a12 * b2) - b0 * (a01 * a22 - a12 * a02) + a02 * (a01 * b2 - b1 * a02)) / det;
        double pz = (a00 * (a11 * b2 - b1 * a12) - a01 * (a01 * b2 - b1 * a02) + b0 * (a01 * a12 - a11 * a02)) / det;
        point = new Vector3((float)px, (float)py, (float)pz);

        double sum = 0;
        foreach (var r in rays)
        {
            var d = SafeNormalize(r.Dir, Vector3.UnitZ);
            var v = point - r.Origin;
            float along = Vector3.Dot(v, d);
            if (along < 0.15f) return false; // behind (or on top of) the person who pointed
            sum += (v - d * along).LengthSquared();
        }
        rms = (float)Math.Sqrt(sum / rays.Count);
        return true;
    }
}

/// <summary>One Euro filter: heavy smoothing when a joint is still, almost none when it moves fast.</summary>
public struct OneEuroVec3
{
    public float MinCutoff, Beta, DCutoff;
    private Vector3 _x, _dx;
    private bool _init;

    public OneEuroVec3(float minCutoff, float beta, float dCutoff = 1f)
    {
        MinCutoff = minCutoff; Beta = beta; DCutoff = dCutoff;
        _x = default; _dx = default; _init = false;
    }

    public void Reset() => _init = false;

    public Vector3 Filter(Vector3 x, float dt)
    {
        if (!_init || dt <= 0f || dt > 0.5f)
        {
            _init = true; _x = x; _dx = Vector3.Zero;
            return x;
        }
        var dx = (x - _x) / dt;
        _dx += (dx - _dx) * Alpha(DCutoff, dt);
        _x += (x - _x) * Alpha(MinCutoff + Beta * _dx.Length(), dt);
        return _x;
    }

    private static float Alpha(float cutoff, float dt) => 1f / (1f + 1f / (2f * MathF.PI * cutoff * dt));
}

/// <summary>
/// Speed of a joint measured as net displacement over the last few frames. Unlike frame-to-frame speed this
/// is barely affected by sensor jitter, so it can tell "holding still" from "moving slowly" reliably.
/// </summary>
public sealed class SpeedMeter
{
    private readonly Vector3[] _p;
    private readonly double[] _t;
    private int _count, _next;

    public SpeedMeter(int window = 5)
    {
        _p = new Vector3[window + 1];
        _t = new double[window + 1];
    }

    public float Speed { get; private set; }

    public void Reset()
    {
        _count = 0; _next = 0; Speed = 0;
    }

    public float Push(Vector3 p, double time)
    {
        _p[_next] = p; _t[_next] = time;
        _next = (_next + 1) % _p.Length;
        if (_count < _p.Length) _count++;
        int oldest = _count < _p.Length ? 0 : _next;
        int newest = (_next + _p.Length - 1) % _p.Length;
        double dt = _t[newest] - _t[oldest];
        Speed = _count < 2 || dt <= 0 ? 0f : (_p[newest] - _p[oldest]).Length() / (float)dt;
        return Speed;
    }
}

/// <summary>Applies a One Euro filter to every joint of the body being followed.</summary>
public sealed class BodySmoother
{
    private readonly OneEuroVec3[] _filters = new OneEuroVec3[BodyFrame.JointCount];
    private ulong _id;
    private double _lastTime;

    public BodySmoother(float minCutoff = 1.5f, float beta = 4f)
    {
        for (int i = 0; i < _filters.Length; i++) _filters[i] = new OneEuroVec3(minCutoff, beta);
    }

    public void Apply(BodyFrame f)
    {
        if (f.TrackingId != _id)
        {
            _id = f.TrackingId;
            for (int i = 0; i < _filters.Length; i++) _filters[i].Reset();
        }
        float dt = (float)(f.Time - _lastTime);
        _lastTime = f.Time;
        for (int i = 0; i < _filters.Length; i++) f.Joints[i] = _filters[i].Filter(f.Joints[i], dt);
    }
}

/// <summary>
/// Converts Kinect camera space into a gravity-aligned frame using the floor plane the sensor reports,
/// so "up" really is up even when the sensor is tilted. The origin stays at the sensor.
/// </summary>
public sealed class WorldTransform
{
    private Vector3 _up = Vector3.UnitY, _x = Vector3.UnitX, _z = Vector3.UnitZ;
    private bool _hasUp;

    /// <summary>Sensor height above the floor in metres, or 0 when the floor is not in view.</summary>
    public float SensorHeight { get; private set; }
    public Vector3 Up => _up;

    public void UpdateFloor(float a, float b, float c, float d)
    {
        var n = new Vector3(a, b, c);
        float len = n.Length();
        if (len < 0.9f || len > 1.1f || n.Y < 0.5f) return; // no usable floor estimate this frame
        n /= len;
        _up = _hasUp ? Vector3.Normalize(Vector3.Lerp(_up, n, 0.02f)) : n;
        _hasUp = true;
        if (d > 0.05f) SensorHeight = SensorHeight <= 0 ? d : SensorHeight + (d - SensorHeight) * 0.02f;

        _z = Geo.SafeNormalize(Vector3.UnitZ - _up * Vector3.Dot(Vector3.UnitZ, _up), Vector3.UnitZ);
        _x = Vector3.Cross(_up, _z);
    }

    public Vector3 ToWorld(Vector3 cam) => new(Vector3.Dot(cam, _x), Vector3.Dot(cam, _up), Vector3.Dot(cam, _z));
}
