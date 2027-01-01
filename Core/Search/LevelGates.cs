using System;
using System.Collections.Generic;

namespace Igtap.Tas.Core.Search
{
    // This signal refers only to the course bound to the current search.
    public enum CourseSignal { Inactive, Tracking, Finished }

    public sealed class LevelGate
    {
        public int Course;
        public bool Finish;
        public float HalfWidth, HalfHeight;

        public LevelGate Copy() => (LevelGate)MemberwiseClone();
        public void Validate()
        {
            if (!Movie.Finite(HalfWidth) || !Movie.Finite(HalfHeight) || HalfWidth <= 0 || HalfHeight <= 0)
                throw new ArgumentException("Invalid level trigger bounds.");
        }
    }

    // Only the two checkpoints go into a layout. The component ID belongs to one captured world.
    public sealed class LevelPair
    {
        public int ComponentId;
        public SearchCheckpoint Start, Finish;

        public static SearchCheckpoint Point(int course, bool finish, float x, float y, float halfWidth, float halfHeight) =>
            new SearchCheckpoint { X = x, Y = y, Radius = Math.Max(1, Math.Min(1000, Math.Min(halfWidth, halfHeight))),
                Gate = new LevelGate { Course = course, Finish = finish, HalfWidth = halfWidth, HalfHeight = halfHeight } };

        public static bool Linked(SearchCheckpoint[] points) => points?.Length > 0 && points[0]?.Gate != null;
        public static int InsertIndex(IList<SearchCheckpoint> points) =>
            points.Count > 0 && points[points.Count - 1].Gate?.Finish == true ? points.Count - 1 : points.Count;

        public static List<SearchCheckpoint> Select(SearchCheckpoint[] points, LevelPair pair)
        {
            var route = new List<SearchCheckpoint>();
            if (pair != null) route.Add(pair.Start.Copy());
            foreach (var point in points) if (point.Gate == null) route.Add(point.Copy());
            if (pair != null) route.Add(pair.Finish.Copy());
            return route;
        }

        public static void ValidateRoute(SearchCheckpoint[] points)
        {
            if (!Array.Exists(points, p => p.Gate != null)) return;
            int last = points.Length - 1;
            if (last < 1 || points[0].Gate?.Finish != false || points[last].Gate?.Finish != true ||
                points[0].Gate.Course != points[last].Gate.Course)
                throw new ArgumentException("Select a matching level start and finish on the checkpoint map.");
            for (int i = 1; i < last; i++)
                if (points[i].Gate != null) throw new ArgumentException("Level triggers must be the first and last checkpoints.");
        }

        public static LevelPair Resolve(SearchCheckpoint[] points, LevelPair[] pairs)
        {
            ValidateRoute(points);
            if (!Linked(points)) return null;
            bool Same(SearchCheckpoint a, SearchCheckpoint b) =>
                a.Gate.Course == b.Gate.Course && Math.Abs(a.X-b.X) < .1f && Math.Abs(a.Y-b.Y) < .1f &&
                Math.Abs(a.Gate.HalfWidth-b.Gate.HalfWidth) < .1f && Math.Abs(a.Gate.HalfHeight-b.Gate.HalfHeight) < .1f;
            foreach (var pair in pairs)
                if (Same(points[0], pair.Start) && Same(points[points.Length-1], pair.Finish)) return pair;
            throw new InvalidOperationException("The selected level triggers are unavailable or changed. Refresh the map and select the start again.");
        }
    }
}
