using System.Numerics;

namespace KinectController.Core;

/// <summary>Joint indices. Numeric values match the Kinect v2 SDK's JointType so they can be cast directly.</summary>
public enum JointId
{
    SpineBase = 0, SpineMid = 1, Neck = 2, Head = 3,
    ShoulderLeft = 4, ElbowLeft = 5, WristLeft = 6, HandLeft = 7,
    ShoulderRight = 8, ElbowRight = 9, WristRight = 10, HandRight = 11,
    HipLeft = 12, KneeLeft = 13, AnkleLeft = 14, FootLeft = 15,
    HipRight = 16, KneeRight = 17, AnkleRight = 18, FootRight = 19,
    SpineShoulder = 20, HandTipLeft = 21, ThumbLeft = 22, HandTipRight = 23, ThumbRight = 24,
}

/// <summary>Matches Kinect TrackingState.</summary>
public enum JointTracking : byte { NotTracked = 0, Inferred = 1, Tracked = 2 }

/// <summary>Matches Kinect HandState.</summary>
public enum HandPose : byte { Unknown = 0, NotTracked = 1, Open = 2, Closed = 3, Lasso = 4 }

public enum Hand : byte { Right = 0, Left = 1 }

public readonly record struct ArmJoints(JointId Shoulder, JointId Elbow, JointId Wrist, JointId Hand, JointId Tip);

public readonly record struct Ray(Vector3 Origin, Vector3 Dir);

/// <summary>
/// One tracked body at one instant. Joint positions are in "world" space: metres, origin at the sensor,
/// Y pointing straight up (gravity-corrected), Z pointing horizontally away from the sensor, X to the sensor's left.
/// Instances are treated as immutable once published.
/// </summary>
public sealed class BodyFrame
{
    public const int JointCount = 25;

    public double Time;
    public ulong TrackingId;
    public readonly Vector3[] Joints = new Vector3[JointCount];
    public readonly JointTracking[] Tracking = new JointTracking[JointCount];
    public HandPose RightHand = HandPose.Unknown;
    public HandPose LeftHand = HandPose.Unknown;

    public Vector3 this[JointId j] => Joints[(int)j];
    public JointTracking State(JointId j) => Tracking[(int)j];
    public HandPose HandState(Hand h) => h == Hand.Right ? RightHand : LeftHand;

    public static ArmJoints Arm(Hand h) => h == Hand.Right
        ? new ArmJoints(JointId.ShoulderRight, JointId.ElbowRight, JointId.WristRight, JointId.HandRight, JointId.HandTipRight)
        : new ArmJoints(JointId.ShoulderLeft, JointId.ElbowLeft, JointId.WristLeft, JointId.HandLeft, JointId.HandTipLeft);

    public BodyFrame Clone()
    {
        var c = new BodyFrame { Time = Time, TrackingId = TrackingId, RightHand = RightHand, LeftHand = LeftHand };
        Array.Copy(Joints, c.Joints, JointCount);
        Array.Copy(Tracking, c.Tracking, JointCount);
        return c;
    }
}

public static class Skeleton
{
    public static readonly (JointId A, JointId B)[] Bones =
    {
        (JointId.Head, JointId.Neck), (JointId.Neck, JointId.SpineShoulder), (JointId.SpineShoulder, JointId.SpineMid),
        (JointId.SpineMid, JointId.SpineBase),
        (JointId.SpineShoulder, JointId.ShoulderRight), (JointId.ShoulderRight, JointId.ElbowRight),
        (JointId.ElbowRight, JointId.WristRight), (JointId.WristRight, JointId.HandRight), (JointId.HandRight, JointId.HandTipRight),
        (JointId.SpineShoulder, JointId.ShoulderLeft), (JointId.ShoulderLeft, JointId.ElbowLeft),
        (JointId.ElbowLeft, JointId.WristLeft), (JointId.WristLeft, JointId.HandLeft), (JointId.HandLeft, JointId.HandTipLeft),
        (JointId.SpineBase, JointId.HipRight), (JointId.HipRight, JointId.KneeRight), (JointId.KneeRight, JointId.AnkleRight),
        (JointId.AnkleRight, JointId.FootRight),
        (JointId.SpineBase, JointId.HipLeft), (JointId.HipLeft, JointId.KneeLeft), (JointId.KneeLeft, JointId.AnkleLeft),
        (JointId.AnkleLeft, JointId.FootLeft),
    };
}
