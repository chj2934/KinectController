using System.Globalization;
using System.Numerics;
using System.Windows;
using System.Windows.Media;
using KinectController.Core;
using KinectController.Core.Recognition;
using Point = System.Windows.Point;

namespace KinectController.Controls;

internal static class Paint
{
    public static readonly Brush Back = Frozen(new LinearGradientBrush(Color.FromRgb(0x13, 0x17, 0x1F), Color.FromRgb(0x0B, 0x0D, 0x12), 90));
    public static readonly Brush Text = Solid(0xE7, 0xEA, 0xF0);
    public static readonly Brush Muted = Solid(0x8A, 0x93, 0xA6);
    public static readonly Brush Accent = Solid(0x4C, 0x8D, 0xFF);
    public static readonly Brush Good = Solid(0x37, 0xD3, 0x9A);
    public static readonly Brush Bad = Solid(0xFF, 0x5D, 0x6C);
    public static readonly Brush Warn = Solid(0xFF, 0xB5, 0x47);
    public static readonly Brush Bone = Solid(0xC9, 0xD6, 0xF2);
    public static readonly Brush BoneDim = Solid(0x55, 0x60, 0x78);
    public static readonly Brush Other = Solid(0x3A, 0x42, 0x54);
    public static readonly Brush Track = Solid(0x27, 0x2D, 0x3A);
    public static readonly Pen Grid = FrozenPen(Solid(0x1E, 0x24, 0x30), 1);
    public static readonly Pen GridStrong = FrozenPen(Solid(0x2B, 0x33, 0x44), 1);
    public static readonly Typeface Face = new("Segoe UI");

    public static Brush Solid(byte r, byte g, byte b, byte a = 255) => Frozen(new SolidColorBrush(Color.FromArgb(a, r, g, b)));

    public static T Frozen<T>(T f) where T : Freezable
    {
        f.Freeze();
        return f;
    }

    public static Pen FrozenPen(Brush b, double thickness, bool round = true, double[]? dash = null)
    {
        var p = new Pen(b, thickness);
        if (round) { p.StartLineCap = PenLineCap.Round; p.EndLineCap = PenLineCap.Round; p.LineJoin = PenLineJoin.Round; }
        if (dash != null) p.DashStyle = new DashStyle(dash, 0);
        p.Freeze();
        return p;
    }

    public static FormattedText Label(string text, double size, Brush brush, Visual visual, bool bold = false) =>
        new(text, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            bold ? new Typeface(Face.FontFamily, FontStyles.Normal, FontWeights.SemiBold, FontStretches.Normal) : Face,
            size, brush, VisualTreeHelper.GetDpi(visual).PixelsPerDip);
}

/// <summary>
/// Draws the tracked skeleton as the sensor sees it, mirrored so it reads like a mirror: raise your right hand
/// and the figure's hand on the right of the screen goes up. Can also replay a single recorded frame, centred.
/// </summary>
public sealed class SkeletonView : FrameworkElement
{
    private static readonly Pen RayPen = Paint.FrozenPen(Paint.Solid(0xE7, 0xEA, 0xF0, 90), 1.5, true, new[] { 3.0, 4.0 });
    private static readonly Pen LockPen = Paint.FrozenPen(Paint.Good, 2.5);
    private static readonly Pen TargetPen = Paint.FrozenPen(Paint.Warn, 2);
    private static readonly Pen SliderPen = Paint.FrozenPen(Paint.Good, 3);
    private static readonly Pen SliderRail = Paint.FrozenPen(Paint.Solid(0x37, 0xD3, 0x9A, 140), 3);
    private static readonly Pen SliderRailFaint = Paint.FrozenPen(Paint.Solid(0x37, 0xD3, 0x9A, 55), 2);
    private static readonly Pen ArmingPen = Paint.FrozenPen(Paint.Accent, 3);
    private static readonly Pen WaitingPen = Paint.FrozenPen(Paint.Warn, 3);

    private double _cx, _cy, _f;

    public LiveState? State { get; set; }
    /// <summary>When set, this frame is drawn (centred) instead of the live state.</summary>
    public BodyFrame? Playback { get; set; }
    public IReadOnlyList<TargetRuntime>? Targets { get; set; }
    public float SensorHeight { get; set; }
    /// <summary>Body parts to draw highlighted: the ones the selected gesture is matched on.</summary>
    public IReadOnlyCollection<BodyPart>? Highlight { get; set; }

    private readonly HashSet<JointId> _focusJoints = new();

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;
        var rect = new Rect(0, 0, w, h);
        dc.PushClip(new RectangleGeometry(rect, 10, 10));
        dc.DrawRectangle(Paint.Back, null, rect);

        _focusJoints.Clear();
        if (Highlight != null)
            foreach (var part in Highlight)
                foreach (var j in FeatureExtractor.JointsOf(part)) _focusJoints.Add(j);

        // Fit the Kinect's 70 x 60 degree field of view inside the control.
        _f = Math.Min(w / 2 / Math.Tan(35 * Math.PI / 180), h / 2 / Math.Tan(30 * Math.PI / 180));
        _cx = w / 2;
        _cy = h / 2;

        var playback = Playback;
        if (playback != null)
        {
            // Re-centre the recording so it is framed the same wherever it was performed.
            var mid = playback[JointId.SpineMid];
            var shift = new Vector3(-mid.X, -mid.Y - 0.05f, 2.7f - mid.Z);
            float floor = MathF.Min(playback[JointId.FootLeft].Y, playback[JointId.FootRight].Y) + shift.Y - 0.03f;
            DrawFloor(dc, floor);
            DrawBody(dc, playback, shift, true);
            dc.Pop();
            return;
        }

        DrawFloor(dc, SensorHeight > 0.2f ? -SensorHeight : -1.0f);
        var state = State;
        if (state != null)
        {
            foreach (var other in state.Others) DrawBody(dc, other, Vector3.Zero, false);
            DrawTargets(dc, state.Pointing?.LockedId);
            if (state.Body != null)
            {
                DrawBody(dc, state.Body, Vector3.Zero, true);
                DrawRays(dc, state);
                DrawSlider(dc, state);
            }
        }
        dc.Pop();
    }

    private bool Project(Vector3 p, out Point s, out double scale)
    {
        if (p.Z < 0.25f) { s = default; scale = 0; return false; }
        scale = _f / p.Z;
        s = new Point(_cx + p.X * scale, _cy - p.Y * scale);
        return true;
    }

    private void DrawFloor(DrawingContext dc, float y)
    {
        for (int z = 1; z <= 7; z++)
            if (Project(new Vector3(-5, y, z), out var a, out _) && Project(new Vector3(5, y, z), out var b, out _))
                dc.DrawLine(z % 2 == 0 ? Paint.GridStrong : Paint.Grid, a, b);
        for (int x = -5; x <= 5; x++)
            if (Project(new Vector3(x, y, 0.8f), out var a, out _) && Project(new Vector3(x, y, 7), out var b, out _))
                dc.DrawLine(x == 0 ? Paint.GridStrong : Paint.Grid, a, b);
    }

    private void DrawBody(DrawingContext dc, BodyFrame body, Vector3 shift, bool primary)
    {
        if (!Project(body[JointId.SpineMid] + shift, out _, out double scale)) return;
        double thick = Math.Clamp(0.034 * scale, 2, 12);
        var solid = Paint.FrozenPen(primary ? Paint.Bone : Paint.Other, thick);
        var faint = Paint.FrozenPen(primary ? Paint.BoneDim : Paint.Other, thick * 0.8);
        var focus = Paint.FrozenPen(Paint.Accent, thick * 1.25);

        foreach (var (a, b) in Skeleton.Bones)
        {
            if (body.State(a) == JointTracking.NotTracked || body.State(b) == JointTracking.NotTracked) continue;
            if (!Project(body[a] + shift, out var pa, out _) || !Project(body[b] + shift, out var pb, out _)) continue;
            bool sure = body.State(a) == JointTracking.Tracked && body.State(b) == JointTracking.Tracked;
            bool focused = primary && _focusJoints.Contains(a) && _focusJoints.Contains(b);
            dc.DrawLine(focused ? focus : sure ? solid : faint, pa, pb);
        }

        if (Project(body[JointId.Head] + shift, out var head, out double hs))
            dc.DrawEllipse(primary ? Paint.Solid(0x16, 0x1A, 0x21) : null, primary && _focusJoints.Contains(JointId.Head) ? focus : solid, head, 0.1 * hs, 0.1 * hs);

        if (!primary) return;
        foreach (var hand in new[] { Hand.Right, Hand.Left })
        {
            var joint = BodyFrame.Arm(hand).Hand;
            if (body.State(joint) == JointTracking.NotTracked || !Project(body[joint] + shift, out var p, out double s)) continue;
            Brush fill = body.HandState(hand) switch
            {
                HandPose.Open => Paint.Good,
                HandPose.Closed => Paint.Bad,
                HandPose.Lasso => Paint.Accent,
                _ => Paint.Muted,
            };
            dc.DrawEllipse(fill, null, p, Math.Max(5, 0.05 * s), Math.Max(5, 0.05 * s));
        }
    }

    private void DrawTargets(DrawingContext dc, string? lockedId)
    {
        if (Targets == null) return;
        foreach (var t in Targets)
        {
            if (!t.Placed || !Project(t.Position, out var p, out _)) continue;
            bool locked = t.Def.Id == lockedId;
            dc.DrawEllipse(locked ? Paint.Good : null, locked ? LockPen : TargetPen, p, locked ? 10 : 8, locked ? 10 : 8);
            var label = Paint.Label(t.Def.Name, 12, locked ? Paint.Good : Paint.Warn, this, locked);
            dc.DrawText(label, new Point(p.X - label.Width / 2, p.Y - 28));
        }
    }

    private void DrawRays(DrawingContext dc, LiveState state)
    {
        var ps = state.Pointing;
        if (ps == null) return;
        var locked = ps.LockedId == null ? null : Targets?.FirstOrDefault(t => t.Def.Id == ps.LockedId);
        foreach (var hand in new[] { Hand.Right, Hand.Left })
        {
            bool valid = hand == Hand.Right ? ps.RightValid : ps.LeftValid;
            if (!valid) continue;
            var ray = hand == Hand.Right ? ps.RightRay : ps.LeftRay;
            var start = state.Body![BodyFrame.Arm(hand).Hand];
            bool isLock = locked != null && ps.Hand == hand;
            var end = isLock && locked!.Position.Z > 0.3f ? locked.Position : start + ray.Dir * 1.0f;
            if (end.Z < 0.3f) end = start + ray.Dir * MathF.Max(0.1f, (start.Z - 0.3f) / MathF.Max(0.05f, -ray.Dir.Z));
            if (Project(start, out var a, out _) && Project(end, out var b, out _)) dc.DrawLine(isLock ? LockPen : RayPen, a, b);
        }
    }

    /// <summary>
    /// The hand slider: a ring filling up round the hand while it holds still, then a rail through where it took
    /// hold, along the way it is being moved (both ways, faintly, until that is clear).
    /// </summary>
    private void DrawSlider(DrawingContext dc, LiveState state)
    {
        var slider = state.Slider;
        if (slider == null || state.Body == null) return;
        if (!Project(state.Body[BodyFrame.Arm(slider.Hand).Hand], out var hand, out double scale)) return;
        double r = Math.Max(11, 0.075 * scale);
        if (slider.Phase == SliderPhase.Arming)
        {
            DrawArc(dc, slider.WaitingForOpen ? WaitingPen : ArmingPen, hand, r, slider.Progress);
            return;
        }

        void Rail(Vector3 dir, bool chosen)
        {
            if (Project(slider.Anchor - dir * 0.2f, out var a, out _) && Project(slider.Anchor + dir * 0.2f, out var b, out _))
                dc.DrawLine(chosen ? SliderRail : SliderRailFaint, a, b);
        }
        if (slider.Axis != SliderAxis.Scrub) Rail(Vector3.UnitY, slider.Axis == SliderAxis.Volume);
        if (slider.Axis != SliderAxis.Volume) Rail(slider.Right, slider.Axis == SliderAxis.Scrub);
        dc.DrawEllipse(null, SliderPen, hand, r, r);
    }

    private static void DrawArc(DrawingContext dc, Pen pen, Point c, double r, double fraction)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        if (fraction <= 0.01) return;
        if (fraction >= 0.995)
        {
            dc.DrawEllipse(null, pen, c, r, r);
            return;
        }
        double angle = fraction * 2 * Math.PI;
        var arc = new StreamGeometry();
        using (var g = arc.Open())
        {
            g.BeginFigure(new Point(c.X, c.Y - r), false, false);
            g.ArcTo(new Point(c.X + r * Math.Sin(angle), c.Y - r * Math.Cos(angle)), new Size(r, r), 0, fraction > 0.5, SweepDirection.Clockwise, true, false);
        }
        arc.Freeze();
        dc.DrawGeometry(null, pen, arc);
    }
}

/// <summary>The room from above: the sensor and its field of view, the person, where they are pointing, and the targets.</summary>
public sealed class RoomMapView : FrameworkElement
{
    private static readonly Brush Fov = Paint.Solid(0x4C, 0x8D, 0xFF, 22);
    private static readonly Pen FovPen = Paint.FrozenPen(Paint.Solid(0x4C, 0x8D, 0xFF, 70), 1);
    private static readonly Pen RayPen = Paint.FrozenPen(Paint.Solid(0xE7, 0xEA, 0xF0, 110), 1.5, true, new[] { 3.0, 4.0 });
    private static readonly Pen LockPen = Paint.FrozenPen(Paint.Good, 2.5);
    private static readonly Pen SamplePen = Paint.FrozenPen(Paint.Solid(0xFF, 0xB5, 0x47, 150), 1.5);
    private static readonly Pen BodyPen = Paint.FrozenPen(Paint.Bone, 2);

    public LiveState? State { get; set; }
    public IReadOnlyList<TargetRuntime>? Targets { get; set; }
    /// <summary>Target whose pointing samples should be drawn (the one being edited).</summary>
    public string? SelectedId { get; set; }
    public RayModel RayModel { get; set; }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w < 20 || h < 20) return;
        var rect = new Rect(0, 0, w, h);
        dc.PushClip(new RectangleGeometry(rect, 10, 10));
        dc.DrawRectangle(Paint.Back, null, rect);

        // Frame the sensor, its useful range, and every target.
        float minX = -2.6f, maxX = 2.6f, minZ = -0.7f, maxZ = 4.8f;
        if (Targets != null)
        {
            foreach (var t in Targets)
            {
                if (!t.Placed) continue;
                minX = MathF.Min(minX, t.Position.X - 0.5f); maxX = MathF.Max(maxX, t.Position.X + 0.5f);
                minZ = MathF.Min(minZ, t.Position.Z - 0.5f); maxZ = MathF.Max(maxZ, t.Position.Z + 0.5f);
            }
        }
        double scale = Math.Min(w / (maxX - minX), h / (maxZ - minZ));
        double ox = w / 2 - (minX + maxX) / 2 * scale, oz = h / 2 - (minZ + maxZ) / 2 * scale;
        Point M(float x, float z) => new(ox + x * scale, oz + z * scale);

        for (int x = (int)MathF.Floor(minX) - 2; x <= maxX + 2; x++) dc.DrawLine(x == 0 ? Paint.GridStrong : Paint.Grid, M(x, minZ - 5), M(x, maxZ + 5));
        for (int z = (int)MathF.Floor(minZ) - 2; z <= maxZ + 2; z++) dc.DrawLine(z == 0 ? Paint.GridStrong : Paint.Grid, M(minX - 5, z), M(maxX + 5, z));

        // Sensor and its field of view (70 degrees, useful from 0.5 m to 4.5 m).
        var wedge = new StreamGeometry();
        using (var g = wedge.Open())
        {
            float tan = MathF.Tan(35f * MathF.PI / 180f);
            g.BeginFigure(M(-0.5f * tan, 0.5f), true, true);
            g.LineTo(M(-4.5f * tan, 4.5f), true, false);
            g.LineTo(M(4.5f * tan, 4.5f), true, false);
            g.LineTo(M(0.5f * tan, 0.5f), true, false);
        }
        wedge.Freeze();
        dc.DrawGeometry(Fov, FovPen, wedge);
        var sensor = M(0, 0);
        dc.DrawRoundedRectangle(Paint.Accent, null, new Rect(sensor.X - 14, sensor.Y - 4, 28, 8), 3, 3);
        var sl = Paint.Label("Kinect", 10.5, Paint.Muted, this);
        dc.DrawText(sl, new Point(sensor.X - sl.Width / 2, sensor.Y - 19));

        var state = State;
        string? lockedId = state?.Pointing?.LockedId;

        if (Targets != null)
        {
            foreach (var t in Targets)
            {
                if (t.Def.Id == SelectedId)
                {
                    foreach (var s in t.Def.Samples)
                    {
                        var ray = s.ToRay(RayModel);
                        var far = ray.Origin + ray.Dir * (t.Placed ? (t.Position - ray.Origin).Length() + 0.4f : 3f);
                        dc.DrawLine(SamplePen, M(ray.Origin.X, ray.Origin.Z), M(far.X, far.Z));
                        dc.DrawEllipse(Paint.Warn, null, M(ray.Origin.X, ray.Origin.Z), 3, 3);
                    }
                }
                if (!t.Placed) continue;
                bool locked = t.Def.Id == lockedId, selected = t.Def.Id == SelectedId;
                var p = M(t.Position.X, t.Position.Z);
                var brush = locked ? Paint.Good : Paint.Warn;
                if (selected) dc.DrawEllipse(null, Paint.FrozenPen(brush, 1.5), p, 12, 12);
                dc.DrawEllipse(brush, null, p, locked ? 7 : 5.5, locked ? 7 : 5.5);
                var label = Paint.Label(t.Def.Name, 11.5, brush, this, locked || selected);
                dc.DrawText(label, new Point(Math.Clamp(p.X - label.Width / 2, 4, Math.Max(4, w - label.Width - 4)), p.Y + 9));
            }
        }

        if (state != null)
        {
            foreach (var o in state.Others)
            {
                var m = o[JointId.SpineMid];
                dc.DrawEllipse(Paint.Other, null, M(m.X, m.Z), 7, 7);
            }
            if (state.Body != null)
            {
                var body = state.Body;
                var mid = body[JointId.SpineMid];
                var c = M(mid.X, mid.Z);
                var ps = state.Pointing;
                if (ps != null)
                {
                    foreach (var hand in new[] { Hand.Right, Hand.Left })
                    {
                        if (!(hand == Hand.Right ? ps.RightValid : ps.LeftValid)) continue;
                        var ray = hand == Hand.Right ? ps.RightRay : ps.LeftRay;
                        var flat = new Vector3(ray.Dir.X, 0, ray.Dir.Z);
                        if (flat.Length() < 0.2f) continue; // pointing mostly up or down: nothing to show from above
                        bool isLock = ps.LockedId != null && ps.Hand == hand;
                        var hp = body[BodyFrame.Arm(hand).Hand];
                        var locked = isLock ? Targets?.FirstOrDefault(t => t.Def.Id == ps.LockedId) : null;
                        var end = locked != null ? locked.Position : hp + Vector3.Normalize(flat) * 2.2f;
                        dc.DrawLine(isLock ? LockPen : RayPen, M(hp.X, hp.Z), M(end.X, end.Z));
                    }
                }
                var facing = state.Facing;
                dc.DrawLine(BodyPen, c, new Point(c.X + facing.X * 18, c.Y + facing.Z * 18));
                dc.DrawEllipse(Paint.Solid(0x16, 0x1A, 0x21), BodyPen, c, 9, 9);
                foreach (var j in new[] { JointId.HandRight, JointId.HandLeft })
                    dc.DrawEllipse(Paint.Bone, null, M(body[j].X, body[j].Z), 3, 3);
            }
        }
        dc.Pop();
    }
}

/// <summary>A horizontal level bar with an optional threshold mark.</summary>
public sealed class MeterBar : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(MeterBar),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MarkProperty = DependencyProperty.Register(nameof(Mark), typeof(double), typeof(MeterBar),
        new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty HotProperty = DependencyProperty.Register(nameof(Hot), typeof(bool), typeof(MeterBar),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    /// <summary>Fill level, 0 to 1.</summary>
    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    /// <summary>Where to draw the threshold tick, 0 to 1; negative for none.</summary>
    public double Mark { get => (double)GetValue(MarkProperty); set => SetValue(MarkProperty, value); }
    /// <summary>Drawn green instead of blue (the level is past the threshold).</summary>
    public bool Hot { get => (bool)GetValue(HotProperty); set => SetValue(HotProperty, value); }

    protected override Size MeasureOverride(Size availableSize) =>
        new(double.IsInfinity(availableSize.Width) ? 120 : availableSize.Width, 10);

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, bar = 6, y = (h - bar) / 2;
        if (w < 4) return;
        dc.DrawRoundedRectangle(Paint.Track, null, new Rect(0, y, w, bar), 3, 3);
        double v = Math.Clamp(double.IsNaN(Value) ? 0 : Value, 0, 1);
        if (v > 0.005) dc.DrawRoundedRectangle(Hot ? Paint.Good : Paint.Accent, null, new Rect(0, y, w * v, bar), 3, 3);
        if (Mark >= 0) dc.DrawRectangle(Paint.Text, null, new Rect(Math.Clamp(w * Mark, 0, w - 2), y - 2, 2, bar + 4));
    }
}
