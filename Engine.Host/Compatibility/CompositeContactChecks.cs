using System;
using Box2D;
using UnityEngine;

namespace IGTAP.EngineSim
{
    public sealed partial class PhysicsWorld
    {
        public static int StudioCompositeContactChecks()
        {
            int checks = 0;
            void Check(bool ok, string why)
            {
                if (!ok) throw new InvalidOperationException(why);
                checks++;
            }

            // Two convex pieces share an internal diagonal behind a vertical
            // wall. A turn places the player far enough inside to hit both.
            foreach (int side in new[] { -1, 1 })
            foreach (bool reversed in new[] { false, true })
            {
                var world = new b2World(b2Vec2.Zero);
                var ground = world.CreateBody(new b2BodyDef());
                var composite = new ColliderState { Collider = new CompositeCollider2D() };
                b2Fixture Piece(params b2Vec2[] points)
                {
                    var poly = new b2PolygonShape();
                    if (!poly.Set(points, points.Length)) throw new InvalidOperationException("Invalid composite test polygon.");
                    return ground.CreateFixture(new b2FixtureDef { shape = poly, userData = composite, friction = 0 });
                }
                var origin = b2Vec2.Zero;
                var top = new b2Vec2(-8 * side, 256);
                b2Fixture Seam() => Piece(origin, top, new b2Vec2(-40 * side, 256), new b2Vec2(-40 * side, 0));
                b2Fixture Wall() => Piece(origin, new b2Vec2(0, 128), top);
                b2Fixture seam, wall;
                if (reversed) { seam = Seam(); wall = Wall(); }
                else { wall = Wall(); seam = Seam(); }

                var player = world.CreateBody(new b2BodyDef { type = b2BodyType.Dynamic,
                    position = new b2Vec2(4 * side, 32), fixedRotation = true });
                var shape = new b2PolygonShape();
                shape.SetAsBox(8, 8);
                player.CreateFixture(new b2FixtureDef { shape = shape, density = 1, friction = 0 });
                player.SetLinearVelocity(new b2Vec2(-30 * side, 10));
                int pairs = 0;
                bool diagonalSolvedFirst = false;
                world.m_contactManager.StudioReverseContacts = (contacts, count) =>
                {
                    var a = contacts[0];
                    var b = contacts[1];
                    pairs++;
                    bool seamFirst = a.GetFixtureA() == seam || a.GetFixtureB() == seam;
                    var inner = seamFirst ? a : b;
                    var outer = seamFirst ? b : a;
                    diagonalSolvedFirst = !seamFirst;
                    Check(SharedWallEdge(player, inner, outer, .99f) && SharedWallEdge(player, outer, inner, .99f),
                        "A shared seam must be recognized in either fixture order.");
                    Check(!ReverseCompositeContacts(ground, contacts, count), "Non-player contacts must keep their order.");
                    wall.UserData = new ColliderState { Collider = new CompositeCollider2D() };
                    Check(!ReverseCompositeContacts(player, contacts, count), "Separate colliders must keep their order.");
                    wall.UserData = composite;
                    var face = outer.GetManifold();
                    var normal = face.localNormal;
                    face.localNormal = new b2Vec2(0, 1);
                    Check(!ReverseCompositeContacts(player, contacts, count), "A corner must keep its constraint order.");
                    face.localNormal = normal;
                    return ReverseCompositeContacts(player, contacts, count);
                };
                world.Step(.02f, 8, 3);
                float vertical = player.GetLinearVelocity().y;
                Check(pairs == 1 && (diagonalSolvedFirst ? vertical > 10 : MathF.Abs(vertical - 10) < .0001f),
                    "Only the diagonal-first constraint order transfers horizontal velocity into lift.");
            }
            // Same custom-map turn, two approach depths. Both native PUs
            // start at vy=50. Only the deeper turn touches the third piece.
            foreach (bool deep in new[] { false, true })
            {
                var world = new b2World(b2Vec2.Zero);
                var terrain = world.CreateBody(new b2BodyDef { position = new b2Vec2(1040, -194.5f) });
                var composite = new ColliderState { Collider = new CompositeCollider2D() };
                b2Fixture Piece(params b2Vec2[] vertices)
                {
                    var poly = new b2PolygonShape();
                    if (!poly.Set(vertices, vertices.Length)) throw new InvalidOperationException("Invalid wall piece.");
                    return terrain.CreateFixture(new b2FixtureDef { shape = poly, userData = composite, friction = 0 });
                }
                var origin = new b2Vec2(96.00003f, 928);
                var joint = new b2Vec2(160, 2048);
                var far = new b2Vec2(224, 1408);
                var wall = Piece(joint, new b2Vec2(159.99997f, 2080), new b2Vec2(96, 2080), origin);
                var seam = Piece(far, new b2Vec2(192, 1920), joint, origin);
                var third = Piece(new b2Vec2(320, 928), new b2Vec2(319.99997f, 1408), far, origin);
                var player = world.CreateBody(new b2BodyDef { type = b2BodyType.Dynamic, fixedRotation = true,
                    position = deep ? new b2Vec2(1114.06934f, 773.2334f) : new b2Vec2(1112.0249f, 773.00684f) });
                var shape = new b2PolygonShape();
                shape.SetAsBox(20.5f, 27, new b2Vec2(5, 0), 0);
                player.CreateFixture(new b2FixtureDef { shape = shape, density = 1, friction = 0 });
                player.SetLinearVelocity(new b2Vec2(102.22222f, 50));
                world.m_contactManager.StudioReverseContacts = (contacts, count) =>
                {
                    Check(count == (deep ? 3 : 2), "Unexpected number of wall constraints.");
                    // Recreate the captured island order independently of broadphase insertion.
                    var pieces = new[] { wall, seam, third };
                    for (int i = 0; i < count; i++)
                    {
                        int j = Array.FindIndex(contacts, i, count - i, c => c.GetFixtureA() == pieces[i] || c.GetFixtureB() == pieces[i]);
                        Check(j >= 0, "Missing wall fixture.");
                        (contacts[i], contacts[j]) = (contacts[j], contacts[i]);
                    }
                    if (deep)
                    {
                        third.UserData = new ColliderState { Collider = new CompositeCollider2D() };
                        Check(!ReverseCompositeContacts(player, contacts, count), "An unrelated third collider must preserve the order.");
                        third.UserData = composite;
                    }
                    return ReverseCompositeContacts(player, contacts, count);
                };
                // IGTAP raises Box2D's position correction cap from 0.2 to 2.
                var previousCap = b2Settings.maxLinearCorrection;
                try
                {
                    b2Settings.maxLinearCorrection = 2;
                    world.Step(.0199999921f, 8, 3);
                }
                finally { b2Settings.maxLinearCorrection = previousCap; }
                var at = player.GetPosition();
                var velocity = player.GetLinearVelocity();
                var expected = deep ? new b2Vec2(1111.14648f, 774.3665f) : new b2Vec2(1110.83972f, 774.104858f);
                Check(MathF.Abs(velocity.y - (deep ? 54.24001f : 54.403763f)) < .001f &&
                    MathF.Abs(at.x - expected.x) < .001f && MathF.Abs(at.y - expected.y) < .001f,
                    $"Wall turn (deep={deep}) differs from native position or velocity: {at.x}, {at.y}, vy={velocity.y}.");
            }
            return checks;
        }
    }
}
