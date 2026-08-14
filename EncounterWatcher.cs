using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace BugColony
{
    /// <summary>
    /// Logs every cube grid that appears in the world.
    ///
    /// Purpose: when you go looking for a planetary encounter and find nothing, that
    /// result is ambiguous. Either encounters are not firing at all (wrong world
    /// setting, definition rejected) or they are firing and the roll simply never
    /// picks ours. Those need completely different fixes, and "I flew around and saw
    /// nothing" cannot tell them apart.
    ///
    /// With this on, the log answers it directly:
    ///   - no GRID lines at all           -> encounters are not firing. Check
    ///                                       Enable Planetary Encounters / Global
    ///                                       Encounter Cap.
    ///   - GRID lines but never ours      -> encounters fire, our group is not being
    ///                                       picked. Suspect the definition or its
    ///                                       placement constraints.
    ///   - a GRID line immediately
    ///     followed by "hive registered"  -> ours spawned. Success.
    ///
    /// Correlating with the existing "hive registered" line is deliberate - it avoids
    /// scanning blocks here, and HiveHeart already logs itself.
    ///
    /// Diagnostic scaffolding. Delete along with BugColonyCommands.
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation)]
    public class EncounterWatcher : MySessionComponentBase
    {
        /// <summary>Frames to wait before reporting a grid. A grid is added to the
        /// world BEFORE its blocks are populated, so reporting on the add event
        /// itself would log "0 blocks" for everything.</summary>
        private const int ReportDelayFrames = 60;

        public static bool Enabled = true;

        private bool _hooked;
        private int _seen;

        private readonly List<PendingGrid> _pending = new List<PendingGrid>();
        private readonly List<IMyPlayer> _players = new List<IMyPlayer>();
        private readonly List<IMySlimBlock> _blockScratch = new List<IMySlimBlock>();

        private struct PendingGrid
        {
            public IMyCubeGrid Grid;
            public int FramesLeft;
        }

        public override void LoadData()
        {
            if (!MyAPIGateway.Session.IsServer)
                return;

            MyAPIGateway.Entities.OnEntityAdd += OnEntityAdd;
            _hooked = true;
        }

        protected override void UnloadData()
        {
            if (_hooked)
            {
                MyAPIGateway.Entities.OnEntityAdd -= OnEntityAdd;
                _hooked = false;
            }

            _pending.Clear();
        }

        private void OnEntityAdd(IMyEntity entity)
        {
            if (!Enabled)
                return;

            var grid = entity as IMyCubeGrid;
            if (grid == null)
                return;

            _pending.Add(new PendingGrid { Grid = grid, FramesLeft = ReportDelayFrames });
        }

        public override void UpdateBeforeSimulation()
        {
            if (_pending.Count == 0)
                return;

            for (var i = _pending.Count - 1; i >= 0; i--)
            {
                var item = _pending[i];

                if (--item.FramesLeft > 0)
                {
                    _pending[i] = item;
                    continue;
                }

                _pending.RemoveAt(i);

                try
                {
                    Report(item.Grid);
                }
                catch (Exception e)
                {
                    BugLog.Write("grid report failed: " + e.Message);
                }
            }
        }

        private void Report(IMyCubeGrid grid)
        {
            if (grid == null || grid.MarkedForClose)
                return;

            _seen++;

            var blocks = 0;
            try
            {
                _blockScratch.Clear();
                grid.GetBlocks(_blockScratch);
                blocks = _blockScratch.Count;
                _blockScratch.Clear();
            }
            catch
            {
                // Not fatal - the count is nice to have, the sighting is the point.
            }

            var position = grid.GetPosition();

            BugLog.Write(
                "GRID #" + _seen
                + " '" + (grid.DisplayName ?? "?") + "'"
                + " blocks=" + blocks
                + " size=" + grid.GridSizeEnum
                + " static=" + grid.IsStatic
                + " owner=" + DescribeOwner(grid)
                + " dist=" + Math.Round(DistanceToNearestPlayer(position)) + "m"
                + " at " + Vector3D.Round(position, 0));
        }

        /// <summary>Faction tag of the grid's majority owner. Encounters spawn owned by
        /// a faction, so this is the quickest way to tell an encounter apart from
        /// something the player built - and ours should read SPID.</summary>
        private string DescribeOwner(IMyCubeGrid grid)
        {
            try
            {
                var owners = grid.BigOwners;
                if (owners == null || owners.Count == 0)
                    return "unowned";

                var faction = MyAPIGateway.Session.Factions.TryGetPlayerFaction(owners[0]);
                return faction == null ? "id:" + owners[0] : faction.Tag;
            }
            catch
            {
                return "?";
            }
        }

        private double DistanceToNearestPlayer(Vector3D position)
        {
            _players.Clear();
            MyAPIGateway.Players.GetPlayers(_players);

            var best = double.MaxValue;

            for (var i = 0; i < _players.Count; i++)
            {
                var character = _players[i] == null ? null : _players[i].Character;
                if (character == null)
                    continue;

                var d = Vector3D.Distance(position, character.WorldMatrix.Translation);
                if (d < best)
                    best = d;
            }

            return best == double.MaxValue ? -1.0 : best;
        }
    }
}
