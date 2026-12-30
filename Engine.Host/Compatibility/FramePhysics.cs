using System;
using UnityEngine;
using System.Linq;
using Box2D;
using System.Text.Json;

namespace IGTAP.EngineSim
{
    public sealed partial class PhysicsWorld
    {
        private bool StudioReverseContacts(b2Contact[] contacts, int count) =>
            ReverseCompositeContacts(_player.Body, contacts, count);

        // A turn into a composite wall can hit the exposed face and one or
        // two internal diagonals. Native captures solve this connected group
        // in reverse island order. Either face can go first and affect lift.
        private static bool ReverseCompositeContacts(b2Body player, b2Contact[] contacts, int count)
        {
            if (count == 2) return SharedWallEdge(player, contacts[0], contacts[1], .99f);
            if (count != 3) return false;
            // A deeper turn can reach a steeper second seam. Require the
            // original near-parallel pair plus another shared edge in sequence.
            return (SharedWallEdge(player, contacts[0], contacts[1], .99f) &&
                    SharedWallEdge(player, contacts[1], contacts[2], .95f)) ||
                   (SharedWallEdge(player, contacts[2], contacts[1], .99f) &&
                    SharedWallEdge(player, contacts[1], contacts[0], .95f));
        }

        private static bool SharedWallEdge(b2Body player, b2Contact first, b2Contact second, float alignment)
        {
            static b2Fixture TerrainFace(b2Contact contact, out b2Fixture incident)
            {
                bool faceA = contact.GetManifold().type == b2ManifoldType.FaceA;
                incident = faceA ? contact.GetFixtureB() : contact.GetFixtureA();
                return faceA ? contact.GetFixtureA() : contact.GetFixtureB();
            }

            var left = TerrainFace(first, out var self);
            if (self.GetBody() != player || left.GetBody().Type() != b2BodyType.Static ||
                left.UserData is not ColliderState state || state.Collider is not CompositeCollider2D) return false;
            var right = TerrainFace(second, out var other);
            if (self != other || left.GetBody() != right.GetBody() || left.UserData != right.UserData ||
                left.GetShape() is not b2PolygonShape a || right.GetShape() is not b2PolygonShape b) return false;

            // Corners have independent constraints. Only consider nearly
            // parallel faces, in the shared local coordinates of the terrain.
            var face = first.GetManifold();
            var otherFace = second.GetManifold();
            if (b2Vec2.Dot(face.localNormal, otherFace.localNormal) < alignment) return false;
            return IsSeam(a, b, face.localPoint) || IsSeam(b, a, otherFace.localPoint);
        }

        private static bool IsSeam(b2PolygonShape a, b2PolygonShape b, b2Vec2 midpoint)
        {
            for (int i = 0; i < a.m_count; i++)
            {
                var start = a.m_vertices[i];
                var end = a.m_vertices[(i + 1) % a.m_count];
                // Box2D stores the reference edge midpoint in localPoint.
                // A shared edge must also exist in reverse in the other piece.
                if (.5f * (start + end) != midpoint) continue;
                for (int j = 0; j < b.m_count; j++)
                    if (b.m_vertices[j] == end && b.m_vertices[(j + 1) % b.m_count] == start) return true;
                return false;
            }
            return false;
        }

        public void StudioImportPlayerTriggerContacts(JsonElement start)
        {
            if(!start.TryGetProperty("playerTriggerContacts",out var contacts))return;
            // ResetPlayer primes geometric overlaps as existing contacts. Only
            // the exported native pairs may start with Stay; new overlaps must
            // first emit Enter, which does not consume spike grace.
            bool PlayerTrigger(Pair pair)=>pair.Trigger && (pair.A.Body==_player || pair.B.Body==_player);
            _touching.RemoveWhere(PlayerTrigger);_pairsBefore.RemoveAll(pair=>PlayerTrigger(pair));
            if(contacts.GetArrayLength()>20000)throw new InvalidOperationException("Too many initial trigger contacts.");
            var nativeIds=_colliderList.ToDictionary(c=>c.Collider.GetInstanceID());
            foreach(var contact in contacts.EnumerateArray())
            {
                if(contact.GetArrayLength()!=2 || !nativeIds.TryGetValue(contact[0].GetInt32(),out var self) || !nativeIds.TryGetValue(contact[1].GetInt32(),out var other) ||
                    self.Body!=_player || other.Body==_player || !(self.Collider.isTrigger || other.Collider.isTrigger))
                    throw new InvalidOperationException("Invalid native player trigger contact.");
                var pair=new Pair(self,other,true).Overlapping();
                if(_touching.Add(pair))_pairsBefore.Add(pair);
            }
        }
        // Native rendered-frame contacts retain their collider-pair identity
        // across a script transform write before the next PU. A temporary
        // broad-phase separation must not turn a continuing stay into enter.
        public bool StudioFrames;
        public float StudioPlayerColliderEdge(int side)
        {
            // Read the applied fixtures without syncing pending transforms.
            float edge = side > 0 ? float.NegativeInfinity : float.PositiveInfinity;
            foreach (var collider in _player.Colliders)
            {
                if (!collider.Collider.isActiveAndEnabled) continue;
                foreach (b2Fixture fixture in collider.Fixtures)
                {
                    if (fixture.IsSensor()) continue;
                    var shape = fixture.GetShape();
                    var pose = fixture.GetBody().GetTransform();
                    for (int child = 0; child < shape.GetChildCount(); child++)
                    {
                        shape.ComputeAABB(out b2AABB bounds, pose, child);
                        edge = side > 0 ? MathF.Max(edge, bounds.upperBound.x) : MathF.Min(edge, bounds.lowerBound.x);
                    }
                }
            }
            return edge;
        }

        // Optional diagnostics only; candidates never depend on this observer.
        public Action<Collider2D, Collider2D, int> StudioContact;
        public Action<MonoBehaviour, int, object, bool> StudioMessage;
        public object StudioLastContact;
        private void StudioQueued(Pair pair)
        {
            if (StudioContact == null) return;
            StudioLastContact=new {Touching=_touching.Contains(pair), Lapsed=_lapsed.Contains(pair),
                AShifted=pair.A.Body?.Shifted, BShifted=pair.B.Body?.Shifted,
                AReshaped=pair.A.Reshaped, BReshaped=pair.B.Reshaped,
                Proxies=ProxiesOverlap(pair.A,pair.B)};
        }
        public object[] StudioGateContacts()
        {
            var result = new System.Collections.Generic.List<object>();
            for (var c = _b2.GetContactList(); c != null; c = c.GetNext())
            {
                var a=(ColliderState)c.GetFixtureA().UserData; var b=(ColliderState)c.GetFixtureB().UserData;
                if (a.Body != _player && b.Body != _player) continue;
                if (a.Collider.GetComponent<startGate>() == null && b.Collider.GetComponent<startGate>() == null) continue;
                result.Add(new {A=a.Collider.GetInstanceID(), B=b.Collider.GetInstanceID(), Enabled=c.IsEnabled(),
                    Touching=c.IsTouching(), Overlap=Overlap(c,c.GetFixtureA(),c.GetFixtureB())});
            }
            return result.ToArray();
        }
        public object[] StudioPlayerContacts()
        {
            var result=new System.Collections.Generic.List<object>(); var manifold=new b2WorldManifold();
            for(var c=_b2.GetContactList(); c!=null; c=c.GetNext())
            {
                var a=(ColliderState)c.GetFixtureA().UserData; var b=(ColliderState)c.GetFixtureB().UserData;
                if(!c.IsTouching() || c.GetFixtureA().IsSensor() || c.GetFixtureB().IsSensor() || a.Body!=_player && b.Body!=_player) continue;
                bool selfA=a.Body==_player; var self=selfA ? a : b; var other=selfA ? b : a;
                c.GetWorldManifold(manifold); var local=c.GetManifold();
                for(int i=0;i<local.pointCount;i++) result.Add(new {Self=self.Collider.GetInstanceID(),Other=other.Collider.GetInstanceID(),OtherName=other.Collider.name,
                    Order=c.m_touchOrder,
                    X=manifold.points[i].x,Y=manifold.points[i].y,NX=(selfA ? -1 : 1)*manifold.normal.x,NY=(selfA ? -1 : 1)*manifold.normal.y,
                    Separation=manifold.separations[i],NormalImpulse=local.points[i].normalImpulse,TangentImpulse=local.points[i].tangentImpulse});
            }
            return result.ToArray();
        }
        public object[] StudioMoverPairs()
        {
            var result=new System.Collections.Generic.List<object>();
            for(var c=_b2.GetContactList();c!=null;c=c.GetNext()) {
                var a=(ColliderState)c.GetFixtureA().UserData;var b=(ColliderState)c.GetFixtureB().UserData;
                if(a.Body!=_player && b.Body!=_player)continue;
                var actor=a.Body==_player ? b : a; var player=a.Body==_player ? a : b;
                if(actor.Body==null || actor.Collider.GetComponent<PlatformMover>()==null)continue;
                result.Add(new {Player=player.Collider.GetInstanceID(),Actor=actor.Collider.GetInstanceID(),Touching=c.IsTouching(),Awake=actor.Body.Body.IsAwake()});
            }
            return result.ToArray();
        }
        public object StudioCollider(Collider2D collider)
        {
            var s = _colliders[collider]; var p = (s.Body?.Body ?? _ground).GetPosition();
            var t=collider.transform.position; var scale=collider.transform.lossyScale;
            var size=(collider as BoxCollider2D)?.size ?? Vector2.zero; var offset=collider.offset;
            return new { Id=collider.GetInstanceID(), collider.name, collider.enabled, Active=collider.gameObject.activeInHierarchy,
                X=p.x, Y=p.y, Transform=new {t.x,t.y,t.z}, Scale=new {scale.x,scale.y,scale.z},
                Size=new {size.x,size.y}, Offset=new {offset.x,offset.y},
                Shapes=s.Fixtures.Select(f => f.GetShape() is b2PolygonShape poly ? poly.m_vertices.Take(poly.m_count).Select(v => new {v.x,v.y}).ToArray() : null).ToArray() };
        }
    }
}
