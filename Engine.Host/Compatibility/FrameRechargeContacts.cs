using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using UnityEngine;

namespace IGTAP.EngineSim
{
    internal struct RechargeContactState
    {
        internal bool Used;
        internal int Bought;
        internal float NextBuy;
        internal double NextPrice;
    }

    internal sealed class RechargeContact
    {
        private const BindingFlags MovementFields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo CanWallJump = typeof(Movement).GetField("canWallJump", MovementFields);
        private static readonly FieldInfo RecentJump = typeof(Movement).GetField("recentlyJumped", MovementFields);
        private static readonly FieldInfo NormalJump = typeof(Movement).GetField("MostRecentUpwardsMoveWasNormalJump", MovementFields);
        private readonly JsonElement _settings;
        private readonly string _kind;
        private readonly string _pricing;
        private readonly double[] _prices;
        private readonly string _witness;
        private readonly Vector2 _velocity;
        internal RechargeContactState State;

        internal RechargeContact(JsonElement settings)
        {
            _settings = settings.Clone();
            _kind = _settings.GetProperty("kind").GetString();
            _witness = "recharge-contact/" + _settings.GetProperty("id").GetInt32().ToString(CultureInfo.InvariantCulture);
            if (_kind == "upgrade")
            {
                _pricing = _settings.GetProperty("pricing").GetString();
                _prices = _settings.GetProperty("prices").EnumerateArray().Select(price => price.GetDouble()).ToArray();
                State.Bought = Integer("bought");
                State.NextBuy = Number("nextBuy");
                State.NextPrice = _settings.GetProperty("nextPrice").GetDouble();
            }
            else
            {
                State.Used = Flag("used");
                if (_kind == "launch" || _kind == "wind") _velocity = new Vector2(Number("velocityX"), Number("velocityY"));
            }
        }

        private bool Flag(string key) => _settings.GetProperty(key).GetBoolean();
        private float Number(string key) => _settings.GetProperty(key).GetSingle();
        private int Integer(string key) => _settings.GetProperty(key).GetInt32();

        internal void AddWitness(SortedDictionary<string, string> fields)
        {
            if (_kind != "upgrade") fields[_witness + "/used"] = State.Used.ToString();
            else
            {
                fields[_witness + "/bought"] = State.Bought.ToString(CultureInfo.InvariantCulture);
                fields[_witness + "/nextBuy"] = BitConverter.SingleToInt32Bits(State.NextBuy).ToString("x8", CultureInfo.InvariantCulture);
            }
        }

        internal void Enter(Movement player)
        {
            if (_kind == "upgrade" || (Flag("once") && State.Used)) return;
            State.Used = true;
            switch (_kind)
            {
                case "abilities":
                    if (_settings.GetProperty("airJumps").TryGetInt32OrNull(out int jumps))
                    {
                        player.maxAirJumps = player.airJumpsLeft = jumps;
                        if (jumps > 0) player.doubleJumpUnlocked = true;
                    }
                    if (_settings.GetProperty("airDashes").TryGetInt32OrNull(out int dashes))
                    {
                        player.maxAirDashes = player.airDashesLeft = dashes;
                        if (dashes > 0) player.dashUnlocked = true;
                    }
                    if (Flag("dash")) player.dashUnlocked = true;
                    if (Flag("doubleJump")) player.doubleJumpUnlocked = true;
                    if (Flag("wallJump"))
                    {
                        player.wallJumpUnlocked = true;
                        CanWallJump?.SetValue(player, true);
                    }
                    break;
                case "refill":
                    player.airJumpsLeft = player.maxAirJumps;
                    player.airDashesLeft = player.maxAirDashes;
                    break;
                case "respawn": player.respawnPoint = new Vector2(Number("targetX"), Number("targetY") + 12f); break;
                case "launch":
                    player.onGround = false;
                    if (_velocity.y > 0f)
                    {
                        player.OnWall = false;
                        NormalJump?.SetValue(player, false);
                        RecentJump?.SetValue(player, true);
                        player.CancelInvoke("endRecentJump");
                        player.Invoke("endRecentJump", 0.03f);
                    }
                    player.Velocity = new Vector2(player.Velocity.x, _velocity.y);
                    if (Mathf.Abs(_velocity.x) > 0.01f)
                        player.addMomentum(new Vector2(Mathf.Sign(_velocity.x), 0f), Mathf.Abs(_velocity.x) / 10f);
                    break;
            }
        }

        internal void Stay(Movement player, Shop shop, bool playerTag)
        {
            if (_kind == "wind" && playerTag)
            {
                var impulse = _velocity * Time.deltaTime;
                float strength = impulse.magnitude;
                if (strength > 0.0001f) player.addMomentum(impulse / strength, strength / 10f);
                return;
            }
            if (_kind != "upgrade" || State.Bought >= Integer("max") || Time.time < State.NextBuy) return;
            State.NextBuy = Time.time + 0.2f;
            if (!shop.StudioPayRechargePrice((globalStats.Currencies)Integer("currency"), State.NextPrice)) return;
            State.Bought++;
            State.NextPrice = NextPrice();
            switch (_settings.GetProperty("ability").GetString())
            {
                case "dash": player.dashUnlocked = true; player.maxAirDashes++; player.airDashesLeft++; break;
                case "doubleJump": player.doubleJumpUnlocked = true; player.maxAirJumps++; player.airJumpsLeft++; break;
                case "wallJump": player.wallJumpUnlocked = true; break;
                case "blockSwap": player.blockSwapUnlocked = true; break;
                case "personalLight":
                    player.lightActive = true;
                    if (player.personalLight != null) player.personalLight.enabled = true;
                    break;
                case "omniDash":
                    if (player.omniDashUnlocked) break;
                    player.omniDashUnlocked = true;
                    player.maxAirJumps = Math.Max(0, player.maxAirJumps - 1);
                    player.airJumpsLeft = Math.Min(player.airJumpsLeft, player.maxAirJumps);
                    break;
            }
        }

        private double NextPrice()
        {
            if (_pricing == "free") return 0;
            if (_pricing == "custom" && _prices.Length > 0) return _prices[Math.Min(State.Bought, _prices.Length - 1)];
            double price = _settings.GetProperty("price").GetDouble();
            if (_pricing != "curve") return price;
            double multiplier = _settings.GetProperty("multiplier").GetDouble();
            double addition = _settings.GetProperty("addition").GetDouble();
            double exponent = _settings.GetProperty("exponent").GetDouble();
            for (int i = 0; i < State.Bought; i++)
                price = multiplier == 0 ? 0 : Math.Min(1e100, Math.Ceiling(Math.Pow(price + addition, exponent) * multiplier));
            return price;
        }
    }

    public sealed partial class Simulation
    {
        private RechargeContact[] _rechargeContacts = Array.Empty<RechargeContact>();
        private (GameObject owner, GameObject[] objects)[] _rechargeHiddenObjects = Array.Empty<(GameObject, GameObject[])>();

        public void AddStudioRechargeWitness(SortedDictionary<string, string> fields)
        {
            foreach (var contact in _rechargeContacts) contact.AddWitness(fields);
        }

        public void ConfigureStudioRechargeContacts(JsonElement world)
        {
            if (world.TryGetProperty("rechargeHiddenObjects", out var hidden))
                _rechargeHiddenObjects = hidden.EnumerateArray().Select(row => (
                    (GameObject)World.Objects[row.GetProperty("owner").GetInt32()],
                    row.GetProperty("objects").EnumerateArray().Select(id => (GameObject)World.Objects[id.GetInt32()]).ToArray()
                )).ToArray();
            if (!world.TryGetProperty("rechargeContacts", out var contacts) || contacts.GetArrayLength() == 0) return;
            var bindings = new Dictionary<int, List<RechargeContact>>();
            var adapters = new List<RechargeContact>();
            foreach (var row in contacts.EnumerateArray())
            {
                var adapter = new RechargeContact(row);
                adapters.Add(adapter);
                foreach (var id in row.GetProperty("colliders").EnumerateArray())
                {
                    if (!bindings.TryGetValue(id.GetInt32(), out var list)) bindings.Add(id.GetInt32(), list = new List<RechargeContact>());
                    list.Add(adapter);
                }
            }
            _rechargeContacts = adapters.ToArray();
            Physics.StudioRechargeContacts = bindings;
        }

        private void KeepRechargeObjectsHidden()
        {
            foreach (var (owner, objects) in _rechargeHiddenObjects)
            {
                if (!owner.activeInHierarchy) continue;
                foreach (var target in objects) if (target.activeSelf) target.SetActive(false);
            }
        }

        private RechargeContactState[] CaptureRechargeContacts()
        {
            if (_rechargeContacts.Length == 0) return Array.Empty<RechargeContactState>();
            var states = new RechargeContactState[_rechargeContacts.Length];
            for (int i = 0; i < states.Length; i++) states[i] = _rechargeContacts[i].State;
            return states;
        }

        private void RestoreRechargeContacts(RechargeContactState[] states)
        {
            for (int i = 0; i < states.Length; i++) _rechargeContacts[i].State = states[i];
        }
    }

    public sealed partial class PhysicsWorld
    {
        internal Dictionary<int, List<RechargeContact>> StudioRechargeContacts;

        private void SendRechargeContact(ColliderState receiver, ColliderState other, int message)
        {
            if (message == PhaseEnter && _restartBoxes && other.Body == _player &&
                _resetTriggers?.Contains(receiver.Collider.GetInstanceID()) == true && Live(receiver)) RestartBoxes();
            if (StudioRechargeContacts == null || other.Body != _player || !Live(receiver) ||
                !StudioRechargeContacts.TryGetValue(receiver.Collider.GetInstanceID(), out var contacts)) return;
            bool playerTag = other.Collider.CompareTag("Player");
            foreach (var contact in contacts)
            {
                if (message == PhaseEnter && playerTag) contact.Enter(_sim.Player);
                if (message == PhaseStay) contact.Stay(_sim.Player, _sim.Shop, playerTag);
            }
        }
    }

    public sealed partial class Shop
    {
        internal bool StudioPayRechargePrice(globalStats.Currencies currency, double price)
        {
            if ((uint)(int)currency >= (uint)_spent.Length ||
                !globalStats.currencyLookup.TryGetValue(currency, out var balance) || !(balance >= price)) return false;
            _spent[(int)currency] += price;
            globalStats.currencyLookup[currency] = balance - price;
            return true;
        }
    }

    internal static class RechargeContactJson
    {
        internal static bool TryGetInt32OrNull(this JsonElement value, out int number)
        {
            number = 0;
            return value.ValueKind != JsonValueKind.Null && value.TryGetInt32(out number);
        }
    }
}
