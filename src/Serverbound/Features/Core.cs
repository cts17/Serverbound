#nullable disable
using Serverbound.FeatureModel;
using HarmonyLib;
using Serverbound.Settings;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEngine;
using OpCode = System.Reflection.Emit.OpCode;
using OpCodes = System.Reflection.Emit.OpCodes;
using static Serverbound.ILMatch;


namespace Serverbound.Features
{
	public class Core : IFeature
	{
		private static readonly int RequestResponsHash = "RequestRespons".GetStableHashCode();

		public bool FeatureEnabled()
		{
			return true;
		}

		public static bool IsServer()
		{
			return ZNet.instance && ZNet.instance.IsServer();
		}

		public static void PrintLog(string text)
		{
			System.Diagnostics.Trace.WriteLine(text);
		}

		public static void PrintLog(object[] obj)
		{
			System.Diagnostics.Trace.WriteLine(string.Concat(obj));
		}

		/*
			Private game members are reached directly rather than through Traverse: the
			assembly is publicized at build time, so a renamed or re-typed member is a compile
			error on the next game update. Traverse returns a default value when it cannot find
			its target, which is how the 1.0 IsInPeerActiveArea signature change silently made
			the server reclaim every ground item.
		*/

		[HarmonyPatch(typeof(Pickable), "RPC_Pick")]
		public static class Pickable_RPC_Pick_Patch
		/*
			RPC_Pick throws a NullReferenceException whenever it executes on a
			headless dedicated server -- confirmed live (Exception in
			ZRpc::HandlePackage, NullReferenceException inside RPC_Pick's own
			DMD wrapper) and via IL disassembly of the real method body:
			it unconditionally does `Player.m_localPlayer.GetZDOID()` to
			attribute a pickup visual/audio effect. Player.m_localPlayer is
			always null on a dedicated server -- there's no local player
			there, ever, with or without this mod. Under vanilla peer-hosted
			play this never matters, because RPC_Pick only ever runs on
			whichever player's own client already owns the object. This mod
			moves ownership of persistent objects (including ground items)
			to the server, so a Pickable owned by the server is the one
			context where RPC_Pick actually executes headless -- and always
			crashes, silently to the player (the client just sees nothing
			happen and keeps retrying).

			Fix: a transpiler that replaces just the crashing two-instruction
			sequence (ldsfld Player::m_localPlayer; callvirt
			Character::GetZDOID()) with a call to a null-safe equivalent,
			leaving 100% of the rest of vanilla's method (item drops,
			aggravate, the RPC_SetPicked broadcast that actually removes the
			item for everyone) untouched and unduplicated.
		*/
		{
			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				return ServerSafe.NullSafePickLocalPlayer(instructions, __originalMethod);
			}
		}

		[HarmonyPatch(typeof(Ship), "UpdateSailSize")]
		public static class Ship_UpdateSailSize_Patch
		/*
			1.0 attributes the sail-change effect to the local player:
			`Player.m_localPlayer.GetPlayerID() == m_shipControlls.GetUser() ? Player.m_localPlayer.GetZDOID() : ZDOID.None`.

			Ship.CustomFixedUpdate calls UpdateSail before its IsOwner check, so this runs for every
			ship the server has instantiated. It throws before `m_sailWasInPosition` is updated,
			so it throws again on every physics frame until the sail stops moving, and when the
			server owns the ship the rest of that frame's ship physics is skipped.
		*/
		{
			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				return ServerSafe.NullSafeLocalPlayer(instructions, __originalMethod, expected: 2);
			}
		}

		[HarmonyPatch(typeof(CookingStation), "SpawnItem")]
		public static class CookingStation_SpawnItem_Patch
		/*
			1.0 records the local player as the crafter of cooked items when `m_recordCrafter` is set.

			SpawnItem runs from RPC_RemoveDoneItem on the station's owner, which is often the server
			with this mod. It throws after the item has been instantiated but before
			RPC_RemoveDoneItem clears the slot, so every attempt to take the food would spawn
			another copy while the station keeps it. On the server no crafter is recorded instead.

			1.0.32 reads the crafter ID from ZNet.GetUID() and the name from Player.m_localPlayer;
			both are guarded so the server leaves m_crafterID at 0 and m_crafterName empty instead
			of recording the server's peer ID with a blank name.
		*/
		{
			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				return ServerSafe.NullSafeCookingCrafter(instructions, __originalMethod);
			}
		}

		[HarmonyPatch(typeof(Leviathan), "RPC_Left")]
		public static class Leviathan_RPC_Left_Patch
		/*
			1.0 increments a stat for the local player when a leviathan dives, reading
			Player.m_localPlayer.transform unguarded. The handler is only registered on the owner,
			which can be the server. The dive itself already happened in Leave(); only the stat
			(meaningless on a server) is skipped.
		*/
		{
			static bool Prefix()
			{
				return Player.m_localPlayer != null;
			}
		}

		[HarmonyPatch(typeof(ZNetScene), "CreateDestroyObjects")]
		public class CreateDestroyObjects_Patch
		/*
			The bread and butter of the mod, this patch facilitates spawning objects on the server.

			Creates and destroys ZDOs by finding all objects in each peer area.

			Some object overlap can happen if peers are close to each other, the objects are
			deduplicated by using a HashSet, see `List.Distinct`.

			This method originally works only with objects surrounding `ZNet.GetReferencePosition()` which returns some
			made-up nonsense on a dedicated server.

			DistantObjects: Are objects that have `m_distant` set to `true`, set (probably) in the prefab data;
			Distant objects are not affected by draw distance.

			CreateObjects: Makes no distinction between objects and nearby-objects except in the order
						   they are created.
		
			RemoveObjects: Marks all ZDOs for deletion by setting the current frame number on the ZDO,
						   and then checks if any of the ZDOs marked for deletion have an older/different
						   frame number.
		*/
		{
			private static readonly HashSet<ZDO> s_seen = new HashSet<ZDO>();
			private static readonly HashSet<Vector2s> s_queriedZones = new HashSet<Vector2s>();

			private static bool Prefix(ZNetScene __instance)
			{
				if (CoreVerification.Blocked) return true;

				// Reuses the lists vanilla uses for the same purpose instead of allocating two per call.
				List<ZDO> currentObjects = __instance.m_tempCurrentObjects;
				List<ZDO> currentDistantObjects = __instance.m_tempCurrentDistantObjects;
				currentObjects.Clear();
				currentDistantObjects.Clear();
				s_queriedZones.Clear();

				// 1.0: one SimulationDistance replaces m_activeArea/m_activeDistantArea. Vanilla reads
				// the synced value from ZNet here, not ZoneSystem's copy.
				SimulationDistance distance = ZNet.instance.GetSyncedSimulationDistance();
				foreach (ZNetPeer znetPeer in ZNet.instance.GetPeers())
				{
					// A peer is listed from the moment it connects, while its player is still logging in
					// (version check, password). Until then it has no position: GetRefPos() is the world
					// origin. Every per-peer loop in this mod skips such peers.
					if (!znetPeer.IsReady())
					{
						continue;
					}

					Vector2s zone = ZoneSystem.GetZone(znetPeer.GetRefPos());
					if (s_queriedZones.Add(zone))
					{
						ZDOMan.instance.FindSectorObjects(zone, distance, currentObjects, currentDistantObjects);
					}
				}

				RemoveDuplicates(currentObjects);
				RemoveDuplicates(currentDistantObjects);
				if (Compatibility.VcpObjectPassPatch.UnloadKept)
				{
					// ValheimCommunityPatch unloads around the reference position when these lists look as the
					// game filled them, which they do when no peers' areas overlap; a no-op edit sends it down
					// the game's own unload check instead.
					currentObjects.Reverse(0, 0);
					currentDistantObjects.Reverse(0, 0);
				}
				__instance.CreateObjects(currentObjects, currentDistantObjects);
				__instance.RemoveObjects(currentObjects, currentDistantObjects);
				return false;
			}

			// Peers' areas overlap; keeps the first occurrence like Enumerable.Distinct did.
			private static void RemoveDuplicates(List<ZDO> zdos)
			{
				s_seen.Clear();
				zdos.RemoveAll(zdo => !s_seen.Add(zdo));
			}
		}

		[HarmonyPatch(typeof(ZNetScene), "CreateObjectsSorted")]
		public static class ZNetScene_CreateObjectsSorted_Patch
		/*
			Create objects in fully loaded player areas independently. Keep the complete area's terrain
			prerequisite and the game's live per-object type check for asynchronous dungeon loading.
			Filter before sorting and counting candidates, so an incomplete area's backlog cannot
			increase the creation quota. Sort by distance to the nearest peer instead of the server's
			reference position, following the idea of upstream PR #100 by jsza.
		*/
		{
			private static readonly List<Vector3> s_peerPositions = new List<Vector3>();
			private static int s_peerPositionsFrame = -1;
			private static readonly HashSet<Vector2s> s_checkedCenters = new HashSet<Vector2s>();
			private static readonly HashSet<Vector2s> s_readySectors = new HashSet<Vector2s>();
			private static readonly List<Vector2s> s_area = new List<Vector2s>();
			private static MethodInfo distanceSqrMethod, nearestPeerMethod, activeAreaMethod, prepareAreasMethod, createdGetter,
				skipPendingMethod, zoneInstanceGetter, positionMethod, addMethod, moveNextMethod;
			private static FieldInfo sortValueField, pendingObjectsField;

			static ZNetScene_CreateObjectsSorted_Patch() { Prepare(); }

			static void Prepare()
			{
				if (distanceSqrMethod != null) return;

				distanceSqrMethod = Method(typeof(Utils), nameof(Utils.DistanceSqr), typeof(Vector3), typeof(Vector3));
				nearestPeerMethod = Method(typeof(ZNetScene_CreateObjectsSorted_Patch), nameof(NearestPeerDistanceSqr), typeof(Vector3), typeof(Vector3));
				activeAreaMethod = Method(typeof(ZoneSystem), nameof(ZoneSystem.IsActiveAreaLoaded));
				prepareAreasMethod = Method(typeof(ZNetScene_CreateObjectsSorted_Patch), nameof(PrepareReadyAreas), typeof(ZoneSystem));
				createdGetter = AccessTools.PropertyGetter(typeof(ZDO), nameof(ZDO.Created)) ?? throw new MissingMemberException(typeof(ZDO).FullName, nameof(ZDO.Created));
				skipPendingMethod = Method(typeof(ZNetScene_CreateObjectsSorted_Patch), nameof(CreatedOrAreaPending), typeof(ZDO));
				zoneInstanceGetter = AccessTools.PropertyGetter(typeof(ZoneSystem), nameof(ZoneSystem.instance)) ?? throw new MissingMemberException(typeof(ZoneSystem).FullName, nameof(ZoneSystem.instance));
				positionMethod = Method(typeof(ZDO), nameof(ZDO.GetPosition));
				addMethod = Method(typeof(List<ZDO>), nameof(List<ZDO>.Add), typeof(ZDO));
				moveNextMethod = Method(typeof(List<ZDO>.Enumerator), nameof(List<ZDO>.Enumerator.MoveNext));
				sortValueField = AccessTools.Field(typeof(ZDO), nameof(ZDO.m_tempSortValue)) ?? throw new MissingFieldException(typeof(ZDO).FullName, nameof(ZDO.m_tempSortValue));
				pendingObjectsField = AccessTools.Field(typeof(ZNetScene), nameof(ZNetScene.m_tempCurrentObjects2)) ?? throw new MissingFieldException(typeof(ZNetScene).FullName, nameof(ZNetScene.m_tempCurrentObjects2));
			}

			private static MethodInfo Method(Type type, string name, params Type[] arguments) =>
				AccessTools.DeclaredMethod(type, name, arguments) ?? throw new MissingMethodException(type.FullName, name);

			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				List<CodeInstruction> original = instructions.ToList();
				List<CodeInstruction> code = original.Select(i => new CodeInstruction(i)).ToList();
				int areaSite = Site(code, i => code[i].Calls(activeAreaMethod));
				int createdSite = Site(code, i => code[i].Calls(createdGetter));
				int distanceSite = Site(code, i => code[i].Calls(distanceSqrMethod));
				int addSite = Site(code, i => code[i].Calls(addMethod));
				bool matched = Locals(__originalMethod, 6, (0, typeof(Vector3)), (2, typeof(List<ZDO>.Enumerator)), (3, typeof(ZDO)))
					&& MatchesReadiness(code, areaSite)
					&& MatchesCandidates(code, createdSite, distanceSite, addSite);
				CoreVerification.Record(__originalMethod, matched);
				if (!matched)
				{
					Plugin.logger.LogWarning($"{__originalMethod.DeclaringType.Name}.{__originalMethod.Name}: readiness or sort anchors changed; left unchanged. Core requires review.");
					return original;
				}

				code[areaSite].opcode = OpCodes.Call;
				code[areaSite].operand = prepareAreasMethod;
				code[createdSite].opcode = OpCodes.Call;
				code[createdSite].operand = skipPendingMethod;
				code[distanceSite].operand = nearestPeerMethod;
				return code;
			}

			private static bool MatchesReadiness(List<CodeInstruction> code, int areaSite) =>
				Shape(code, areaSite - 1, Calls(zoneInstanceGetter), Calls(activeAreaMethod), Is(OpCodes.Brtrue, OpCodes.Brtrue_S), Is(OpCodes.Ret), Ldarg(0))
				&& Targets(code[areaSite + 1], code[areaSite + 3]);

			private static bool MatchesCandidates(List<CodeInstruction> code, int createdSite, int distanceSite, int addSite) =>
				Shape(code, createdSite - 1, IsLoad(3), Calls(createdGetter), Is(OpCodes.Brtrue, OpCodes.Brtrue_S),
					IsLoad(3), IsLoad(0), IsLoad(3), Calls(positionMethod), Calls(distanceSqrMethod), i => i.StoresField(sortValueField))
				&& Shape(code, addSite - 3, Ldarg(0), Loads(pendingObjectsField), IsLoad(3), Calls(addMethod), IsAddress(2), Calls(moveNextMethod))
				&& distanceSite == createdSite + 6
				&& Targets(code[createdSite + 1], code[addSite + 1]);

			private static bool PrepareReadyAreas(ZoneSystem zones)
			{
				if (CoreVerification.Blocked) return zones.IsActiveAreaLoaded();

				s_checkedCenters.Clear();
				s_readySectors.Clear();
				foreach (ZNetPeer peer in ZNet.instance.GetPeers())
				{
					if (!peer.IsReady()) continue;

					Vector2s center = ZoneSystem.GetZone(peer.GetRefPos());
					if (s_checkedCenters.Add(center) && ZoneSystem_IsActiveAreaLoaded_Patch.IsAreaLoaded(zones, center, s_area))
					{
						s_readySectors.UnionWith(s_area);
					}
				}
				return s_readySectors.Count != 0;
			}

			private static bool CreatedOrAreaPending(ZDO zdo) => zdo.Created
				|| (!CoreVerification.Blocked && !s_readySectors.Contains(zdo.GetSector()));

			// Same signature as the Utils.DistanceSqr call it replaces; the reference position is only a fallback.
			public static float NearestPeerDistanceSqr(Vector3 referencePosition, Vector3 position)
			{
				if (CoreVerification.Blocked) return Utils.DistanceSqr(referencePosition, position);

				if (s_peerPositionsFrame != Time.frameCount)
				{
					s_peerPositionsFrame = Time.frameCount;
					s_peerPositions.Clear();
					foreach (ZNetPeer peer in ZNet.instance.GetPeers())
					{
						if (peer.IsReady())
						{
							s_peerPositions.Add(peer.GetRefPos());
						}
					}
				}
				int count = s_peerPositions.Count;
				if (count == 0)
				{
					return Utils.DistanceSqr(referencePosition, position);
				}
				if (count == 1)
				{
					return Utils.DistanceSqr(s_peerPositions[0], position);
				}
				float nearest = float.MaxValue;
				for (int i = 0; i < count; i++)
				{
					nearest = Mathf.Min(nearest, Utils.DistanceSqr(s_peerPositions[i], position));
				}
				return nearest;
			}
		}

		[HarmonyPatch(typeof(ZoneSystem), "IsActiveAreaLoaded")]
		public static class ZoneSystem_IsActiveAreaLoaded_Patch
		/*
			Vanilla checks the zones around the server's reference position; this checks them
			around every peer, since those are the zones the server now creates.

			1.0: unless the simulation distance is "classic" (the default, or `-simulationdistance`
			0 or 2), CreateLocalZones only creates zones within a radius, not the whole square.
			The square's corners never load in that mode, so they must be skipped here too or this
			never returns true and the server never creates any objects.
		*/
		{
			private static bool Prefix(ZoneSystem __instance, ref bool __result)
			{
				if (CoreVerification.Blocked) return true;

				foreach (ZNetPeer peer in ZNet.instance.GetPeers())
				{
					if (peer.IsReady() && !IsAreaLoaded(__instance, ZoneSystem.GetZone(peer.GetRefPos())))
					{
						__result = false;
						return false;
					}
				}
				__result = true;
				return false;
			}

			internal static bool IsAreaLoaded(ZoneSystem zones, Vector2s center, List<Vector2s> sectors = null)
			{
				sectors?.Clear();
				SimulationDistance distance = zones.m_simulationDistance;
				int near = distance.NearSimulationDistance;
				for (int y = center.y - near; y <= center.y + near; y++)
				{
					for (int x = center.x - near; x <= center.x + near; x++)
					{
						Vector2s candidate = new Vector2s(x, y);
						if (!distance.IsClassic && !zones.ZonesWithinRadius(center, candidate, near)) continue;
						if (!zones.m_zones.ContainsKey(candidate)) return false;

						sectors?.Add(candidate);
					}
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(ZoneSystem), "Update")]
		public static class ZoneSystem_Update_Patch
		/*
			Creates Local-Zones for each peer position. Enabling simulation to be handled by the server.

			Original method: tries to create a Local-Zone for the position the player is standing in,
			if this is a server then a Ghost-Zone is created for the current reference position as well
			as for each peer's position.

			Local-Zone: Created on every player's client, container for things like terrain and vegetation.
			Ghost-Zone: Created only on the server, unsimulated (associated GameObjects are destroyed), used
						only to send associated information to clients.

			Vanilla also does three things this replacement used to drop:
			- keeps m_lastFixedTime current (ZoneSystem.TimeSinceStart);
			- while the server is still generating locations, creates no zones at all -- a zone
			  generated early would permanently miss the locations meant for it;
			- releases location prefabs whose lifetime has run out (UpdatePrefabLifetimes). Without
			  it every location prefab the server ever loaded stayed in memory.
			The first two frames are left to vanilla; the rest is replicated below.

			Ghost zones: vanilla also generates ghost zones around every peer, out to the full
			simulation distance (near + far), whenever no local zone was created that tick. The
			replacement created local zones instead, which only reach the near distance, so in
			unexplored land nothing existed in the far ring and clients could not show distant
			objects there (large trees, cliffs, the Mistlands mist) until they were much closer.
			Ghost zones are generated around peers again, as in vanilla.
		*/
		{
			static bool Prefix(ZoneSystem __instance)
			{
				if (CoreVerification.Blocked) return true;

				if (ZNet.GetConnectionStatus() != ZNet.ConnectionStatus.Connected
					|| (ZNet.instance.IsServer() && !__instance.LocationsGenerated))
				{
					return true;
				}

				__instance.m_lastFixedTime = Time.fixedTime;
				__instance.m_updateTimer += Time.deltaTime;
				if (__instance.m_updateTimer > 0.1f)
				{
					__instance.m_updateTimer = 0f;
					// Vanilla's CreateLocalZones/CreateGhostZones for ZNet.GetReferencePosition() are left out:
					// on a dedicated server that position is outside the world.
					__instance.UpdateTTL(0.1f);
					if (ZNet.instance.IsServer())
					{
						long started = System.Diagnostics.Stopwatch.GetTimestamp();
						List<ZNetPeer> peers = ZNet.instance.GetPeers();
						int local = SpawnZones(__instance, peers, ghost: false);
						int ghosts = local == 0 ? SpawnZones(__instance, peers, ghost: true) : 0;
						PerformanceStats.Zones(local, ghosts, started);
					}
					__instance.UpdatePrefabLifetimes();
				}
				return false;
			}

			private static int s_nextPeer;

			/*
				Each call generates at most one zone, for that peer. A new zone is generated in full
				in one frame (terrain, vegetation, locations), so one zone per exploring player in the
				same tick was a spike. At most MaxZonesPerTick are generated per tick, the peers taking
				turns from the one after the last served. A peer skipped for a tick loses nothing: its
				zones live 4 s without a refresh (m_zoneTTL) and it comes up at least every N ticks.
			*/
			private static int SpawnZones(ZoneSystem zoneSystem, List<ZNetPeer> peers, bool ghost)
			{
				int budget = Configuration.maxZonesPerTick.Value > 0 ? Configuration.maxZonesPerTick.Value : int.MaxValue;
				int count = peers.Count;
				int start = s_nextPeer;
				int spawned = 0;
				for (int n = 0; n < count && spawned < budget; n++)
				{
					int index = (start + n) % count;
					if (!peers[index].IsReady())
					{
						continue;
					}
					Vector3 position = peers[index].GetRefPos();
					if (ghost ? zoneSystem.CreateGhostZones(position) : zoneSystem.CreateLocalZones(position))
					{
						spawned++;
						s_nextPeer = (index + 1) % count;
					}
				}
				return spawned;
			}
		}

		[HarmonyPatch(typeof(ZDOMan), "ReleaseNearbyZDOS")]
		public static class ZDOMan_ReleaseNearbyZDOS_Patch
		/*
			Releases nearby ZDOs for a player if no other peers are nearby that player.
			If instead the nearby ZDO has no owner, set owner to server so that it simulates on the server.

			Original method:
			If ZDO is no longer near the peer, release ownership. If no owner set, change ownership to said peer.

			Storage containers ([Ownership] PlayerOwnedContainers): a chest has nothing to simulate, and
			client mods such as AzuAutoStore only store into containers the player's own game owns, as in
			vanilla, where the first player in an area owns everything there. While a player is in its
			area, a placed container (a piece with a Container on its root: not a ship, cart or tombstone)
			goes to the player whose area pass reaches it first instead of the server, and stays with
			them while they remain nearby. An open container is never moved.
		*/
		{
			private static readonly List<Vector2s> s_peerZones = new List<Vector2s>();

			static bool Prefix(ZDOMan __instance, Vector3 refPosition, long uid)
			{
				if (CoreVerification.Blocked) return true;

				Vector2s zone = ZoneSystem.GetZone(refPosition);
				List<ZDO> nearObjects = __instance.m_tempNearObjects;
				nearObjects.Clear();

				// 1.0: a far distance of 0 replaces the old separate `activeDistantArea = 0` argument,
				// i.e. near objects only, as in vanilla.
				SimulationDistance synced = ZNet.instance.GetSyncedSimulationDistance();
				__instance.FindSectorObjects(zone, new SimulationDistance(synced.NearSimulationDistance, 0, synced.IsClassic), nearObjects);
				if (nearObjects.Count == 0)
				{
					return false;
				}

				s_peerZones.Clear();
				foreach (ZNetPeer peer in ZNet.instance.GetPeers())
				{
					if (!peer.IsReady())
					{
						continue;
					}
					Vector2s peerZone = ZoneSystem.GetZone(peer.GetRefPos());
					if (!s_peerZones.Contains(peerZone))
					{
						s_peerZones.Add(peerZone);
					}
				}
				int peerZoneCount = s_peerZones.Count;

				long serverUID = ZNet.GetUID();
				ZNetPeer uidPeer = uid == serverUID ? null : ZNet.instance.GetPeer(uid);
				bool uidReady = uidPeer != null && uidPeer.IsReady();
				foreach (ZDO zdo in nearObjects)
				{
					if (!zdo.Persistent)
					{
						continue;
					}
					// 1.0: active-area checks take a position instead of a sector.
					Vector3 position = zdo.GetPosition();
					bool anyPlayerInArea = false;
					for (int i = 0; i < peerZoneCount; i++)
					{
						if (ZNetScene.InActiveArea(position, s_peerZones[i]))
						{
							anyPlayerInArea = true;
							break;
						}
					}
					long zdoOwner = zdo.GetOwner();
					if (Configuration.playerOwnedContainers.Value && IsPlacedContainer(zdo.GetPrefab()))
					{
						long? next = ContainerOwner(zdoOwner, uid, serverUID, anyPlayerInArea,
							zdoOwner != 0L && zdoOwner != serverUID && __instance.IsInPeerActiveArea(position, zdoOwner),
							zdo.GetInt(ZDOVars.s_inUse) != 0, uidReady);
						if (next.HasValue && next.Value != zdoOwner) zdo.SetOwner(next.Value);
						continue;
					}
					if (zdoOwner == uid || zdoOwner == serverUID)
					{
						if (!anyPlayerInArea)
						{
							zdo.SetOwner(0L);
						}
					}
					else if ((zdoOwner == 0L || !__instance.IsInPeerActiveArea(position, zdoOwner)) && anyPlayerInArea)
					{
						zdo.SetOwner(serverUID);
					}
				}
				return false;
			}

			/*
				Who should own a placed container after this pass, or null to leave it as it is.
				`uid` is the peer whose area is being processed (the server on its own pass);
				`ownerInArea` is whether a player owner still has the container in their active area;
				`uidReady` whether that peer has finished joining.
			*/
			internal static long? ContainerOwner(long owner, long uid, long server, bool anyPlayerInArea, bool ownerInArea, bool inUse, bool uidReady)
			{
				if (inUse) return null;
				if (!anyPlayerInArea) return owner == uid || owner == server ? 0L : (long?)null;
				bool playerOwned = owner != 0L && owner != server;
				if (playerOwned && ownerInArea) return null;
				// The server's own pass never claims a container while a player is near: a ready player's pass will.
				return uid == server || !uidReady ? (long?)null : uid;
			}

			private static readonly Dictionary<int, bool> s_placedContainers = new Dictionary<int, bool>();

			internal static bool IsPlacedContainer(int prefabHash)
			{
				if (s_placedContainers.TryGetValue(prefabHash, out bool known)) return known;
				GameObject prefab = ZNetScene.instance ? ZNetScene.instance.GetPrefab(prefabHash) : null;
				if (!prefab) return false;
				bool placed = prefab.GetComponent<Container>() && prefab.GetComponent<Piece>()
					&& !prefab.GetComponent<Ship>() && !prefab.GetComponent<Vagon>() && !prefab.GetComponent<TombStone>()
					&& !prefab.GetComponent<Rigidbody>();
				s_placedContainers[prefabHash] = placed;
				return placed;
			}
		}

		[HarmonyPatch(typeof(RandEventSystem), "FixedUpdate")]
		public static class RandEventSystem_FixedUpdate_Patch
		/*
			A random event only becomes active where the game sees a player inside its area:

				else if (m_randomEvent != null && (bool)Player.m_localPlayer)
				{
					if (IsInsideRandomEventArea(m_randomEvent, Player.m_localPlayer.transform.position))
						SetActiveEvent(m_randomEvent);
					...

			A dedicated server has no local player, so the event never became active on it and the
			server-owned spawners around players never spawned the raid. This reverses the local-player
			check and, instead of the local player's position, uses `playerInArea`, the result of
			IsAnyPlayerInEventArea(m_randomEvent) that FixedUpdate computes a few lines earlier on the
			server.

			All three sites are found by the field and method they use. If any of them is missing the
			method is left as it is and a warning says which: reversing the check without replacing the
			local player's position would throw on every fixed step of an event.
		*/
		{
			static bool Prefix() => !CoreVerification.Blocked;

			private static readonly MethodInfo isAnyPlayerInEventArea = AccessTools.Method(typeof(RandEventSystem), "IsAnyPlayerInEventArea");
			private static readonly MethodInfo isInsideRandomEventArea = AccessTools.Method(typeof(RandEventSystem), "IsInsideRandomEventArea");
			private static readonly MethodInfo opImplicit = AccessTools.Method(typeof(UnityEngine.Object), "op_Implicit");
			private static readonly MethodInfo getTransform = AccessTools.PropertyGetter(typeof(Component), nameof(Component.transform));
			private static readonly MethodInfo getPosition = AccessTools.PropertyGetter(typeof(Transform), nameof(Transform.position));
			private static readonly FieldInfo localPlayer = AccessTools.Field(typeof(Player), nameof(Player.m_localPlayer));
			private static readonly FieldInfo randomEvent = AccessTools.Field(typeof(RandEventSystem), "m_randomEvent");

			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				List<CodeInstruction> original = instructions.ToList();
				List<CodeInstruction> codes = original.Select(i => new CodeInstruction(i)).ToList();

				// bool playerInArea = IsAnyPlayerInEventArea(m_randomEvent);
				int anyPlayer = codes.FindIndex(code => code.Calls(isAnyPlayerInEventArea));
				CodeInstruction loadPlayerInArea = anyPlayer >= 0 && anyPlayer + 1 < codes.Count ? LoadOf(codes[anyPlayer + 1]) : null;

				// (bool)Player.m_localPlayer, the condition of the block that activates the event
				int check = -1;
				for (int i = Math.Max(anyPlayer, 0); i < codes.Count && loadPlayerInArea != null; i++)
				{
					if (Shape(codes, i, Loads(localPlayer), Calls(opImplicit), Is(OpCodes.Brfalse, OpCodes.Brfalse_S)))
					{
						check = i + 2;
						break;
					}
				}

				// IsInsideRandomEventArea(m_randomEvent, Player.m_localPlayer.transform.position)
				int inside = check >= 0 ? codes.FindIndex(check, code => code.Calls(isInsideRandomEventArea)) : -1;
				int first = inside - 6;
				bool insideMatches = first > check
					&& Shape(codes, first, Ldarg(0), Ldarg(0), Loads(randomEvent), Loads(localPlayer), Calls(getTransform), Calls(getPosition), Calls(isInsideRandomEventArea));

				if (loadPlayerInArea == null || check < 0 || !insideMatches)
				{
					CoreVerification.Record(__originalMethod, false);
					string missing = loadPlayerInArea == null ? "the IsAnyPlayerInEventArea result"
						: check < 0 ? "the local player check" : "the IsInsideRandomEventArea call for the local player";
					Plugin.logger.LogWarning($"{__originalMethod.DeclaringType.Name}.{__originalMethod.Name}: {missing} not found; left unchanged, so random events will not become active on the server. The game changed this method; the patch needs reviewing.");
					return original;
				}

				CoreVerification.Record(__originalMethod, true);

				codes[check] = new CodeInstruction(codes[check]) { opcode = codes[check].opcode == OpCodes.Brfalse_S ? OpCodes.Brtrue_S : OpCodes.Brtrue };
				for (int i = first; i <= inside; i++)
				{
					loadPlayerInArea.labels.AddRange(codes[i].labels);
					loadPlayerInArea.blocks.AddRange(codes[i].blocks);
				}
				codes.RemoveRange(first, inside - first + 1);
				codes.Insert(first, loadPlayerInArea);
				return codes;
			}

			// ldloc for the local a stloc stores to; null if the instruction is not a stloc.
			private static CodeInstruction LoadOf(CodeInstruction store)
			{
				if (store.opcode == OpCodes.Stloc_0) return new CodeInstruction(OpCodes.Ldloc_0);
				if (store.opcode == OpCodes.Stloc_1) return new CodeInstruction(OpCodes.Ldloc_1);
				if (store.opcode == OpCodes.Stloc_2) return new CodeInstruction(OpCodes.Ldloc_2);
				if (store.opcode == OpCodes.Stloc_3) return new CodeInstruction(OpCodes.Ldloc_3);
				if (store.opcode == OpCodes.Stloc_S) return new CodeInstruction(OpCodes.Ldloc_S, store.operand);
				if (store.opcode == OpCodes.Stloc) return new CodeInstruction(OpCodes.Ldloc, store.operand);
				return null;
			}
		}

		public static List<SpawnSystem.SpawnData> GetCurrentSpawners(RandEventSystem instance, SpawnSystem spawnSystem)
		/*
			Return spawners if there are nearby players in the event area.
		*/
		{
			RandomEvent activeEvent = instance.m_activeEvent;
			if (activeEvent == null)
			{
				return null;
			}

			Vector3 spawnSystemPosition = spawnSystem.m_nview.GetZDO().GetPosition();
			foreach (Player player in Player.GetAllPlayers())
			{
				if (ZNetScene.InActiveArea(spawnSystemPosition, ZoneSystem.GetZone(player.transform.position))
					&& instance.IsInsideRandomEventArea(activeEvent, player.transform.position))
				{
					return instance.GetCurrentSpawners();
				}
			}
			return null;
		}

		[HarmonyPatch(typeof(SpawnSystem), "UpdateSpawning")]
		public static class SpawnSystem_UpdateSpawning_Patch
		/*
			UpdateSpawning returns at once when there is no local player, so on a dedicated server
			the spawners it owns -- all of them around players with this mod -- never spawned. The
			check is reversed, and the event's spawners come from Core.GetCurrentSpawners, which
			looks at every player instead of the local one.

			Both sites or neither: if one is missing the method is left as it is, with a warning.
		*/
		{
			static bool Prefix() => !CoreVerification.Blocked;

			private static readonly FieldInfo localPlayer = AccessTools.Field(typeof(Player), nameof(Player.m_localPlayer));
			private static readonly MethodInfo ownerEquality = AccessTools.Method(typeof(UnityEngine.Object), "op_Equality");
			private static readonly MethodInfo currentSpawners = AccessTools.Method(typeof(RandEventSystem), nameof(RandEventSystem.GetCurrentSpawners));
			private static readonly MethodInfo serverSpawners = AccessTools.Method(typeof(Core), nameof(Core.GetCurrentSpawners));

			static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions, MethodBase __originalMethod)
			{
				List<CodeInstruction> original = instructions.ToList();
				CodeMatcher matcher = new CodeMatcher(original)
					.MatchForward(true,
						new CodeMatch(OpCodes.Ldsfld, localPlayer),
						new CodeMatch(OpCodes.Ldnull),
						new CodeMatch(OpCodes.Call, ownerEquality),
						new CodeMatch(instruction => instruction.opcode == OpCodes.Brfalse || instruction.opcode == OpCodes.Brfalse_S)
					);
				bool check = matcher.IsValid;
				if (check)
				{
					// if (Player.m_localPlayer == null) return;  ->  if (Player.m_localPlayer != null) return;
					matcher.Opcode = matcher.Opcode == OpCodes.Brfalse_S ? OpCodes.Brtrue_S : OpCodes.Brtrue;
					matcher.MatchForward(false,
						new CodeMatch(OpCodes.Callvirt, currentSpawners)
					);
				}
				// Insert(Ldarg_0) lands before the call, so a branch or block targeting it would skip the argument.
				if (!check || !matcher.IsValid || !ILMatch.Plain(matcher.Instruction))
				{
					CoreVerification.Record(__originalMethod, false);
					string missing = !check ? "the local player check not found"
						: !matcher.IsValid ? "the RandEventSystem.GetCurrentSpawners call not found"
						: "the RandEventSystem.GetCurrentSpawners call carries a branch label";
					Plugin.logger.LogWarning($"{__originalMethod.DeclaringType.Name}.{__originalMethod.Name}: {missing}; left unchanged, so the server will not spawn creatures. The game changed this method; the patch needs reviewing.");
					return original;
				}
				CoreVerification.Record(__originalMethod, true);

				// RandEventSystem.instance.GetCurrentSpawners()  ->  Core.GetCurrentSpawners(RandEventSystem.instance, this)
				matcher.Opcode = OpCodes.Call;
				matcher.Operand = serverSpawners;
				matcher.Insert(new CodeInstruction(OpCodes.Ldarg_0));
				return matcher.InstructionEnumeration();
			}
		}

		[HarmonyPatch(typeof(ZNetScene), "OutsideActiveArea", new Type[] { typeof(Vector3), typeof(Vector2s) })]
		public static class ZNetScene_OutsideActiveArea_Patch
		{
			// Both overloads must use ready-player areas, including StaticPhysics's
			// direct call with the dedicated server's otherwise inactive reference zone.
			static bool Prefix(ref bool __result, Vector3 point)
			{
				if (CoreVerification.Blocked) return true;

				__result = true;
				foreach (ZNetPeer znetPeer in ZNet.instance.GetPeers())
				{
					if (znetPeer.IsReady() && ZNetScene.InActiveArea(point, ZoneSystem.GetZone(znetPeer.GetRefPos())))
					{
						__result = false;
						break;
					}
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(ZRoutedRpc), "RPC_RoutedRPC")]
		public static class ZRoutedRpc_RPC_RoutedRPC_Patch
		{
			static bool Prefix(ZRoutedRpc __instance, ZRpc rpc, ZPackage pkg)
			{
				if (CoreVerification.Failed || !__instance.m_server) return true;

				int position = pkg.GetPos();
				try
				{
					pkg.ReadLong(); // Message ID.
					long sender = pkg.ReadLong();
					pkg.ReadLong(); // Recipient.
					pkg.ReadZDOID();
					if (pkg.ReadInt() != RequestResponsHash) return true;

					// Clients send directly to the server. Only the server relays peer responses.
					return __instance.m_peers.Any(peer => peer.m_rpc == rpc && peer.IsReady() && peer.m_uid == sender);
				}
				finally
				{
					pkg.SetPos(position);
				}
			}
		}

		[HarmonyPatch(typeof(ZRoutedRpc), "RouteRPC")]
		public static class ZRoutedRpc_RouteRPC_Patch
		/*
			When a client requests to be the "user" (driver) of a ship this RPC method
			is sent from the current ship owner when they accept the request.
			We set the owner of the ship to the new ship driver.

			Allows players to drive ships with no roundtrip latency.
		*/
		{
			static void Prefix(ZRoutedRpc __instance, ZRoutedRpc.RoutedRPCData rpcData)
			{
				if (CoreVerification.Blocked || rpcData.m_methodHash != RequestResponsHash) return;

				ZDO zdo = ZDOMan.instance.GetZDO(rpcData.m_targetZDO);
				if (zdo == null || zdo.GetOwner() != rpcData.m_senderPeerID || zdo.GetInt("InUse", 0) != 0
					|| !__instance.m_peers.Any(peer => peer.m_uid == rpcData.m_targetPeerID && peer.IsReady())) return;

				ZNetView view = ZNetScene.instance.FindInstance(zdo);
				Ship ship = view ? view.GetComponent<Ship>() : null;
				if (!ship || ship.m_nview != view || !ship.m_players.Any(player => player && player.GetOwner() == rpcData.m_targetPeerID)) return;

				ZPackage parameters = rpcData.m_parameters;
				if (parameters.Size() != 1) return;

				int position = parameters.GetPos();
				try
				{
					parameters.SetPos(0);
					if (parameters.ReadBool())
					{
						Plugin.logger.LogDebug($"RequestRespons: Setting ship's owner to {rpcData.m_targetPeerID}");
						zdo.SetOwner(rpcData.m_targetPeerID);
					}
				}
				finally
				{
					parameters.SetPos(position);
				}
			}
		}

		[HarmonyPatch(typeof(Humanoid), "UpdateAttack")]
		public static class Humanoid_UpdateAttack_Patch
		/*
			Remove the `m_currentAttack` from the Humanoid if it doesn't have a character instance.
			
			The underlying reason for an `Attack` instance not to have `m_character` set
			is currently not known, and requires further investigation.
		 */
		{
			static void Prefix(ref Humanoid __instance)
			{
				if (__instance.m_currentAttack != null && __instance.m_currentAttack.m_character == null)
				{
					__instance.m_currentAttack = null;
				}
			}
		}

		[HarmonyPatch(typeof(Ship), "UpdateOwner")]
		public static class Ship_UpdateOwner_Patch
		/*
			This method is invoked on a 4 second timer. 

			Keep the Ship owner set to the Ship's driver.

			If the Ship has no valid user, set the owner to the server
			to ensure simulations are handled by the server.

			Only change ownership when the Ship's container is not in use,
			to prevent them from being kicked out of said container.

			Prevent boat from taking impact damage from out of sync water 
			levels when taking ownership.
		*/
		{
			static bool Prefix(ref Ship __instance)
			{
				if (CoreVerification.Blocked) return true;

				// Vanilla's own check: the timer keeps running for a moment after the ship is removed.
				if (!__instance.m_nview.IsValid())
				{
					return false;
				}
				ZDO zdo = __instance.m_nview.GetZDO();
				// Don't do anything if a player is using ship's container
				if (zdo.GetInt("InUse", 0) == 0)
				{
					if (!__instance.m_shipControlls.HaveValidUser())
					{
						__instance.m_lastWaterImpactTime = Time.time;
						zdo.SetOwner(ZNet.GetUID());
						return false;
					}
					long driver = __instance.m_shipControlls.GetUser();
					// The driver's Player can be missing on the server for a moment (not instantiated
					// yet, or just left); keep the current owner until it shows up.
					Player driverPlayer = driver != 0L ? Player.GetPlayer(driver) : null;
					if (driverPlayer != null)
					{
						long driverID = driverPlayer.GetOwner();
						Plugin.logger.LogDebug($"UpdateOwner: Setting ship's owner to {driverID}");
						zdo.SetOwner(driverID);
					}
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(AudioMan), "Update")]
		public static class AudioMan_Update_Patch
		/*
			Skip `AudioMan.Update` on the server.
		 */
		{
			static bool Prefix()
			{
				return false;
			}
		}

		[HarmonyPatch(typeof(ShieldDomeImageEffect), "GetDomeColor")]
		public static class ShieldDomeImageEffect_GetDomeColor_Patch
		/*
			The original code results in a null reference while trying to create a gradient.
			We force `GetDomeColor` to return a constant value in favor of patching the
			larger caller function to remove the reference to `GetDomeColor`.
		 */
		{
			static bool Prefix(ref Color __result)
			{
				__result = new Color(1, 1, 1);
				return false;
			}
		}

	}
}
