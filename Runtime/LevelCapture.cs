using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Igtap.Tas.Core.Search;
using UnityEngine;

namespace Igtap.Tas.Runtime
{
    internal static class LevelCapture
    {
        private static readonly FieldInfo IsFinish = typeof(endGate).GetField("isEndOfCourse",
            BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public static LevelPair[] Read(Dictionary<int, courseScript> courses)
        {
            courses.Clear();
            var origin = UnityEngine.Object.FindFirstObjectByType<FloatingOrigin>();
            Vector2 shift = origin == null ? Vector2.zero : (Vector2)origin.currentOrigin;
            var result = new List<LevelPair>();
            foreach (var course in UnityEngine.Object.FindObjectsByType<courseScript>(FindObjectsSortMode.None))
            {
                // Reset gates have the same script as a finish. Only real exits save a run.
                var starts = course.GetComponentsInChildren<startGate>()
                    .Where(g => g.transform.parent != null && g.transform.parent.GetComponentInParent<courseScript>() == course);
                var ends = course.GetComponentsInChildren<endGate>()
                    .Where(g => IsFinish?.GetValue(g) is true && g.GetComponentInParent<courseScript>() == course);
                SearchCheckpoint Gate(IEnumerable<Behaviour> gates, bool finish)
                {
                    var triggers = gates.Where(g => g.isActiveAndEnabled)
                        .SelectMany(g => g.GetComponents<Collider2D>()).Where(c => c.enabled && c.isTrigger).ToArray();
                    if (triggers.Length != 1) return null;
                    var b = triggers[0].bounds;
                    if (b.extents.x <= 0 || b.extents.y <= 0) return null;
                    return LevelPair.Point(course.courseNumber, finish, b.center.x-shift.x, b.center.y-shift.y,
                        b.extents.x, b.extents.y);
                }
                var start = Gate(starts, false);
                var end = Gate(ends, true);
                if (start == null || end == null) continue;
                int id = course.GetInstanceID();
                courses[id] = course;
                result.Add(new LevelPair { ComponentId = id, Start = start, Finish = end });
            }
            return result.OrderBy(p => p.Start.Gate.Course).ThenBy(p => p.Start.X).ThenBy(p => p.Start.Y).ToArray();
        }
    }
}
