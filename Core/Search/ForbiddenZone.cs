using System;

namespace Igtap.Tas.Core.Search
{
    public struct ForbiddenZone
    {
        public float MinX, MinY, MaxX, MaxY;

        public static ForbiddenZone Between(MotionVector a, MotionVector b) => new ForbiddenZone
        {
            MinX = Math.Min(a.X, b.X), MaxX = Math.Max(a.X, b.X),
            MinY = Math.Min(a.Y, b.Y), MaxY = Math.Max(a.Y, b.Y)
        };

        internal void Validate()
        {
            if (!Movie.Finite(MinX) || !Movie.Finite(MinY) || !Movie.Finite(MaxX) || !Movie.Finite(MaxY) ||
                MinX >= MaxX || MinY >= MaxY)
                throw new ArgumentException("Forbidden zones must have finite coordinates and a positive width and height.");
        }

        public bool Contains(MotionVector point) =>
            point.X >= MinX && point.X <= MaxX && point.Y >= MinY && point.Y <= MaxY;

        internal bool Intersects(MotionVector from, MotionVector to)
        {
            if (Math.Max(from.X, to.X) < MinX || Math.Min(from.X, to.X) > MaxX ||
                Math.Max(from.Y, to.Y) < MinY || Math.Min(from.Y, to.Y) > MaxY) return false;
            double enter = 0, exit = 1;
            return ClipAxis(from.X, to.X, MinX, MaxX, ref enter, ref exit) &&
                ClipAxis(from.Y, to.Y, MinY, MaxY, ref enter, ref exit);
        }

        private static bool ClipAxis(double from, double to, double min, double max, ref double enter, ref double exit)
        {
            if (from == to) return from >= min && from <= max;
            double first = (min - from) / (to - from), last = (max - from) / (to - from);
            enter = Math.Max(enter, Math.Min(first, last));
            exit = Math.Min(exit, Math.Max(first, last));
            return enter <= exit;
        }

        internal static string BlockedBy(ForbiddenZone[] zones, MotionVector from, MotionVector to)
        {
            for (int i = 0; i < zones.Length; i++)
                if (zones[i].Intersects(from, to)) return "Entered forbidden zone " + (i + 1) + ".";
            return null;
        }
    }
}
