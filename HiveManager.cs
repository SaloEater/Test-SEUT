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
    /// The single tick source and decision maker for all hives.
    ///
    /// Why a session component rather than per-block logic: the player list is
    /// fetched ONCE per tick here and shared across every hive. With per-block
    /// ticking, twenty hives would mean twenty player sweeps per tick. It also gives
    /// one place to enforce a global brood cap, and it is where the MegaHive -> Hive
    /// hierarchy will live.
    ///
    /// Server-authoritative. Clients never make hive decisions.
    ///
    /// NOT YET IMPLEMENTED (deliberately deferred):
    ///   - persistence across save/load (brood is forgotten on reload; hives restart cold)
    ///   - MegaHive -> Hive parent linking
    ///   - multiplayer packet sync for client-side effects
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation)]
    public class HiveManager : MySessionComponentBase
    {
        // ------------------------------------------------------------ tuning knobs

        /// <summary>Player within this range of a hive wakes it up.</summary>
        public const double AggroRadius = 150.0;

        /// <summary>Brood is despawned once the nearest player is beyond this.
        /// Must be comfortably larger than AggroRadius - the gap is hysteresis, and
        /// without it a player loitering on the boundary would thrash the hive
        /// between spawning and despawning every tick.</summary>
        public const double DespawnRadius = 250.0;

        /// <summary>Live bugs one hive may have out at once.</summary>
        public const int MaxBroodPerHive = 6;

        /// <summary>Bugs released per wave.</summary>
        public const int WaveSize = 2;

        /// <summary>Hive ticks between waves. One tick is ~1.66s, so 6 is ~10s.</summary>
        public const int WaveCooldownTicks = 6;

        /// <summary>Ceiling across ALL hives. Exists because MySession.TotalBotLimit is
        /// an engine cap we cannot read from a mod - if we blow through it, spawning
        /// fails silently and is miserable to diagnose. Keep this well under it.</summary>
        public const int GlobalBroodCap = 40;

        public const string BugSubtype = "BugDrone";

        /// <summary>How far from a hive a bug may be and still be considered its own.
        /// Used both by the fallback despawn sweep and by startup adoption. Wider than
        /// the spawn ring because bugs chase players away from the hive.</summary>
        public const double HiveClaimRadius = 300.0;

        /// <summary>Hive ticks to wait after load before reconciling orphans. Entities
        /// stream in asynchronously, so sweeping immediately would see a half-loaded
        /// world and delete bugs whose hive had not registered yet.</summary>
        private const int ReconcileDelayTicks = 3;

        /// <summary>Frames between hive ticks. 100 frames is ~1.66s. Hive decisions do
        /// not need to be faster, and per-frame logic across many hives would be a
        /// dedicated-server killer.</summary>
        private const int FramesPerHiveTick = 100;

        // ------------------------------------------------------------------ state

        private int _frame;
        private bool _enabled = true;
        private bool _reconciled;
        private int _reconcileCountdown = ReconcileDelayTicks;

        private readonly List<IMyPlayer> _players = new List<IMyPlayer>();
        private readonly List<HiveHeart> _hives = new List<HiveHeart>();

        public static HiveManager Instance { get; private set; }

        public int LastGlobalBrood { get; private set; }
        public bool Enabled { get { return _enabled; } set { _enabled = value; } }

        public override void LoadData()
        {
            Instance = this;
        }

        protected override void UnloadData()
        {
            Instance = null;
        }

        public override void UpdateBeforeSimulation()
        {
            if (!MyAPIGateway.Session.IsServer)
                return;

            if (++_frame < FramesPerHiveTick)
                return;

            _frame = 0;

            if (!_enabled)
                return;

            try
            {
                TickHives();
            }
            catch (Exception e)
            {
                // A throw here would repeat every tick forever. Log once per tick and
                // keep the session alive rather than spamming a crash.
                BugLog.Write("HiveManager tick failed: " + e);
            }
        }

        private void TickHives()
        {
            // Runs once per session, before any hive decisions. Note this happens even
            // when there are no hives at all - in that case every bug in the world is
            // by definition an orphan and must go.
            if (!_reconciled)
            {
                if (_reconcileCountdown-- > 0)
                    return;

                _reconciled = true;
                ReconcileOrphans();
            }

            HiveRegistry.GetHives(_hives);
            if (_hives.Count == 0)
            {
                LastGlobalBrood = 0;
                return;
            }

            _players.Clear();
            MyAPIGateway.Players.GetPlayers(_players);

            // Prune first, then count. Doing it in one pass up front means the global
            // cap is computed from live bugs only, and every hive below sees the same
            // consistent number.
            var globalBrood = 0;
            for (var i = 0; i < _hives.Count; i++)
            {
                _hives[i].PruneBrood();
                globalBrood += _hives[i].BroodCount;
            }

            for (var i = 0; i < _hives.Count; i++)
            {
                var hive = _hives[i];
                hive.Tick();

                double distance;
                var target = FindNearestPlayerPosition(hive.Position, out distance);

                // An unpowered or broken hive releases its brood and goes quiet.
                if (!hive.IsOperational)
                {
                    if (hive.BroodCount > 0)
                        globalBrood -= hive.DespawnBrood();
                    continue;
                }

                // Nobody around at all, or everyone has left.
                if (!target.HasValue || distance > DespawnRadius)
                {
                    if (hive.BroodCount > 0)
                    {
                        var removed = hive.DespawnBrood();
                        globalBrood -= removed;
                        BugLog.Write(
                            "hive " + hive.HiveId + " despawned " + removed + " (player left)");
                    }
                    hive.SetAggro(false);
                    continue;
                }

                // Between AggroRadius and DespawnRadius: hold. Keep what is already out,
                // but release nothing new. This is the hysteresis band.
                if (distance > AggroRadius)
                    continue;

                hive.SetAggro(true);

                if (hive.Cooldown > 0)
                    continue;

                var room = Math.Min(
                    MaxBroodPerHive - hive.BroodCount,
                    GlobalBroodCap - globalBrood);

                if (room <= 0)
                    continue;

                var wave = Math.Min(WaveSize, room);
                var spawned = hive.SpawnWave(BugSubtype, wave, target.Value, WaveCooldownTicks);
                globalBrood += spawned;

                if (spawned < wave)
                    BugLog.Write(
                        "hive " + hive.HiveId + " wanted " + wave
                        + " but spawned " + spawned + " - possible engine bot cap");
            }

            LastGlobalBrood = globalBrood;
        }

        /// <summary>
        /// One-shot pass over every bug in the world after load.
        ///
        /// The problem it solves: brood tracking lives in memory only, so on reload
        /// hives come back with empty broods while their bugs are still in the save.
        /// Those bugs would be owned by nobody, never despawned, and would count
        /// against the engine's bot limit forever - accumulating with every reload.
        ///
        /// Each bug is handed to the nearest hive with room; anything unclaimed is
        /// removed. That restores ownership without serialising anything.
        /// </summary>
        private void ReconcileOrphans()
        {
            var found = new HashSet<IMyEntity>();

            try
            {
                MyAPIGateway.Entities.GetEntities(found, e => BugUtil.IsBug(e, BugSubtype));
            }
            catch (Exception e)
            {
                BugLog.Write("orphan scan failed: " + e);
                return;
            }

            if (found.Count == 0)
                return;

            HiveRegistry.GetHives(_hives);

            var adopted = 0;
            var removed = 0;

            foreach (var entity in found)
            {
                if (BugUtil.IsGoneOrDying(entity))
                    continue;

                var hive = FindClaimingHive(entity.GetPosition());

                if (hive != null && hive.Adopt(entity.EntityId))
                    adopted++;
                else if (BugUtil.Remove(entity))
                    removed++;
            }

            BugLog.Write(
                "startup reconcile: " + found.Count + " bug(s) found, "
                + adopted + " adopted, " + removed + " orphan(s) removed");
        }

        /// <summary>Nearest operational hive with room, within claim range.</summary>
        private HiveHeart FindClaimingHive(Vector3D position)
        {
            HiveHeart best = null;
            var bestSq = HiveClaimRadius * HiveClaimRadius;

            for (var i = 0; i < _hives.Count; i++)
            {
                var hive = _hives[i];
                if (!hive.IsOperational || !hive.CanAdopt)
                    continue;

                var distanceSq = Vector3D.DistanceSquared(position, hive.Position);
                if (distanceSq <= bestSq)
                {
                    bestSq = distanceSq;
                    best = hive;
                }
            }

            return best;
        }

        /// <summary>Nearest living player character to a point. Returns null if there
        /// are no valid player characters at all (everyone dead or in spectator).</summary>
        private Vector3D? FindNearestPlayerPosition(Vector3D origin, out double distance)
        {
            Vector3D? best = null;
            var bestSq = double.MaxValue;

            for (var i = 0; i < _players.Count; i++)
            {
                var player = _players[i];
                if (player == null)
                    continue;

                var character = player.Character;
                if (character == null || character.IsDead)
                    continue;

                var position = character.WorldMatrix.Translation;
                var distanceSq = Vector3D.DistanceSquared(origin, position);

                if (distanceSq < bestSq)
                {
                    bestSq = distanceSq;
                    best = position;
                }
            }

            distance = best.HasValue ? Math.Sqrt(bestSq) : double.MaxValue;
            return best;
        }
    }
}
