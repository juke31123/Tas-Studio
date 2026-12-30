using System;
using Box2D;
using UnityEngine;

namespace IGTAP.EngineSim
{
    public sealed partial class PhysicsWorld
    {
        private BoxCast _boxCast;

        // A box can reach another box or terrain partway through this PU.
        // Query the sweep rather than relying on last step's contacts. Share
        // the same clearance check with player separation after a collision.
        private float ClearAxis(ColliderState moving, ColliderState ignore, float travel, bool horizontal)
        {
            if (MathF.Abs(travel) <= .001f) return travel;
            var query = _boxCast ??= new BoxCast();
            query.Start(moving, ignore, horizontal, travel);
            _b2.QueryAABB(query, query.Area);
            return query.Travel;
        }

        private sealed class BoxCast : b2QueryCallback
        {
            private readonly b2Vec2[] _buffer = new b2Vec2[2];
            private ColliderState _moving, _ignore;
            private Rect2 _from;
            private bool _horizontal;
            public float Travel;
            public b2AABB Area;

            public void Start(ColliderState moving, ColliderState ignore, bool horizontal, float travel)
            {
                _moving = moving;
                _ignore = ignore;
                _from = new Rect2(moving);
                _horizontal = horizontal;
                Travel = travel;
                float dx = horizontal ? travel : 0, dy = horizontal ? 0 : travel;
                Area = new b2AABB
                {
                    lowerBound = new b2Vec2(_from.L + MathF.Min(dx, 0), _from.B + MathF.Min(dy, 0)),
                    upperBound = new b2Vec2(_from.R + MathF.Max(dx, 0), _from.T + MathF.Max(dy, 0))
                };
            }

            public override bool ReportFixture(b2Fixture fixture)
            {
                var other = (ColliderState)fixture.UserData;
                if (fixture.IsSensor() || other.Body == _moving.Body || other == _ignore ||
                    (other.Body == _ignore.Body && (_ignore.Box == null || _ignore.Box.Faces.Length == 1)) ||
                    ((_moving.ContactMask | _moving.Collider.m_IncludeLayers.value) &
                     ~_moving.Collider.m_ExcludeLayers.value & (1 << other.Layer)) == 0) return true;
                var shape = fixture.GetShape();
                var transform = fixture.GetBody().GetTransform();
                for (int child = 0; child < shape.GetChildCount(); child++)
                {
                    shape.ComputeAABB(out var bounds, transform, child);
                    if (bounds.upperBound.x < Area.lowerBound.x || bounds.lowerBound.x > Area.upperBound.x ||
                        bounds.upperBound.y < Area.lowerBound.y || bounds.lowerBound.y > Area.upperBound.y) continue;
                    var proxy = new b2DistanceProxy();
                    proxy.Set(shape, child, _buffer);
                    // The solver's contact skin is outside the actual box.
                    float radius = MathF.Max(0, proxy._radius - b2Settings.polygonRadius);
                    if (!Clip(proxy, transform, radius)) continue;
                    if (MathF.Abs(Travel) < .001f) return false;
                }
                return true;
            }

            // Continuous separating-axis test. The moving rectangle is fixed
            // against rotation, the target can be any convex terrain piece.
            private bool Clip(b2DistanceProxy proxy, b2Transform transform, float radius)
            {
                float start = float.NegativeInfinity, end = float.PositiveInfinity;
                float centerX = (_from.L + _from.R) * .5f, centerY = (_from.B + _from.T) * .5f;
                float halfX = (_from.R - _from.L) * .5f, halfY = (_from.T - _from.B) * .5f;
                float nearest = float.NegativeInfinity, approach = 0;
                for (int i = -2; i < proxy._count; i++)
                {
                    float x, y;
                    if (i < 0) { x = i == -2 ? 1 : 0; y = 1 - x; }
                    else
                    {
                        if (proxy._count == 1) break;
                        var a = Box2D.Math.Mul(transform, proxy._vertices[i]);
                        var b = Box2D.Math.Mul(transform, proxy._vertices[(i + 1) % proxy._count]);
                        var axis = b2Vec2.Normalize(new b2Vec2(b.y - a.y, a.x - b.x));
                        x = axis.x; y = axis.y;
                        if (MathF.Abs(x) < .00001f || MathF.Abs(y) < .00001f) continue;
                    }
                    float lo = float.PositiveInfinity, hi = float.NegativeInfinity;
                    for (int k = 0; k < proxy._count; k++)
                    {
                        var v = Box2D.Math.Mul(transform, proxy._vertices[k]);
                        float distance = (v.x - centerX) * x + (v.y - centerY) * y;
                        lo = MathF.Min(lo, distance); hi = MathF.Max(hi, distance);
                    }
                    float span = halfX * MathF.Abs(x) + halfY * MathF.Abs(y) + radius;
                    lo -= span; hi += span;
                    float speed = (_horizontal ? x : y) * Travel;
                    float gap = MathF.Max(lo, -hi);
                    if (gap > nearest)
                    {
                        nearest = gap;
                        approach = lo > -hi ? speed : -speed;
                    }
                    if (MathF.Abs(speed) < .00001f)
                    {
                        if (lo >= 0 || hi <= 0) return false;
                        continue;
                    }
                    start = MathF.Max(start, (speed > 0 ? lo : hi) / speed);
                    end = MathF.Min(end, (speed > 0 ? hi : lo) / speed);
                    if (start >= 1 || start >= end || end <= 0) return false;
                }
                if (start <= 0 && approach <= .001f) return false;
                Travel *= MathF.Max(0, start);
                return true;
            }
        }
    }
}
