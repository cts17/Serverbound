#nullable disable
// Ported from MistrCech/valheim-serverside 1.36.0 ([Fixes] AntiSting, src/Valheim_Serverside/Features/Fixes.cs).
// Copyright (c) 2026 MistrCech / Sarkastic.gg. MIT License; see NOTICE.md.
using Serverbound.FeatureModel;
using HarmonyLib;
using Serverbound.Settings;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace Serverbound.Features
{
	/*
		The Anti-Sting Concoction makes Deathsquitos flee the player who drank it. At the moment one
		would sting, the game that runs its AI looks through that player's status effects
		(MonsterAI.PheromoneFleeCheck), and status effects exist only in the drinking player's own
		game: the network carries none of them. With this mod the server runs the Deathsquitos, so
		they stung everyone who drank it (MistrCech/valheim-serverside#6).

		What the server does see is the drink's visual effect: the status effect starts its effects
		on the player (StatusEffect.TriggerStartEffects), the Concoction's glow is a networked object
		that lasts as long as the drink does and is destroyed when it ends or the player dies
		(RemoveStartEffects), or when the player logs out (ZDOMan.RemoveOrphanNonPersistentZDOS), and
		the game writes into it which player it belongs to (EffectList.Create, ownerZDOUserId and
		ownerZDOId). While such an object of the player's own game exists for a player, the server
		answers that check as the player's game would. Which drinks do this, which creature they are
		for and which of their effects shows it is read from the game's items, not written here.
	*/
	public class AntiSting : IFeature
	{
		public bool FeatureEnabled()
		{
			return Configuration.fixAntiSting.Value;
		}

		private struct Glow
		{
			public ZDOID player;
			public long owner;
			public HashSet<string> creatures;
		}

		// By the hash of a networked effect that a drink's status effect starts on the player and keeps
		// while it lasts: the creatures it makes flee. Null until the items are loaded.
		private static Dictionary<int, HashSet<string>> s_signs;
		// Such effects that players' games created, by the effect's object.
		private static readonly Dictionary<ZDOID, Glow> s_glows = new Dictionary<ZDOID, Glow>();
		private static readonly List<ZDOID> s_gone = new List<ZDOID>();
		private static bool s_failed;

		private static Dictionary<int, HashSet<string>> Signs()
		{
			if (s_signs != null || !ObjectDB.instance || ObjectDB.instance.m_items.Count == 0)
			{
				return s_signs;
			}
			s_signs = new Dictionary<int, HashSet<string>>();
			List<string> found = new List<string>();
			foreach (GameObject prefab in ObjectDB.instance.m_items)
			{
				ItemDrop drop = prefab ? prefab.GetComponent<ItemDrop>() : null;
				// Consumables only: a mead base names the mead's effect too, but cannot be drunk.
				SE_Stats effect = drop && drop.m_itemData.m_shared.m_itemType == ItemDrop.ItemData.ItemType.Consumable
					? drop.m_itemData.m_shared.m_consumeStatusEffect as SE_Stats : null;
				Character creature = effect && effect.m_pheromoneFlee && effect.m_pheromoneTarget
					? effect.m_pheromoneTarget.GetComponent<Character>() : null;
				if (!creature)
				{
					continue;
				}
				List<string> shownBy = new List<string>();
				foreach (EffectList.EffectData data in effect.m_startEffects?.m_effectPrefabs ?? new EffectList.EffectData[0])
				{
					// Networked, and not one that removes itself after a while (a sound): it lasts as long as the drink.
					if (data.m_enabled && data.m_prefab && data.m_prefab.GetComponent<ZNetView>() && !data.m_prefab.GetComponent<TimedDestruction>())
					{
						int hash = data.m_prefab.name.GetStableHashCode();
						if (!s_signs.TryGetValue(hash, out HashSet<string> creatures))
						{
							s_signs[hash] = creatures = new HashSet<string>();
						}
						creatures.Add(creature.m_name);
						shownBy.Add(data.m_prefab.name);
					}
				}
				found.Add(shownBy.Count > 0
					? $"{prefab.name} makes {creature.m_name} flee, seen by {string.Join(", ", shownBy)}"
					: $"{prefab.name} makes {creature.m_name} flee, but none of its effects reaches the server: not fixed");
			}
			Plugin.logger.LogInfo(found.Count == 0
				? "AntiSting: no drink in the game makes a creature flee; nothing to do."
				: "AntiSting: " + string.Join("; ", found) + ".");
			return s_signs;
		}

		// An object as it arrives from a player's game: one of those effects is a drink being taken.
		internal static void Seen(ZDO zdo)
		{
			if (s_failed)
			{
				return;
			}
			try
			{
				Dictionary<int, HashSet<string>> signs = Signs();
				if (signs == null || !signs.TryGetValue(zdo.GetPrefab(), out HashSet<string> creatures) || s_glows.ContainsKey(zdo.m_uid))
				{
					return;
				}
				ZDOID player = new ZDOID(zdo.GetLong(ZDOVars.s_ownerZDOUserId, 0L), (uint)zdo.GetLong(ZDOVars.s_ownerZDOId, 0L));
				if (player.IsNone())
				{
					return;
				}
				foreach (KeyValuePair<ZDOID, Glow> kv in s_glows)
				{
					if (ZDOMan.instance.GetZDO(kv.Key) == null)
					{
						s_gone.Add(kv.Key);
					}
				}
				foreach (ZDOID id in s_gone)
				{
					s_glows.Remove(id);
				}
				s_gone.Clear();
				s_glows[zdo.m_uid] = new Glow { player = player, owner = zdo.GetOwner(), creatures = creatures };
				ZDO playerZdo = ZDOMan.instance.GetZDO(player);
				Plugin.logger.LogInfo($"AntiSting: {(playerZdo != null ? playerZdo.GetString(ZDOVars.s_playerName) : player.ToString())} drank something that makes {string.Join(", ", creatures)} flee them, for as long as it lasts.");
			}
			catch (Exception e)
			{
				// Not thrown: this runs inside the game's reading of network data.
				s_failed = true;
				Plugin.logger.LogError($"AntiSting: off until the server restarts: {e}");
			}
		}

		// Whether the player's game has such an effect on them now. It must be the player's own game's
		// (a game could claim another player).
		internal static bool Under(Character player, string creature)
		{
			if (s_glows.Count == 0)
			{
				return false;
			}
			ZDOID id = player.GetZDOID();
			long owner = player.m_nview.GetZDO().GetOwner();
			foreach (KeyValuePair<ZDOID, Glow> kv in s_glows)
			{
				if (kv.Value.player == id && kv.Value.owner == owner && kv.Value.creatures.Contains(creature))
				{
					ZDO glow = ZDOMan.instance.GetZDO(kv.Key);
					if (glow != null && glow.GetOwner() == owner)
					{
						return true;
					}
				}
			}
			return false;
		}

		[HarmonyPatch(typeof(ZDO), "Deserialize")]
		public static class ZDO_Deserialize_Patch
		{
			static void Postfix(ZDO __instance)
			{
				if (ZNet.instance && ZNet.instance.IsServer() && ZDOMan.instance != null)
				{
					Seen(__instance);
				}
			}
		}

		// The vanilla check finds nothing for a player whose game is not this one; answer it from the
		// drink's effect the server sees.
		[HarmonyPatch(typeof(MonsterAI), "PheromoneFleeCheck")]
		public static class MonsterAI_PheromoneFleeCheck_Patch
		{
			static void Postfix(MonsterAI __instance, Character target, ref bool __result)
			{
				if (__result || !(target is Player) || !target.m_nview || !target.m_nview.IsValid() || target.m_nview.IsOwner()
					|| !ZNet.instance || !ZNet.instance.IsServer())
				{
					return;
				}
				__result = Under(target, __instance.m_character.m_name);
			}
		}
	}
}
