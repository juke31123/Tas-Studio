using System;
using System.Reflection;
using Igtap.Tas.Core.Search;
using UnityEngine;

namespace Igtap.Tas.Runtime
{
    // Both the native verifier and the external host read the same movement fields.
    internal static class SearchAbilityState
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo DashDirection = typeof(Movement).GetField("dashDirection", Fields);
        private static readonly FieldInfo BlockSwapper = typeof(Movement).GetField("blockSwapper", Fields);
        private static readonly FieldInfo PlatformType = typeof(PlatformMover).GetField("PlatformType", Fields);
        private static readonly object ZipType = Enum.Parse(PlatformType.FieldType, "zipMover");

        public static bool IsZipper(PlatformMover mover) => Equals(PlatformType.GetValue(mover), ZipType);

        public static AbilityResources Resources(Movement player, bool alive, SearchUpgrades disabled)
        {
            var resources = new AbilityResources { AirJumps = player.airJumpsLeft, Dashes = player.airDashesLeft,
                WallJumps = player.wallJumpsLeft, Alive = alive };
            if ((disabled & SearchUpgrades.OmniDash) != 0 && player.dashActive)
                resources.VerticalDash = ((Vector2)DashDirection.GetValue(player)).y != 0;
            if ((disabled & SearchUpgrades.BlockSwap) != 0 && BlockSwapper.GetValue(player) is colouredBlockSwapper swapper && swapper != null)
                resources.BlueBlocksActive = swapper.isBlueActive;
            return resources;
        }

        public static SearchUnlocks Unlocks(Movement player)
        {
            return new SearchUnlocks {
                Abilities = SearchAbilities.Jump | (player.wallJumpUnlocked ? SearchAbilities.WallJump : 0) |
                    (player.doubleJumpUnlocked ? SearchAbilities.AirJump : 0) | (player.dashUnlocked ? SearchAbilities.Dash : 0),
                Upgrades = (player.omniDashUnlocked ? SearchUpgrades.OmniDash : 0) |
                    (player.blockSwapUnlocked ? SearchUpgrades.BlockSwap : 0) |
                    (Unlocked(globalStats.globalUpgradeSet.unlockJiggleDrops) ? SearchUpgrades.RefillOrbs : 0) |
                    (Unlocked(globalStats.globalUpgradeSet.zipMoversUnlocked) ? SearchUpgrades.Zippers : 0),
                MaxDashes = player.maxAirDashes, MaxAirJumps = player.maxAirJumps,
                Light = player.lightActive, Teleporters = Unlocked(globalStats.globalUpgradeSet.unlockTeleporters)
            };
        }

        private static bool Unlocked(globalStats.globalUpgradeSet upgrade) =>
            globalStats.globalUpgradeDict.TryGetValue(upgrade, out var value) && value > 0;
    }
}
