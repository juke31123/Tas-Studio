using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using UnityEngine;

namespace IGTAP.EngineSim
{
    // One live body per map object, including tiled shapes with several faces.
    // Box2D owns pose, velocity, sleep and contact impulses in the world snapshot.
    public sealed partial class PhysicsWorld
    {
        private sealed class StudioBox
        {
            public Rigidbody2D Body;
            public ColliderState[] Faces;
            public float Damping, Speed, Launch, Strength, Bounce, InheritScale;
            public bool Walk, Slide, Dash, Transfer, Impact, Inherit, Refills;
            public bool Restart, Launched, HitPlayer, JustReset;
            public Vector2 Before, Spawn;
        }

        private StudioBox[] _boxes = Array.Empty<StudioBox>();
        public Rigidbody2D[] StudioBoxBodies { get; private set; } = Array.Empty<Rigidbody2D>();
        private ColliderState _boxPlayer;
        private Vector2 _boxGravity;
        private bool _jumpTransferred;
        private bool _restartBoxes, _wasDead;
        private HashSet<int> _resetTriggers;
        private static readonly FieldInfo PlayerDead = MovementField("isDead");
        private static readonly FieldInfo DashDirection = MovementField("dashDirection");
        private static FieldInfo MovementField(string name) =>
            typeof(Movement).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);

        public void ConfigureStudioBoxes(JsonElement world)
        {
            if (!world.TryGetProperty("rechargePhysicsBoxes", out var boxes) || boxes.GetArrayLength() == 0) return;
            var playerCollider = (Collider2D)MovementField("normalCollider").GetValue(_sim.Player);
            _boxPlayer = _colliders[playerCollider];
            _boxGravity = World.Vec2(_world.Physics2DSettings["gravity"]);
            _boxes = new StudioBox[boxes.GetArrayLength()];
            StudioBoxBodies = new Rigidbody2D[_boxes.Length];
            if (world.TryGetProperty("rechargeBoxResetTriggers", out var triggers))
            {
                _resetTriggers = new HashSet<int>();
                foreach (var trigger in triggers.EnumerateArray()) _resetTriggers.Add(trigger.GetInt32());
            }
            int i = 0;
            foreach (var item in boxes.EnumerateArray())
            {
                bool Flag(string key) => item.GetProperty(key).GetBoolean();
                float Number(string key) => item.GetProperty(key).GetSingle();
                if (Flag("carried")) throw new NotSupportedException("A zipper is already carrying a physics box.");
                var rb = (Rigidbody2D)_world.Objects[item.GetProperty("body").GetInt32()];
                var body = _bodies[rb].Body;
                var ids = item.GetProperty("colliders");
                var box = new StudioBox
                {
                    Body = rb, Faces = new ColliderState[ids.GetArrayLength()],
                    Refills = item.TryGetProperty("refresh", out var refresh) ? refresh.GetBoolean() : rb.CompareTag("Ground"),
                    Damping = Number("damping"), Walk = Flag("walk"), Slide = Flag("slide"), Speed = Number("speed"),
                    Dash = Flag("dash"), Launch = Number("launch"), Launched = Flag("launched"),
                    Transfer = Flag("transfer"), Impact = Flag("impact"), Strength = Number("strength"),
                    HitPlayer = Flag("hitPlayer"), Bounce = Number("bounce"), Inherit = Flag("inherit"),
                    InheritScale = Number("inheritScale")
                };
                // Older snapshots only stored material and mass on the Unity
                // components. A second explicit witness catches bad imports.
                if (item.TryGetProperty("mass", out var mass) && (mass.GetSingle() != rb.mass ||
                    Number("gravityScale") != rb.gravityScale || box.Refills != rb.CompareTag("Ground")))
                    throw new InvalidOperationException("Physics box mass, gravity or surface differs from the native capture.");
                if (item.TryGetProperty("restart", out var restart) && restart.GetBoolean())
                {
                    _restartBoxes = box.Restart = true;
                    box.Spawn = new Vector2(Number("spawnX"), Number("spawnY"));
                }
                int j = 0;
                foreach (var id in ids.EnumerateArray())
                {
                    var face = _colliders[(Collider2D)_world.Objects[id.GetInt32()]];
                    if (face.Body?.Rigidbody != rb || face.Collider is not BoxCollider2D || face.Box != null)
                        throw new InvalidOperationException("Invalid physics box collider in map export.");
                    face.Box = box;
                    face.Listens = true;
                    if (MathF.Abs(face.Data.Bounciness - box.Bounce) > .00001f)
                        throw new InvalidOperationException("Physics box material differs from its captured bounciness.");
                    box.Faces[j++] = face;
                }
                body.m_linearDamping = box.Damping;
                body.m_mass = rb.mass;
                body.m_invMass = 1f / rb.mass;
                if (Flag("ignorePlayerForce")) body.StudioIgnoredForceSource = _player.Body;
                body.SetAwake(!Flag("sleeping"));
                StudioBoxBodies[i] = rb;
                _boxes[i++] = box;
            }
            StudioFrameControls.PlainBox = c => c != null && _colliders.TryGetValue(c, out var face) && face.Box?.Refills == false;
            StudioFrameControls.BoxJump = InheritBoxVelocity;
            _wasDead = (bool)PlayerDead.GetValue(_sim.Player);
        }

        private static bool BoxFilter(ColliderState a, ColliderState b)
        {
            int left = 1 << a.Layer, right = 1 << b.Layer;
            if ((a.Collider.m_ExcludeLayers.value & right) != 0 || (b.Collider.m_ExcludeLayers.value & left) != 0) return false;
            return (a.Collider.m_IncludeLayers.value & right) != 0 || (b.Collider.m_IncludeLayers.value & left) != 0 ||
                ((a.ContactMask & right) != 0 && (b.ContactMask & left) != 0);
        }

        internal byte[] CaptureBoxContacts()
        {
            if (_boxes.Length == 0) return null;
            var state = new byte[_boxes.Length + 1];
            for (int i = 0; i < _boxes.Length; i++)
                state[i] = (byte)((_boxes[i].Launched ? 1 : 0) | (_boxes[i].HitPlayer ? 2 : 0));
            state[_boxes.Length] = (byte)(_wasDead ? 1 : 0);
            return state;
        }

        internal void RestoreBoxContacts(byte[] state)
        {
            if (_boxes.Length == 0) return;
            _wasDead = state[_boxes.Length] != 0;
            for (int i = 0; i < _boxes.Length; i++)
            {
                _boxes[i].Launched = (state[i] & 1) != 0;
                _boxes[i].HitPlayer = (state[i] & 2) != 0;
                _boxes[i].JustReset = false;
            }
        }

        internal void CheckBoxDeath()
        {
            if (!_restartBoxes) return;
            bool dead = (bool)PlayerDead.GetValue(_sim.Player);
            if (dead && !_wasDead) RestartBoxes();
            _wasDead = dead;
        }

        private void RestartBoxes()
        {
            if (!_restartBoxes) return;
            var origin = _sim.WorldOriginInScene;
            foreach (var box in _boxes)
            {
                if (!box.Restart) continue;
                var at = box.Spawn + new Vector2(origin.x, origin.y);
                var body = box.Body;
                body.transform.position = new Vector3(at.x, at.y, body.transform.position.z);
                body.position = at;
                body.linearVelocity = Vector2.zero;
                box.Faces[0].Body.Body.SetAwake(true);
                box.Launched = box.HitPlayer = false;
                box.Before = Vector2.zero;
                box.JustReset = true;
            }
        }

        // All supported faces are rotation locked. Use physical poses even when
        // rendering interpolated frames between two physics updates.
        private readonly struct Rect2
        {
            public readonly float L, B, R, T;
            public Rect2(ColliderState face)
            {
                var c = (BoxCollider2D)face.Collider;
                var p = face.Body.Body.GetPosition();
                var s = face.BuiltScale;
                float x = p.x + c.m_Offset.x * s.x, y = p.y + c.m_Offset.y * s.y;
                float w = .5f * c.m_Size.x * MathF.Abs(s.x), h = .5f * c.m_Size.y * MathF.Abs(s.y);
                L = x - w; R = x + w; B = y - h; T = y + h;
            }
            public Vector2 Correction(Rect2 box)
            {
                if (R <= box.L || L >= box.R || T <= box.B || B >= box.T) return default;
                float x = R - box.L < box.R - L ? box.L - R : box.R - L;
                float y = T - box.B < box.T - B ? box.B - T : box.T - B;
                return MathF.Abs(x) <= MathF.Abs(y) ? new Vector2(x, 0) : new Vector2(0, y);
            }
            public bool Near(Rect2 box, float margin) =>
                L <= box.R + margin && R >= box.L - margin && T >= box.B - margin && B <= box.T + margin;
        }

        private static bool Interval(float min, float max, float d, Vector2 axis, ref float enter, ref float leave, ref Vector2 n)
        {
            if (MathF.Abs(d) <= .001f) return min < 0 && max > 0;
            float a = min / d, b = max / d;
            if (a > b) (a, b) = (b, a);
            if (a > enter || (a == enter && n == Vector2.zero))
            {
                enter = a;
                n = d > 0 ? -axis : axis;
            }
            leave = MathF.Min(leave, b);
            return enter < leave;
        }

        private static Vector2 Sweep(Rect2 p, Rect2 box, Vector2 motion, Vector2 boxMotion)
        {
            var d = motion - boxMotion;
            var n = p.Correction(box).normalized;
            float enter = 0, leave = 1;
            if (n == Vector2.zero &&
                (!Interval(box.L - p.R, box.R - p.L, d.x, Vector2.right, ref enter, ref leave, ref n) ||
                 !Interval(box.B - p.T, box.T - p.B, d.y, Vector2.up, ref enter, ref leave, ref n))) return motion;
            float speed = Vector2.Dot(d, n);
            return speed < -.001f ? motion - n * (speed * (1f - enter)) : motion;
        }

        internal Vector3? PlayerRenderBeforeSeparation { get; private set; }
        internal void StartBoxStep()
        {
            _jumpTransferred = false;
            PlayerRenderBeforeSeparation = null;
        }

        // Only the archive uses this coarse label. Restoring a branch always
        // restores its exact physics state, including all distant boxes.
        public int StudioBoxKey()
        {
            int key = 0;
            foreach (var box in _boxes)
            {
                var body = box.Faces[0].Body.Body;
                var p = body.GetPosition();
                var v = body.GetLinearVelocity();
                unchecked
                {
                    key = key * 31 + (int)MathF.Floor(p.x / 6);
                    key = key * 31 + (int)MathF.Floor(p.y / 6);
                    key = key * 31 + (int)MathF.Round(v.x / 50);
                    key = key * 31 + (int)MathF.Round(v.y / 50);
                    key = key * 31 + (box.Launched ? 1 : 0) + (box.HitPlayer ? 2 : 0);
                }
            }
            return key;
        }

        public int NearbyBox(float goalX, out (float Direction, float Gap, float Height, float PushSpeed, float LaunchSpeed) data)
        {
            data = default;
            if (_boxes.Length == 0) return -1;
            var p = new Rect2(_boxPlayer);
            float best = float.MaxValue;
            int selected = -1;
            for (int i = 0; i < _boxes.Length; i++)
            {
                var box = _boxes[i];
                for (int j = 0; j < box.Faces.Length; j++)
                {
                    var face = new Rect2(box.Faces[j]);
                    float height = face.T - p.B;
                    if (height < 4 || height > 245 || p.L - face.R > 240 || face.L - p.R > 240) continue;
                    float x = .5f * (face.L + face.R);
                    float delta = x - .5f * (p.L + p.R);
                    float cost = MathF.Abs(delta) + .4f * MathF.Abs(x - goalX);
                    if (cost >= best) continue;
                    best = cost;
                    selected = i + j * _boxes.Length;
                    float gap = MathF.Max(0, MathF.Max(p.L - face.R, face.L - p.R));
                    data = (delta < 0 ? -1 : 1, gap, height, box.Walk ? box.Speed : 0,
                        box.Dash && !box.Launched ? box.Launch * 1650f : 0);
                }
            }
            return selected;
        }

        public float BoxLandingX(int index)
        {
            var face = _boxes[index % _boxes.Length].Faces[index / _boxes.Length];
            var b = new Rect2(face);
            return (b.L + b.R) * .5f + face.Body.Body.GetLinearVelocity().x * .08f;
        }

        internal void BeforeBoxPhysics(float dt)
        {
            if (_boxes.Length == 0) return;
            bool active = _player.Rigidbody.simulated && _boxPlayer.Collider.enabled && !(bool)PlayerDead.GetValue(_sim.Player);
            var p = new Rect2(_boxPlayer);
            var original = _player.Rigidbody.linearVelocity * dt;
            var travel = original;
            foreach (var box in _boxes)
            {
                box.JustReset = false;
                if (!_sim.Player.dashActive) box.Launched = false;
                var rb = box.Body;
                box.Before = rb.linearVelocity;
                if (!active) { box.HitPlayer = false; continue; }
                var delta = (box.Before + _boxGravity * (rb.gravityScale * dt)) * dt / (1 + box.Damping * dt);
                bool touching = false;
                float reach = MathF.Abs(delta.x) + MathF.Abs(delta.y) + MathF.Abs(travel.x) + MathF.Abs(travel.y) + 1;
                bool checkedSupport = false;
                foreach (var face in box.Faces)
                {
                    var bounds = new Rect2(face);
                    if (!p.Near(bounds, reach)) continue;
                    if (box.HitPlayer && p.Near(bounds, .25f))
                    {
                        var distance = Distance(_boxPlayer.Collider, face.Collider);
                        touching |= distance.isValid && distance.distance <= .2f;
                    }
                    if (!checkedSupport)
                    {
                        if (Sweep(p, bounds, travel, Vector2.zero) == travel && Sweep(p, bounds, travel, delta) == travel)
                            continue;
                        // Any occupied tile can stop the whole rigid body,
                        // including a face on the far side of the player.
                        foreach (var part in box.Faces)
                        {
                            delta.x = ClearAxis(part, _boxPlayer, delta.x, true);
                            delta.y = ClearAxis(part, _boxPlayer, delta.y, false);
                        }
                        checkedSupport = true;
                    }
                }
                if (checkedSupport)
                    foreach (var face in box.Faces) travel = Sweep(p, new Rect2(face), travel, delta);
                box.HitPlayer &= touching;
            }
            if ((travel - original).sqrMagnitude > .000001f) _player.Rigidbody.linearVelocity = travel / dt;
        }

        // A fast collision can start and separate during a single continuous
        // step. It has an enter impulse but no final manifold. A pair that
        // was already touching only exits, without a new transfer callback.
        private static void TransientBoxImpact(ColliderState a, ColliderState b)
        {
            if (a.Box.Transfer && b.Box.Transfer) return;
            var x = new Rect2(a);
            var y = new Rect2(b);
            float horizontal = MathF.Max(x.L - y.R, y.L - x.R);
            float vertical = MathF.Max(x.B - y.T, y.B - x.T);
            var normal = horizontal >= vertical ?
                (x.L > y.L ? Vector2.right : -Vector2.right) :
                (x.B > y.B ? Vector2.up : -Vector2.up);
            LimitBoxTransfer(a.Box, normal);
            LimitBoxTransfer(b.Box, -normal);
        }

        private static void LimitBoxTransfer(StudioBox box, Vector2 axis)
        {
            // Recharge applies this on collision enter/stay. The contact stays
            // solid, but the other body cannot contribute extra normal speed.
            var velocity = box.Body.linearVelocity;
            float before = Vector2.Dot(box.Before, axis);
            float limit = MathF.Max(before, -before * box.Bounce);
            float excess = Vector2.Dot(velocity, axis) - limit;
            if (excess > 0) box.Body.linearVelocity = velocity - axis * excess;
        }

        private static Vector2 GiveMomentum(Movement player, Vector2 v)
        {
            if (v.sqrMagnitude > 5000f * 5000f) v = v.normalized * 5000f;
            player.momentum += v;
            if (v.y > 0) player.onGround = false;
            return v;
        }

        private bool InheritBoxVelocity()
        {
            var player = _sim.Player;
            if (player.currentlyTouchedMovingPlatform != null || (bool)PlayerDead.GetValue(player)) return false;
            var p = new Rect2(_boxPlayer);
            foreach (var box in _boxes)
            {
                if (!box.Inherit) continue;
                foreach (var face in box.Faces)
                {
                    var b = new Rect2(face);
                    bool top = MathF.Min(p.R, b.R) - MathF.Max(p.L, b.L) > .1f && MathF.Abs(p.B - b.T) <= 1.5f;
                    bool wall = player.OnWall && MathF.Min(p.T, b.T) - MathF.Max(p.B, b.B) > .1f &&
                        MathF.Min(MathF.Abs(p.L - b.R), MathF.Abs(p.R - b.L)) <= 1.5f;
                    if (!top && !wall) continue;
                    if (!_jumpTransferred) GiveMomentum(player, box.Body.linearVelocity * box.InheritScale);
                    _jumpTransferred = true;
                    return true;
                }
            }
            return false;
        }

        private void BoxContact(ColliderState face, ColliderState other, Collision2D contact, bool enter)
        {
            var box = face.Box;
            if (box.JustReset || other.Box?.JustReset == true) return;
            var rb = box.Body;
            if (other.Box != null && (!box.Transfer || !other.Box.Transfer))
                foreach (var point in contact.Contacts) LimitBoxTransfer(box, point.normal);
            if (other.Body != _player || other.Collider is not BoxCollider2D) return;
            var player = _sim.Player;
            if ((bool)PlayerDead.GetValue(player)) return;
            var p = new Rect2(other);
            var b = new Rect2(face);
            bool side = false;
            foreach (var point in contact.Contacts)
            {
                var n = -point.normal;
                side |= MathF.Abs(n.x) > MathF.Abs(n.y);
                if (!enter || !box.Impact || box.Strength <= 0 || box.HitPlayer || player.dashActive ||
                    (n.y > .5f && player.onGround)) continue;
                float speed = Vector2.Dot(box.Before, n);
                float closing = speed - Vector2.Dot(player.Velocity + player.momentum + player.movingPlatformVelocity, n);
                if (speed <= 1 || closing <= 1) continue;
                float factor = rb.mass / (rb.mass + 1f) * (1 + box.Bounce) * box.Strength;
                rb.linearVelocity -= GiveMomentum(player, n * (MathF.Min(speed, closing) * factor)) / rb.mass;
                box.HitPlayer = true;
            }
            var correction = p.Correction(b);
            if (correction.sqrMagnitude > .05f * .05f)
            {
                var normal = correction.normalized;
                var body = _player.Rigidbody;
                var move = correction + normal * .02f;
                float distance = move.x != 0 ? move.x : move.y;
                if (MathF.Abs(ClearAxis(other, face, distance, move.x != 0)) + .001f >= MathF.Abs(distance))
                {
                    PlayerRenderBeforeSeparation ??= body.transform.m_Position;
                    body.position += move;
                    float closing = Vector2.Dot(body.linearVelocity - rb.linearVelocity, normal);
                    if (closing < 0) body.linearVelocity -= normal * closing;
                    p = new Rect2(other);
                }
            }
            if (side && box.Refills)
            {
                player.airJumpsLeft = player.maxAirJumps;
                player.wallJumpsLeft = player.maxWallJumps;
                player.airDashesLeft = player.maxAirDashes;
            }
            var toward = new Vector2(b.L + b.R - p.L - p.R, b.B + b.T - p.B - p.T);
            if (player.dashActive)
            {
                if (!box.Dash || box.Launched) return;
                var dash = DashDirection?.GetValue(player) is Vector2 direction && direction.sqrMagnitude >= .01f ?
                    direction.normalized : player.Velocity.normalized;
                foreach (var point in contact.Contacts)
                {
                    var n = Vector2.Dot(point.normal, toward) < 0 ? -point.normal : point.normal;
                    if (Vector2.Dot(n, dash) <= .1f) continue;
                    rb.linearVelocity = (dash * 1650f + Vector2.up * (285f * MathF.Abs(dash.x))) * box.Launch;
                    box.Launched = true;
                    break;
                }
                return;
            }
            bool slide = !player.onGround && (player.OnWall || (player.wallJumpUnlocked && player.Velocity.y <= 200));
            float sign = toward.x < 0 ? -1 : 1;
            if (side && box.Walk && (box.Slide || !slide) && player.MoveAxis.x * sign > .1f && rb.linearVelocity.x * sign < box.Speed)
                rb.linearVelocity = new Vector2(sign * box.Speed, rb.linearVelocity.y);
        }

    }
}
