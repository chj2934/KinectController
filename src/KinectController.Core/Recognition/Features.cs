using System.Numerics;

namespace KinectController.Core.Recognition;

/// <summary>The parts of the body a gesture can be made with. A gesture is matched only on the parts it uses.</summary>
public enum BodyPart { RightArm, LeftArm, RightLeg, LeftLeg, Head, Torso }

/// <summary>
/// One measured quantity in the pose vector: a joint position (3 numbers) or a hand's open/closed reading (1).
/// </summary>
/// <param name="Lead">The joint whose movement decides whether its body part is taking part in a gesture.</param>
/// <param name="Mirror">Index of the same measurement on the other side of the body.</param>
public sealed record FeatureSlot(string Name, int Offset, int Count, BodyPart Part, bool Lead, bool Grip, JointId Joint, int Mirror);

/// <summary>
/// Turns a skeleton into a pose vector that does not depend on where the person stands or which way they face:
/// joint positions relative to the upper chest (arms, head) or the hips (legs, torso), expressed in the body's
/// own right/up/forward axes.
///
/// Two things here are deliberate, learned from real recordings:
/// - Positions are in real metres (divided by a fixed 0.5 m), not scaled by the person's measured size. The
///   Kinect's reading of torso length drifts by 20% or more between sessions, especially when the lower body is
///   hidden, and scaling by it made the same movement look different from one day to the next.
/// - The facing direction comes from the shoulders, but a reaching arm drags its own shoulder forward and
///   swings the shoulder line by 10-15 degrees. So each shoulder is trusted less the faster its hand is moving:
///   during a one-armed gesture the heading comes from the other, quiet shoulder, and a real turn of the body
///   is still followed straight away.
/// </summary>
public sealed class FeatureExtractor
{
    public const int Dim = 32;
    /// <summary>Feature units per metre: a value of 1.0 is half a metre.</summary>
    public const float UnitMetres = 0.5f;

    private const float SecondaryWeight = 0.5f; // elbows and knees say less than hands and feet
    private const float GripWeight = 0.3f;

    public static readonly FeatureSlot[] Slots =
    {
        new("right hand", 0, 3, BodyPart.RightArm, true, false, JointId.HandRight, 3),
        new("right elbow", 3, 3, BodyPart.RightArm, false, false, JointId.ElbowRight, 4),
        new("right hand shape", 6, 1, BodyPart.RightArm, false, true, JointId.HandRight, 5),
        new("left hand", 7, 3, BodyPart.LeftArm, true, false, JointId.HandLeft, 0),
        new("left elbow", 10, 3, BodyPart.LeftArm, false, false, JointId.ElbowLeft, 1),
        new("left hand shape", 13, 1, BodyPart.LeftArm, false, true, JointId.HandLeft, 2),
        new("head", 14, 3, BodyPart.Head, true, false, JointId.Head, 6),
        new("torso", 17, 3, BodyPart.Torso, true, false, JointId.SpineBase, 7),
        new("right foot", 20, 3, BodyPart.RightLeg, true, false, JointId.AnkleRight, 10),
        new("right knee", 23, 3, BodyPart.RightLeg, false, false, JointId.KneeRight, 11),
        new("left foot", 26, 3, BodyPart.LeftLeg, true, false, JointId.AnkleLeft, 8),
        new("left knee", 29, 3, BodyPart.LeftLeg, false, false, JointId.KneeLeft, 9),
    };

    private readonly SpeedMeter _speedR = new(3), _speedL = new(3);
    private Vector3 _right = Vector3.UnitX;
    private float _gripR = 0.5f, _gripL = 0.5f;
    private bool _init;

    /// <summary>The body's right-hand direction (horizontal).</summary>
    public Vector3 Right => _right;
    /// <summary>The direction the body is facing (horizontal).</summary>
    public Vector3 Forward => Vector3.Cross(Vector3.UnitY, _right);

    public void Reset()
    {
        _init = false;
        _speedR.Reset();
        _speedL.Reset();
    }

    public void Extract(BodyFrame f, Span<float> dst)
    {
        var chest = f[JointId.SpineShoulder];
        var hips = f[JointId.SpineBase];
        float speedR = _speedR.Push(f[JointId.HandRight] - chest, f.Time), speedL = _speedL.Push(f[JointId.HandLeft] - chest, f.Time);
        if (!_init)
        {
            _init = true;
            var across = f[JointId.ShoulderRight] - f[JointId.ShoulderLeft];
            across.Y = 0;
            _right = Geo.SafeNormalize(across, Vector3.UnitX);
            _gripR = Grip(f.RightHand, 0.5f, 1f);
            _gripL = Grip(f.LeftHand, 0.5f, 1f);
        }
        else
        {
            // Each half of the shoulder line (chest to right shoulder, left shoulder to chest) points the same
            // way when the body is square. Trust each half less the faster that side's hand is moving.
            float trustR = Math.Clamp(1f - speedR / 0.8f, 0.1f, 1f), trustL = Math.Clamp(1f - speedL / 0.8f, 0.1f, 1f);
            Vector3 halfR = f[JointId.ShoulderRight] - chest, halfL = chest - f[JointId.ShoulderLeft];
            halfR.Y = 0;
            halfL.Y = 0;
            var estimate = Geo.SafeNormalize(halfR, Vector3.Zero) * trustR + Geo.SafeNormalize(halfL, Vector3.Zero) * trustL;
            if (estimate.Length() > 0.05f)
            {
                // Smoothed, so a single frame of left/right confusion cannot spin the body frame around.
                var mixed = Vector3.Lerp(_right, Vector3.Normalize(estimate), 0.25f * MathF.Max(trustR, trustL));
                if (mixed.Length() > 0.2f) _right = Vector3.Normalize(mixed);
            }
            _gripR = Grip(f.RightHand, _gripR, 0.5f);
            _gripL = Grip(f.LeftHand, _gripL, 0.5f);
        }

        var fwd = Vector3.Cross(Vector3.UnitY, _right);
        const float k = 1f / UnitMetres;

        Put(dst, 0, f[JointId.HandRight] - chest, fwd, k);
        Put(dst, 3, f[JointId.ElbowRight] - chest, fwd, k * SecondaryWeight);
        dst[6] = _gripR * GripWeight;
        Put(dst, 7, f[JointId.HandLeft] - chest, fwd, k);
        Put(dst, 10, f[JointId.ElbowLeft] - chest, fwd, k * SecondaryWeight);
        dst[13] = _gripL * GripWeight;
        Put(dst, 14, f[JointId.Head] - chest, fwd, k);
        Put(dst, 17, chest - hips, fwd, k);
        Put(dst, 20, f[JointId.AnkleRight] - hips, fwd, k);
        Put(dst, 23, f[JointId.KneeRight] - hips, fwd, k * SecondaryWeight);
        Put(dst, 26, f[JointId.AnkleLeft] - hips, fwd, k);
        Put(dst, 29, f[JointId.KneeLeft] - hips, fwd, k * SecondaryWeight);
    }

    private void Put(Span<float> dst, int at, Vector3 v, Vector3 fwd, float k)
    {
        dst[at] = Vector3.Dot(v, _right) * k;
        dst[at + 1] = v.Y * k;
        dst[at + 2] = Vector3.Dot(v, fwd) * k;
    }

    /// <summary>1 = closed, 0 = open. When the sensor cannot tell, drift slowly back to "don't know" (0.5).</summary>
    private static float Grip(HandPose p, float current, float rate)
    {
        float? target = p switch
        {
            HandPose.Closed => 1f,
            HandPose.Open => 0f,
            HandPose.Lasso => 0.5f,
            _ => null,
        };
        return target is float t ? current + (t - current) * rate : current + (0.5f - current) * 0.04f;
    }

    public static bool GripKnown(HandPose p) => p is HandPose.Open or HandPose.Closed or HandPose.Lasso;

    /// <summary>The joints drawn for a body part (used to highlight what a gesture focuses on).</summary>
    public static JointId[] JointsOf(BodyPart part) => part switch
    {
        BodyPart.RightArm => new[] { JointId.ShoulderRight, JointId.ElbowRight, JointId.WristRight, JointId.HandRight, JointId.HandTipRight },
        BodyPart.LeftArm => new[] { JointId.ShoulderLeft, JointId.ElbowLeft, JointId.WristLeft, JointId.HandLeft, JointId.HandTipLeft },
        BodyPart.RightLeg => new[] { JointId.HipRight, JointId.KneeRight, JointId.AnkleRight, JointId.FootRight },
        BodyPart.LeftLeg => new[] { JointId.HipLeft, JointId.KneeLeft, JointId.AnkleLeft, JointId.FootLeft },
        BodyPart.Head => new[] { JointId.Head, JointId.Neck },
        _ => new[] { JointId.SpineShoulder, JointId.SpineMid, JointId.SpineBase },
    };
}

/// <summary>
/// Picks out and weights the measurements one gesture cares about. Everything else in the pose vector is
/// simply never looked at, so what the rest of the body is doing cannot affect the match.
/// </summary>
public sealed class Projection
{
    public required int[] Source { get; init; }
    public required float[] Factor { get; init; }
    public int Width => Source.Length;

    public void Apply(ReadOnlySpan<float> pose, Span<float> dst)
    {
        for (int k = 0; k < Source.Length; k++) dst[k] = pose[Source[k]] * Factor[k];
    }

    /// <summary>Projects a whole recording (frames x <see cref="FeatureExtractor.Dim"/>) at once.</summary>
    public float[] ApplyAll(float[] poses)
    {
        int n = poses.Length / FeatureExtractor.Dim;
        var result = new float[n * Width];
        for (int t = 0; t < n; t++) Apply(poses.AsSpan(t * FeatureExtractor.Dim, FeatureExtractor.Dim), result.AsSpan(t * Width, Width));
        return result;
    }

    /// <summary>
    /// Builds a projection from a weight per slot (0 = ignore). With <paramref name="mirrored"/>, a live pose is
    /// read as its left-right mirror image, which is how a right-handed gesture is recognised done left-handed.
    /// </summary>
    public static Projection From(float[] slotWeights, bool mirrored = false)
    {
        var source = new List<int>();
        var factor = new List<float>();
        for (int s = 0; s < FeatureExtractor.Slots.Length; s++)
        {
            if (slotWeights[s] <= 0f) continue;
            float w = MathF.Sqrt(slotWeights[s]);
            var from = mirrored ? FeatureExtractor.Slots[FeatureExtractor.Slots[s].Mirror] : FeatureExtractor.Slots[s];
            for (int i = 0; i < from.Count; i++)
            {
                source.Add(from.Offset + i);
                factor.Add(mirrored && from.Count == 3 && i == 0 ? -w : w); // mirroring flips left/right
            }
        }
        return new Projection { Source = source.ToArray(), Factor = factor.ToArray() };
    }
}
