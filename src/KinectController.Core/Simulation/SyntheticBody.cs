using System.Numerics;

namespace KinectController.Core.Simulation;

/// <summary>
/// A simple articulated stick figure that produces skeleton frames like the Kinect would. Used by the tests
/// and by the app's demo mode, so recognition can be exercised without anyone standing in front of the sensor.
/// Hand positions are given relative to each shoulder in the body's own axes (right, up, forward), in metres.
/// </summary>
public sealed class SyntheticBody
{
    public static readonly Vector3 RestRight = new(0.04f, -0.50f, 0.05f);
    public static readonly Vector3 RestLeft = new(-0.04f, -0.50f, 0.05f);

    private const float UpperArm = 0.28f, Forearm = 0.26f;
    private readonly Random _rng;

    /// <summary>Where the feet are (x, z); y is ignored.</summary>
    public Vector3 Position = new(0f, 0f, 2.5f);
    /// <summary>Height of the floor in world space (the sensor is the origin, so this is minus the sensor height).</summary>
    public float FloorY = -1.0f;
    /// <summary>Heading in radians. 0 faces the sensor.</summary>
    public float Yaw;
    public Vector3 RightHand = RestRight, LeftHand = RestLeft;
    public HandPose RightGrip = HandPose.Open, LeftGrip = HandPose.Open;
    /// <summary>How far each foot is moved from standing (right, up, forward), for kicks and steps.</summary>
    public Vector3 RightFoot, LeftFoot;
    /// <summary>
    /// Where the sensor places the hips. Real sensors report this differently from session to session,
    /// which changes the apparent torso length by 20% or more.
    /// </summary>
    public float HipHeight = 0.95f;
    /// <summary>Simulates sitting behind a desk: hips and legs are guessed by the sensor, and jump around.</summary>
    public bool LowerBodyHidden;
    /// <summary>Chance per frame that the sensor cannot tell whether a hand is open or closed.</summary>
    public double UnknownHands;
    /// <summary>Per-axis sensor jitter in metres.</summary>
    public float Noise = 0.004f;
    public ulong TrackingId = 1;

    public SyntheticBody(int seed = 1)
    {
        _rng = new Random(seed);
    }

    public Vector3 Right => new(MathF.Cos(Yaw), 0, MathF.Sin(Yaw));
    public Vector3 Forward => Vector3.Cross(Vector3.UnitY, Right);

    public Vector3 ToWorld(Vector3 local) =>
        new Vector3(Position.X, FloorY, Position.Z) + Right * local.X + Vector3.UnitY * local.Y + Forward * local.Z;

    public Vector3 ShoulderWorld(Hand h) => ToWorld(new Vector3(h == Hand.Right ? 0.19f : -0.19f, 1.40f, 0f));

    /// <summary>Hand offset (relative to the shoulder) that points the arm from the shoulder at a world position.</summary>
    public Vector3 OffsetToward(Hand h, Vector3 worldTarget, float reach = 0.52f)
    {
        var d = Vector3.Normalize(worldTarget - ShoulderWorld(h));
        return new Vector3(Vector3.Dot(d, Right), d.Y, Vector3.Dot(d, Forward)) * reach;
    }

    /// <summary>Hand offset that puts the hand on the line from the head to a world position (how people actually aim).</summary>
    public Vector3 OffsetOnSightLine(Hand h, Vector3 worldTarget, float reach = 0.5f)
    {
        var head = ToWorld(new Vector3(0, 1.62f, 0));
        var shoulder = ShoulderWorld(h);
        var dir = Vector3.Normalize(worldTarget - head);
        // Walk along the sight line until the hand is "reach" from the shoulder.
        float t = 0.3f;
        for (int i = 0; i < 40 && (head + dir * t - shoulder).Length() < reach; i++) t += 0.02f;
        var hand = head + dir * t - shoulder;
        return new Vector3(Vector3.Dot(hand, Right), hand.Y, Vector3.Dot(hand, Forward));
    }

    public BodyFrame Frame(double time)
    {
        var f = new BodyFrame { Time = time, TrackingId = TrackingId, RightHand = RightGrip, LeftHand = LeftGrip };

        void Set(JointId j, float x, float y, float z) => SetLocal(f, j, new Vector3(x, y, z));

        Set(JointId.SpineBase, 0, HipHeight, 0); Set(JointId.SpineMid, 0, (HipHeight + 1.42f) / 2, 0); Set(JointId.SpineShoulder, 0, 1.42f, 0);
        Set(JointId.Neck, 0, 1.48f, 0); Set(JointId.Head, 0, 1.62f, 0);
        Set(JointId.HipRight, 0.09f, HipHeight - 0.02f, 0); Set(JointId.HipLeft, -0.09f, HipHeight - 0.02f, 0);
        SetLocal(f, JointId.KneeRight, new Vector3(0.10f, 0.50f, 0.02f) + RightFoot * 0.5f);
        SetLocal(f, JointId.AnkleRight, new Vector3(0.10f, 0.08f, 0) + RightFoot);
        SetLocal(f, JointId.FootRight, new Vector3(0.10f, 0.03f, 0.12f) + RightFoot);
        SetLocal(f, JointId.KneeLeft, new Vector3(-0.10f, 0.50f, 0.02f) + LeftFoot * 0.5f);
        SetLocal(f, JointId.AnkleLeft, new Vector3(-0.10f, 0.08f, 0) + LeftFoot);
        SetLocal(f, JointId.FootLeft, new Vector3(-0.10f, 0.03f, 0.12f) + LeftFoot);

        Arm(f, Hand.Right, RightHand);
        Arm(f, Hand.Left, LeftHand);

        for (int i = 0; i < BodyFrame.JointCount; i++)
        {
            f.Tracking[i] = JointTracking.Tracked;
            if (Noise > 0) f.Joints[i] += new Vector3(Gauss(), Gauss(), Gauss()) * Noise;
        }
        if (LowerBodyHidden)
        {
            foreach (var j in new[] { JointId.SpineBase, JointId.HipRight, JointId.HipLeft, JointId.KneeRight, JointId.KneeLeft,
                         JointId.AnkleRight, JointId.AnkleLeft, JointId.FootRight, JointId.FootLeft })
            {
                f.Tracking[(int)j] = JointTracking.Inferred;
                if (j != JointId.SpineBase) f.Joints[(int)j] += new Vector3(Gauss(), Gauss(), Gauss()) * 0.06f;
            }
        }
        if (UnknownHands > 0)
        {
            if (_rng.NextDouble() < UnknownHands) f.RightHand = HandPose.Unknown;
            if (_rng.NextDouble() < UnknownHands) f.LeftHand = HandPose.Unknown;
        }
        return f;
    }

    private void Arm(BodyFrame f, Hand h, Vector3 handOffset)
    {
        float side = h == Hand.Right ? 1f : -1f;
        var arm = BodyFrame.Arm(h);
        var shoulder = new Vector3(0.19f * side, 1.40f, 0f);

        // Two-bone IK: the elbow sits on the circle where the upper-arm and forearm spheres meet, hanging down and out.
        float reach = Math.Clamp(handOffset.Length(), 0.05f, UpperArm + Forearm - 0.002f);
        var axis = Geo.SafeNormalize(handOffset, -Vector3.UnitY);
        var hand = shoulder + axis * reach;
        float a = (UpperArm * UpperArm - Forearm * Forearm + reach * reach) / (2f * reach);
        float r = MathF.Sqrt(MathF.Max(0f, UpperArm * UpperArm - a * a));
        var prefer = new Vector3(0.35f * side, -1f, -0.3f);
        var bend = Geo.SafeNormalize(prefer - axis * Vector3.Dot(prefer, axis), new Vector3(side, 0, 0));
        var elbow = shoulder + axis * a + bend * r;
        var fore = Geo.SafeNormalize(hand - elbow, axis);

        SetLocal(f, arm.Shoulder, shoulder);
        SetLocal(f, arm.Elbow, elbow);
        SetLocal(f, arm.Wrist, hand - fore * 0.06f);
        SetLocal(f, arm.Hand, hand);
        SetLocal(f, arm.Tip, hand + fore * 0.08f);
        SetLocal(f, h == Hand.Right ? JointId.ThumbRight : JointId.ThumbLeft, hand + fore * 0.03f + new Vector3(-0.03f * side, 0.02f, 0));
    }

    private void SetLocal(BodyFrame f, JointId j, Vector3 local) => f.Joints[(int)j] = ToWorld(local);

    private float Gauss()
    {
        double u1 = 1.0 - _rng.NextDouble(), u2 = _rng.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2));
    }
}

/// <summary>A pose both hands should reach at a point in time (seconds from the start of the motion).</summary>
public readonly record struct KeyPose(double T, Vector3 Right, Vector3 Left, HandPose RightGrip = HandPose.Open, HandPose LeftGrip = HandPose.Open,
    Vector3 RightFoot = default, Vector3 LeftFoot = default);

/// <summary>A scripted movement: a list of key poses the hands glide between.</summary>
public sealed class Motion
{
    public List<KeyPose> Keys { get; } = new();
    public double Duration => Keys.Count == 0 ? 0 : Keys[^1].T;

    public Motion Add(double t, Vector3 right, Vector3 left, HandPose rightGrip = HandPose.Open, HandPose leftGrip = HandPose.Open)
    {
        Keys.Add(new KeyPose(t, right, left, rightGrip, leftGrip));
        return this;
    }

    public void Apply(SyntheticBody body, double t)
    {
        if (Keys.Count == 0) return;
        if (t <= Keys[0].T) { Set(body, Keys[0], Keys[0], 0); return; }
        for (int i = 1; i < Keys.Count; i++)
        {
            if (t > Keys[i].T) continue;
            double span = Keys[i].T - Keys[i - 1].T;
            float u = span <= 0 ? 1f : (float)((t - Keys[i - 1].T) / span);
            Set(body, Keys[i - 1], Keys[i], u * u * (3f - 2f * u)); // ease in and out like a real arm
            return;
        }
        Set(body, Keys[^1], Keys[^1], 1);
    }

    private static void Set(SyntheticBody body, KeyPose a, KeyPose b, float u)
    {
        body.RightHand = Vector3.Lerp(a.Right, b.Right, u);
        body.LeftHand = Vector3.Lerp(a.Left, b.Left, u);
        body.RightFoot = Vector3.Lerp(a.RightFoot, b.RightFoot, u);
        body.LeftFoot = Vector3.Lerp(a.LeftFoot, b.LeftFoot, u);
        body.RightGrip = u < 0.5f ? a.RightGrip : b.RightGrip;
        body.LeftGrip = u < 0.5f ? a.LeftGrip : b.LeftGrip;
    }

    /// <summary>The same movement performed a little differently: faster or slower, and not quite the same path.</summary>
    public Motion Vary(Random rng, float speed = 0.2f, float wobble = 0.03f)
    {
        double k = 1.0 + (rng.NextDouble() * 2 - 1) * speed;
        var m = new Motion();
        for (int i = 0; i < Keys.Count; i++)
        {
            var key = Keys[i];
            bool edge = i == 0;
            Vector3 J() => edge ? Vector3.Zero : new Vector3((float)(rng.NextDouble() * 2 - 1), (float)(rng.NextDouble() * 2 - 1), (float)(rng.NextDouble() * 2 - 1)) * wobble;
            m.Keys.Add(key with { T = key.T * k, Right = key.Right + J(), Left = key.Left + J() });
        }
        return m;
    }
}

/// <summary>A small library of movements for tests and the demo.</summary>
public static class Motions
{
    private static Vector3 R => SyntheticBody.RestRight;
    private static Vector3 L => SyntheticBody.RestLeft;
    private static readonly Vector3 EarRight = new(-0.10f, 0.22f, 0.04f);
    private static readonly Vector3 EarLeft = new(0.10f, 0.22f, 0.04f);

    /// <summary>Both hands up to the ears as if taking off headphones, then the right hand throws them forward.</summary>
    public static Motion HeadphoneThrow(Vector3? throwTo = null)
    {
        var end = throwTo ?? new Vector3(0.05f, 0.08f, 0.50f);
        return new Motion()
            .Add(0.00, R, L)
            .Add(0.55, EarRight, EarLeft, HandPose.Closed, HandPose.Closed)
            .Add(0.80, EarRight + new Vector3(0.03f, 0.03f, -0.04f), EarLeft + new Vector3(-0.12f, -0.25f, 0.1f), HandPose.Closed)
            .Add(1.15, end, L);
    }

    public static Motion Wave() => new Motion()
        .Add(0.00, R, L)
        .Add(0.45, new Vector3(0.10f, 0.32f, 0.16f), L)
        .Add(0.70, new Vector3(0.30f, 0.30f, 0.16f), L)
        .Add(0.95, new Vector3(0.02f, 0.32f, 0.16f), L)
        .Add(1.20, new Vector3(0.30f, 0.30f, 0.16f), L)
        .Add(1.45, new Vector3(0.10f, 0.32f, 0.16f), L);

    public static Motion RaiseBoth() => new Motion()
        .Add(0.00, R, L)
        .Add(0.70, new Vector3(0.08f, 0.50f, 0.08f), new Vector3(-0.08f, 0.50f, 0.08f));

    public static Motion PushForward() => new Motion()
        .Add(0.00, R, L)
        .Add(0.40, new Vector3(0.02f, -0.10f, 0.22f), L)
        .Add(0.75, new Vector3(0.02f, 0.02f, 0.52f), L);

    /// <summary>A short kick forward with the right foot, arms left alone.</summary>
    public static Motion Kick()
    {
        var m = new Motion();
        m.Keys.Add(new KeyPose(0.00, R, L));
        m.Keys.Add(new KeyPose(0.35, R, L, RightFoot: new Vector3(0f, 0.22f, 0.42f)));
        m.Keys.Add(new KeyPose(0.75, R, L));
        return m;
    }

    /// <summary>Everyday movements that must not trigger anything.</summary>
    public static Motion[] Fidgets() => new[]
    {
        // scratch the head
        new Motion().Add(0, R, L).Add(0.6, new Vector3(-0.12f, 0.30f, 0.02f), L).Add(1.3, new Vector3(-0.10f, 0.31f, 0.02f), L).Add(1.9, R, L),
        // reach for something on a table
        new Motion().Add(0, R, L).Add(0.7, new Vector3(0.10f, -0.25f, 0.42f), L, HandPose.Open).Add(1.1, new Vector3(0.10f, -0.25f, 0.42f), L, HandPose.Closed).Add(1.8, R, L),
        // hands on hips
        new Motion().Add(0, R, L).Add(0.6, new Vector3(0.08f, -0.42f, -0.02f), new Vector3(-0.08f, -0.42f, -0.02f)).Add(1.6, new Vector3(0.08f, -0.42f, -0.02f), new Vector3(-0.08f, -0.42f, -0.02f)).Add(2.1, R, L),
        // cross the arms
        new Motion().Add(0, R, L).Add(0.7, new Vector3(-0.28f, -0.22f, 0.16f), new Vector3(0.28f, -0.24f, 0.14f)).Add(1.8, new Vector3(-0.28f, -0.22f, 0.16f), new Vector3(0.28f, -0.24f, 0.14f)).Add(2.4, R, L),
        // check a phone held in the left hand
        new Motion().Add(0, R, L).Add(0.6, R, new Vector3(0.10f, -0.15f, 0.26f), HandPose.Open, HandPose.Closed).Add(2.0, R, new Vector3(0.10f, -0.15f, 0.26f), HandPose.Open, HandPose.Closed).Add(2.5, R, L),
        // stretch out to the sides
        new Motion().Add(0, R, L).Add(0.8, new Vector3(0.48f, 0.10f, 0.0f), new Vector3(-0.48f, 0.10f, 0.0f)).Add(1.5, new Vector3(0.48f, 0.12f, 0.0f), new Vector3(-0.48f, 0.12f, 0.0f)).Add(2.2, R, L),
    };
}
