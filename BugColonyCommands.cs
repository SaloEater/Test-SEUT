using System;
using System.Collections.Generic;
using System.Text;
using Sandbox.Definitions;
using Sandbox.Game;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace BugColony
{
    /// <summary>
    /// Development chat commands. Throwaway scaffolding - HiveManager and real
    /// gameplay replace all of this. It exists so the pieces can be exercised
    /// without a dev menu (the in-game bot spawn UI is not reliably exposed).
    ///
    ///     /bug              spawn 1 BugDrone in front of you
    ///     /bug 5            spawn 5
    ///     /bug 3 Wolf       spawn 3 of any bot subtype - a CONTROL case, to tell
    ///                       "our definitions are broken" apart from
    ///                       "spawning is broken"
    ///     /hives            list every registered Hive Heart and its state
    ///     /hives off        stop the manager and despawn every bug (kill switch)
    ///     /hives on         resume
    ///     /hivespawn        drop the BugHive_Minimal prefab 30m ahead of you.
    ///                       Tests the prefab directly - the alternative is roaming
    ///                       a planet waiting for a planetary encounter to appear.
    ///     /spawngroups      list our loaded spawn group definitions and their flags.
    ///                       Separates "the definition never loaded" from "the
    ///                       encounter roll has not picked it yet".
    ///     /watch [on|off]   log every cube grid that appears in the world
    ///     /buglog [on|off]  mirror all [BugColony] log lines into chat
    ///
    /// API NOTE: there is NO Sandbox.ModAPI surface for bots; that was verified by
    /// reflecting over Sandbox.Game.dll. MyVisualScriptLogicProvider.SpawnBot is the
    /// whitelisted route. Its 5-arg overload returns the spawned entity ID, which is
    /// what HiveManager will use to track its brood.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.NoUpdate)]
    public class BugColonyCommands : MySessionComponentBase
    {
        private const string SpawnCommand = "/bug";
        private const string HivesCommand = "/hives";
        private const string HiveSpawnCommand = "/hivespawn";
        private const string SpawnGroupsCommand = "/spawngroups";
        private const string WatchCommand = "/watch";
        private const string ChatCommand = "/buglog";
        private const string WhereCommand = "/where";
        private const string SpeedCommand = "/bugspeed";
        private const double WhereScanRadius = 2000.0;
        private const string HivePrefab = "BugHive_Minimal";
        private const double HivePrefabDistance = 30.0;
        private const string DefaultBotSubtype = "BugDrone";
        private const int MaxPerCommand = 20;

        private const double SpawnForwardOffset = 8.0;
        private const double SpawnSpacing = 2.0;

        /// <summary>Radius of the /hives off sweep around the player.</summary>
        private const double PlayerPurgeRadius = 1000.0;

        private bool _handlerRegistered;
        private readonly List<HiveHeart> _hiveScratch = new List<HiveHeart>();

        public override void LoadData()
        {
            MyAPIGateway.Utilities.MessageEntered += OnMessageEntered;
            _handlerRegistered = true;
        }

        protected override void UnloadData()
        {
            if (_handlerRegistered)
            {
                MyAPIGateway.Utilities.MessageEntered -= OnMessageEntered;
                _handlerRegistered = false;
            }

            // REQUIRED. HiveRegistry is static and would otherwise leak hives from
            // this world into the next one loaded in the same game process.
            HiveRegistry.Reset();
        }

        private void OnMessageEntered(string messageText, ref bool sendToOthers)
        {
            if (string.IsNullOrEmpty(messageText))
                return;

            var text = messageText.Trim();

            // Order matters: /hivespawn must be tested before /hives, since /hives is
            // a prefix of it and would otherwise swallow the command.
            var isSpeed = text.StartsWith(SpeedCommand, StringComparison.OrdinalIgnoreCase);
            var isWhere = text.StartsWith(WhereCommand, StringComparison.OrdinalIgnoreCase);
            var isChat = text.StartsWith(ChatCommand, StringComparison.OrdinalIgnoreCase);
            var isWatch = text.StartsWith(WatchCommand, StringComparison.OrdinalIgnoreCase);
            var isGroups = text.StartsWith(SpawnGroupsCommand, StringComparison.OrdinalIgnoreCase);
            var isHiveSpawn = text.StartsWith(HiveSpawnCommand, StringComparison.OrdinalIgnoreCase);
            var isHives = !isHiveSpawn && text.StartsWith(HivesCommand, StringComparison.OrdinalIgnoreCase);
            var isSpawn = text.StartsWith(SpawnCommand, StringComparison.OrdinalIgnoreCase);

            if (!isSpawn && !isHives && !isHiveSpawn && !isGroups && !isWatch && !isChat && !isWhere && !isSpeed)
                return;

            sendToOthers = false;

            try
            {
                if (isSpeed)
                    HandleSpeedProbe(text);
                else if (isWhere)
                    HandleWhere();
                else if (isChat)
                    HandleChatToggle(text);
                else if (isWatch)
                    HandleWatch(text);
                else if (isGroups)
                    HandleSpawnGroups();
                else if (isHiveSpawn)
                    HandleHivePrefabSpawn();
                else if (isHives)
                    HandleHives(text);
                else
                    HandleSpawn(text);
            }
            catch (Exception e)
            {
                // Never let a dev command take the session down.
                Echo("error: " + e.Message);
                BugLog.Write("command failed: " + e);
            }
        }

        /// <summary>Toggles the velocity probe. See BugSpeedProbe for what the
        /// numbers mean - it exists to tell "translated" apart from "walking".</summary>
        private void HandleSpeedProbe(string text)
        {
            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1].Equals("off", StringComparison.OrdinalIgnoreCase))
                BugSpeedProbe.Enabled = false;
            else
                BugSpeedProbe.Enabled = true;

            Echo("speed probe " + (BugSpeedProbe.Enabled ? "ON - samples once a second while bugs move" : "off"));
        }

        private void HandleHives(string text)
        {
            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            // /hives on|off - kill switch. A spawner with no brake is miserable to
            // test against, and this also lets you stop the bleeding without
            // reloading the world.
            if (parts.Length > 1)
            {
                var arg = parts[1].ToLowerInvariant();
                var manager = HiveManager.Instance;

                if (manager == null)
                {
                    Echo("HiveManager is not running (are you on a client?).");
                    return;
                }

                if (arg == "off")
                {
                    manager.Enabled = false;
                    var purged = PurgeAllBrood();
                    Echo("hive manager DISABLED, despawned " + purged + " bug(s).");
                    return;
                }

                if (arg == "on")
                {
                    manager.Enabled = true;
                    Echo("hive manager enabled.");
                    return;
                }

                Echo("usage: /hives [on|off]");
                return;
            }

            HiveRegistry.GetHives(_hiveScratch);

            if (_hiveScratch.Count == 0)
            {
                Echo("no hives registered. Place a Hive Heart block.");
                return;
            }

            var player = MyAPIGateway.Session.Player;
            var origin = player != null && player.Character != null
                ? player.Character.WorldMatrix.Translation
                : Vector3D.Zero;

            var mgr = HiveManager.Instance;
            Echo(_hiveScratch.Count + " hive(s), global brood "
                 + (mgr == null ? "?" : mgr.LastGlobalBrood.ToString())
                 + "/" + HiveManager.GlobalBroodCap
                 + (mgr != null && !mgr.Enabled ? "  [MANAGER DISABLED]" : ""));

            for (var i = 0; i < _hiveScratch.Count; i++)
            {
                var h = _hiveScratch[i];
                var distance = Vector3D.Distance(origin, h.Position);

                var state = !h.IsOperational
                    ? "offline"
                    : h.IsAggro ? "AGGRO" : "idle";

                Echo("  #" + h.HiveId
                     + "  " + state
                     + "  " + Math.Round(distance) + "m"
                     + "  brood=" + h.BroodCount + "/" + HiveManager.MaxBroodPerHive
                     + "  cd=" + h.Cooldown
                     + "  ticks=" + h.Ticks
                     + "  grid=" + h.GridName);
            }
        }

        private void HandleSpawn(string text)
        {
            // SpawnBot is server-authoritative. Single player client IS the server,
            // so this is fine there; a MP client would need to relay to the server.
            // Not worth building until HiveManager, which is server-side by design.
            if (!MyAPIGateway.Session.IsServer)
            {
                Echo("must be run on the server (single player or host) for now.");
                return;
            }

            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            var count = 1;
            if (parts.Length > 1 && !int.TryParse(parts[1], out count))
            {
                Echo("usage: /bug [count] [botSubtype]");
                return;
            }

            if (count < 1)
                count = 1;

            if (count > MaxPerCommand)
            {
                // NB: the engine also enforces MySession.TotalBotLimit, which we
                // cannot read from here. If spawns silently stop, that is why.
                Echo("clamped to " + MaxPerCommand + " per command.");
                count = MaxPerCommand;
            }

            var subtype = parts.Length > 2 ? parts[2] : DefaultBotSubtype;

            var player = MyAPIGateway.Session.Player;
            var character = player == null ? null : player.Character;
            if (character == null)
            {
                Echo("no player character - are you in spectator?");
                return;
            }

            var matrix = character.WorldMatrix;
            var origin = matrix.Translation + matrix.Forward * SpawnForwardOffset;

            var spawned = 0;
            var ids = new StringBuilder();

            for (var i = 0; i < count; i++)
            {
                // Fan them out sideways so they do not spawn inside each other.
                var offset = matrix.Right * ((i - (count - 1) / 2.0) * SpawnSpacing);
                var position = origin + offset;

                // 5-arg overload returns the entity ID; the 2-arg one returns void.
                var entityId = MyVisualScriptLogicProvider.SpawnBot(
                    subtype,
                    position,
                    matrix.Forward,
                    matrix.Up,
                    subtype + "_" + i);

                if (entityId != 0)
                {
                    spawned++;
                    if (ids.Length > 0) ids.Append(", ");
                    ids.Append(entityId);
                }
            }

            if (spawned == 0)
            {
                Echo("spawned 0 '" + subtype + "'. Check the subtype exists in Bots.sbc "
                     + "and look for definition errors in SpaceEngineers.log.");
            }
            else
            {
                Echo("spawned " + spawned + "/" + count + " '" + subtype + "'  ids: " + ids);
            }
        }

        /// <summary>
        /// Lists every character entity near the player, with its definition subtype,
        /// distance and position.
        ///
        /// Exists because "it says spawned but I see nothing" has several very
        /// different causes and guessing between them is slow:
        ///   - not listed at all      -> it never spawned, or died instantly
        ///   - listed, distance ~10m  -> it IS there and the problem is rendering
        ///   - listed, far away       -> spawn placement or a model origin offset
        ///   - listed, dead=True      -> it spawned and immediately died
        /// </summary>
        private void HandleWhere()
        {
            var player = MyAPIGateway.Session.Player;
            var character = player == null ? null : player.Character;
            if (character == null)
            {
                Echo("no player character.");
                return;
            }

            var origin = character.WorldMatrix.Translation;
            var sphere = new BoundingSphereD(origin, WhereScanRadius);
            var found = MyAPIGateway.Entities.GetEntitiesInSphere(ref sphere);

            if (found == null)
            {
                Echo("entity query returned nothing.");
                return;
            }

            var shown = 0;

            for (var i = 0; i < found.Count; i++)
            {
                var other = found[i] as IMyCharacter;
                if (other == null || other == character)
                    continue;

                var def = other.Definition as MyDefinitionBase;
                var subtype = def == null ? "?" : def.Id.SubtypeName;
                var position = other.GetPosition();

                Echo("  " + subtype
                     + "  " + Math.Round(Vector3D.Distance(origin, position)) + "m"
                     + "  dead=" + other.IsDead
                     + "  closed=" + other.MarkedForClose
                     + "  y-offset=" + Math.Round(Vector3D.Dot(position - origin, character.WorldMatrix.Up), 1) + "m");
                shown++;
            }

            found.Clear();

            if (shown == 0)
                Echo("no other characters within " + WhereScanRadius + "m.");
            else
                Echo(shown + " character(s) found. y-offset is height relative to you.");
        }

        private void HandleChatToggle(string text)
        {
            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length > 1)
            {
                var arg = parts[1].ToLowerInvariant();
                if (arg == "on" || arg == "off")
                {
                    BugLog.MirrorToChat = arg == "on";
                    Echo("log mirroring to chat " + (BugLog.MirrorToChat ? "ON" : "OFF")
                         + " (SpaceEngineers.log always gets everything either way)");
                    return;
                }
            }

            Echo("log mirroring is " + (BugLog.MirrorToChat ? "ON" : "OFF")
                 + ". Usage: /buglog [on|off]");
        }

        private void HandleWatch(string text)
        {
            var parts = text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length > 1)
            {
                var arg = parts[1].ToLowerInvariant();
                if (arg == "on" || arg == "off")
                {
                    EncounterWatcher.Enabled = arg == "on";
                    Echo("grid watch " + (EncounterWatcher.Enabled ? "ON" : "OFF")
                         + " - output goes to SpaceEngineers.log, tagged [BugColony] GRID");
                    return;
                }
            }

            Echo("grid watch is " + (EncounterWatcher.Enabled ? "ON" : "OFF")
                 + ". Usage: /watch [on|off]. Lines are written to SpaceEngineers.log, "
                 + "not chat - grid spawns are far too noisy for chat.");
        }

        /// <summary>
        /// Lists our loaded spawn group definitions and their flags.
        ///
        /// Separates the two ways step 3b can fail. If a group is missing or its flags
        /// are wrong, the definition never loaded and no amount of exploring will find
        /// one. If everything looks right here, the definitions are fine and the
        /// remaining question is purely whether the encounter roll has picked it yet.
        /// </summary>
        private void HandleSpawnGroups()
        {
            var shown = 0;

            foreach (var group in MyDefinitionManager.Static.GetSpawnGroupDefinitions())
            {
                if (group == null || group.Id.SubtypeName == null)
                    continue;

                if (group.Id.SubtypeName.IndexOf("Bug", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                var kind = group.IsPlanetaryEncounter ? "PLANETARY"
                         : group.IsGlobalEncounter ? "GLOBAL"
                         : group.IsEncounter ? "RANDOM"
                         : "(none - sub-encounter or unused)";

                var prefabs = "";
                if (group.Prefabs != null)
                {
                    for (var i = 0; i < group.Prefabs.Count; i++)
                    {
                        if (i > 0) prefabs += ", ";
                        prefabs += group.Prefabs[i].SubtypeId;
                    }
                }

                Echo("  " + group.Id.SubtypeName
                     + "  type=" + kind
                     + "  freq=" + group.Frequency
                     + "  prefabs=[" + prefabs + "]");
                shown++;
            }

            if (shown == 0)
                Echo("no Bug* spawn groups loaded - check SpawnGroups_BugColony.sbc parsed.");
            else
                Echo(shown + " Bug* spawn group(s) loaded.");
        }

        private void HandleHivePrefabSpawn()
        {
            if (!MyAPIGateway.Session.IsServer)
            {
                Echo("must be run on the server (single player or host).");
                return;
            }

            var player = MyAPIGateway.Session.Player;
            var character = player == null ? null : player.Character;
            if (character == null)
            {
                Echo("no player character - are you in spectator?");
                return;
            }

            var matrix = character.WorldMatrix;
            var position = matrix.Translation + matrix.Forward * HivePrefabDistance;

            var grids = new List<IMyCubeGrid>();

            // Asynchronous: the list is filled by the time the callback runs, not when
            // this returns. Reporting the count here would always print 0.
            MyAPIGateway.PrefabManager.SpawnPrefab(
                grids,
                HivePrefab,
                position,
                (Vector3)matrix.Forward,
                (Vector3)matrix.Up,
                Vector3.Zero,
                Vector3.Zero,
                null,
                SpawningOptions.None,
                false,
                () => Echo("prefab '" + HivePrefab + "' spawned " + grids.Count + " grid(s)."));

            Echo("spawning '" + HivePrefab + "' " + HivePrefabDistance + "m ahead...");
        }

        /// <summary>Kill switch. Despawns via every hive, then sweeps a wide sphere
        /// around the player as well - bugs chase, so a bug can end up outside the
        /// radius of the hive that spawned it, or outlive its hive entirely.</summary>
        private int PurgeAllBrood()
        {
            HiveRegistry.GetHives(_hiveScratch);

            var total = 0;
            for (var i = 0; i < _hiveScratch.Count; i++)
                total += _hiveScratch[i].DespawnBrood();

            var player = MyAPIGateway.Session.Player;
            if (player != null && player.Character != null)
            {
                total += BugUtil.RemoveBugsInSphere(
                    player.Character.WorldMatrix.Translation,
                    PlayerPurgeRadius,
                    HiveManager.BugSubtype);
            }

            return total;
        }

        private static void Echo(string message)
        {
            MyAPIGateway.Utilities.ShowMessage("BugColony", message);
        }
    }
}

