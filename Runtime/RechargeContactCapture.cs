using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using Igtap.Tas.Core.Simulation;
using Newtonsoft.Json.Linq;
using UnityEngine;

namespace Igtap.Tas.Runtime
{
    internal static class RechargeContactCapture
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static T Read<T>(MonoBehaviour script, string field) =>
            (T)(script.GetType().GetField(field, Fields) ?? throw new MissingFieldException(script.GetType().Name, field)).GetValue(script);

        internal static bool IsPhysicsBox(MonoBehaviour script) =>
            script.GetType().FullName == "Recharge.Module.Maps.MapPhysicsBox" &&
            script.GetType().Assembly.GetName().Name == "Recharge.Module.Maps";

        // Capture the configured runtime instance, not the editor defaults. A
        // tiled box has several colliders but only one moving body and latch.
        internal static JObject PhysicsBox(MonoBehaviour script, Movement player)
        {
            var body = Read<Rigidbody2D>(script, "_body");
            var parts = Read<List<BoxCollider2D>>(script, "Colliders");
            if (body == null || !body.simulated || body.bodyType != RigidbodyType2D.Dynamic ||
                parts == null || parts.Count == 0 || parts.Any(c => c == null || !c.isActiveAndEnabled || c.attachedRigidbody != body || c.isTrigger) ||
                !body.freezeRotation || Math.Abs(Mathf.DeltaAngle(body.rotation, 0)) > .001f)
                throw new NotSupportedException("Unsupported Recharge physics box body or collider layout.");
            var normal = Read<Collider2D>(player, "normalCollider") ?? player.GetComponent<Collider2D>();
            var spawn = Read<Vector2>(script, "_spawnPoint");
            return new JObject {
                ["body"] = body.GetInstanceID(), ["colliders"] = new JArray(parts.Select(c => c.GetInstanceID())),
                ["sleeping"] = body.IsSleeping(), ["damping"] = body.linearDamping,
                ["mass"] = body.mass, ["gravityScale"] = body.gravityScale, ["refresh"] = body.CompareTag("Ground"),
                ["restart"] = Read<bool>(script, "_respawnOnRestart"), ["spawnX"] = spawn.x, ["spawnY"] = spawn.y,
                ["ignorePlayerForce"] = normal != null && (parts[0].forceReceiveLayers.value & (1 << normal.gameObject.layer)) == 0,
                ["walk"] = Read<bool>(script, "_walkPush"), ["slide"] = Read<bool>(script, "_wallSlidePush"),
                ["speed"] = Read<float>(script, "_pushSpeed"), ["dash"] = Read<bool>(script, "_dashLaunch"),
                ["launch"] = Read<float>(script, "_launchForce"), ["launched"] = Read<Movement>(script, "_launchedBy") == player,
                ["transfer"] = Read<bool>(script, "_boxTransfer"), ["impact"] = Read<bool>(script, "_launchPlayer"),
                ["hitPlayer"] = Read<Movement>(script, "_impactContact") == player,
                ["strength"] = Read<float>(script, "_impactStrength"), ["bounce"] = Read<float>(script, "_bounce"),
                ["inherit"] = Read<bool>(script, "<InheritJump>k__BackingField"),
                ["inheritScale"] = Read<float>(script, "<InheritStrength>k__BackingField"),
                ["carried"] = Read<object>(script, "_carrier") != null
            };
        }

        internal static bool IsCourseReset(MonoBehaviour script) =>
            script.GetType().FullName == "Recharge.Module.Maps.MapCourseReset" &&
            script.GetType().Assembly.GetName().Name == "Recharge.Module.Maps";

        // Navigator's guard suppresses overlapping start gates. Retain the
        // unsupported contact guard where that extra behaviour is necessary.
        internal static bool IsIsolatedResetGuard(MonoBehaviour script)
        {
            if (script.GetType().FullName != "Recharge.Module.Maps.MapResetGuard") return false;
            var course = script.GetComponentInParent<courseScript>();
            if (course == null) return false;
            var gates = course.GetComponentsInChildren<startGate>(true).SelectMany(g => g.GetComponents<Collider2D>()).ToArray();
            return !script.GetComponents<Collider2D>().Any(area => gates.Any(g => !g.enabled || area.bounds.Intersects(g.bounds)));
        }

        internal static void AddWitness(SortedDictionary<string, string> fields, MonoBehaviour script)
        {
            string key = "recharge-contact/" + script.GetInstanceID().ToString(CultureInfo.InvariantCulture);
            if (script.GetType().Name == "MapGroupTrigger")
                fields[key + "/used"] = Read<bool>(script, "_used").ToString();
            else
            {
                fields[key + "/bought"] = Read<int>(script, "_bought").ToString(CultureInfo.InvariantCulture);
                fields[key + "/nextBuy"] = SimulationTraceComparer.Float(Read<float>(script, "_nextBuy"));
            }
        }

        internal static bool UsesVanillaZipperMotion(MonoBehaviour script)
        {
            if (script.GetType().FullName != "Recharge.Module.Maps.MapZipBoxes") return false;
            try
            {
                // In this configuration Recharge forwards the vanilla motion
                // coroutine and returns its velocity unchanged on every exit.
                return Read<object>(script, "_motion") == null && !Read<bool>(script, "_boxStarts") &&
                    Read<bool>(script, "_inheritPlayer") && Read<bool>(script, "_inheritJump") &&
                    Read<bool>(script, "_inheritWallJump") && Read<bool>(script, "_inheritWalkOff") &&
                    Read<Vector2>(script, "_inheritance") == Vector2.one && Read<float>(script, "_playerImpact") <= 0f;
            }
            catch (MissingFieldException) { return false; }
        }

        internal static JObject HiddenObjects(MonoBehaviour script)
        {
            if (script.GetType().FullName != "Recharge.Module.Maps.MapHiddenKeeper") return null;
            try
            {
                var members = Read<List<GameObject>>(script, "Hidden");
                return new JObject {
                    ["owner"] = script.gameObject.GetInstanceID(),
                    ["objects"] = new JArray(members.Where(go => go != null).Select(go => go.GetInstanceID()))
                };
            }
            catch (MissingFieldException) { return null; }
        }

        internal static JObject Describe(MonoBehaviour script)
        {
            if (script.GetType().Assembly.GetName().Name != "Recharge.Module.Maps") return null;
            try
            {
                if (script.GetType().Name == "MapGroupTrigger")
                {
                    if (Read<bool>(script, "TradeOnly")) return null;
                    string kind = Read<string>(script, "Kind");
                    if (kind != "abilities" && kind != "refill" && kind != "respawn" && kind != "launch" && kind != "wind") return null;
                    var target = Read<Vector2>(script, "Target");
                    var velocity = Read<Vector2>(script, kind == "wind" ? "Wind" : "Velocity");
                    return new JObject {
                        ["kind"] = kind, ["once"] = Read<bool>(script, "Once"),
                        ["used"] = Read<bool>(script, "_used"),
                        ["targetX"] = target.x, ["targetY"] = target.y,
                        ["velocityX"] = velocity.x, ["velocityY"] = velocity.y,
                        ["airJumps"] = Read<bool>(script, "SetJumps") ? new JValue(Read<int>(script, "AirJumps")) : JValue.CreateNull(),
                        ["airDashes"] = Read<bool>(script, "SetDashes") ? new JValue(Read<int>(script, "AirDashes")) : JValue.CreateNull(),
                        ["dash"] = Read<bool>(script, "GiveDash"), ["doubleJump"] = Read<bool>(script, "GiveDoubleJump"),
                        ["wallJump"] = Read<bool>(script, "GiveWallJump")
                    };
                }
                if (script.GetType().Name != "MapPlacedUpgradeBox") return null;
                string ability = Read<string>(script, "_kind"), pricing = Read<string>(script, "_pricing");
                switch (ability)
                {
                    case "dash": case "doubleJump": case "wallJump": case "blockSwap": case "omniDash": case "personalLight":
                        break;
                    default: return null;
                }
                return new JObject {
                    ["kind"] = "upgrade", ["ability"] = ability, ["pricing"] = pricing,
                    ["currency"] = (int)Read<globalStats.Currencies>(script, "_currency"),
                    ["price"] = Read<double>(script, "_price"), ["nextPrice"] = Read<double>(script, "_nextPrice"),
                    ["multiplier"] = Read<double>(script, "_multiplier"), ["addition"] = Read<double>(script, "_addition"),
                    ["exponent"] = Read<double>(script, "_exponent"), ["prices"] = new JArray(Read<double[]>(script, "_prices") ?? Array.Empty<double>()),
                    ["max"] = Read<int>(script, "_max"), ["bought"] = Read<int>(script, "_bought"), ["nextBuy"] = Read<float>(script, "_nextBuy")
                };
            }
            catch (MissingFieldException)
            {
                // An unfamiliar loader implementation stays under the normal
                // external-mechanic contact guard.
                return null;
            }
        }
    }
}
