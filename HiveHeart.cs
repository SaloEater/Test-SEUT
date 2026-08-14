using System;
using System.Collections.Generic;
using Sandbox.Common.ObjectBuilders;
using Sandbox.Game;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRage.ObjectBuilders;
using VRage.Utils;
using VRageMath;

namespace BugColony
{
    /// <summary>
    /// Process-wide registry of every live Hive Heart.
    ///
    /// HiveManager reads this instead of scanning entities. Registration happens in
    /// HiveHeart.OnAddedToScene, so the list is maintained incrementally and is
    /// always current - no per-tick entity sweeps.
    ///
    /// WARNING: this is static state in a mod. Statics survive a world unload inside
    /// the same game process, so a stale hive from the previous world will leak into
    /// the next one unless Reset() is called. BugColonyCommands.UnloadData calls it.
    /// Do not remove that call.
    /// </summary>
    public static class HiveRegistry
    {
        private static readonly List<HiveHeart> _hives = new List<HiveHeart>();

        public static int Count { get { return _hives.Count; } }

        public static void Register(HiveHeart hive)
        {
            if (hive == null || _hives.Contains(hive))
                return;

            _hives.Add(hive);
            BugLog.Write(
                "hive registered: " + hive.HiveId + " (total " + _hives.Count + ")");
        }

        public static void Unregister(HiveHeart hive)
        {
            if (hive == null)
                return;

            if (_hives.Remove(hive))
                BugLog.Write(
                    "hive unregistered: " + hive.HiveId + " (total " + _hives.Count + ")");
        }

        /// <summary>Copies the live hives into the caller's list. Never hand out the
        /// backing list - callers would see it mutate mid-iteration as hives die.</summary>
        public static void GetHives(List<HiveHeart> output)
        {
            output.Clear();
            output.AddRange(_hives);
        }

        /// <summary>Must be called on session unload. See the class warning.</summary>
        public static void Reset()
        {
            for (var i = 0; i < _hives.Count; i++)
                _hives[i].ForgetBrood();

            _hives.Clear();
        }
    }

    /// <summary>
    /// Per-block state and behaviour for the Hive Heart.
    ///
    /// This component does NOT tick itself. HiveManager is the single tick source and
    /// calls into here, so that the player list is fetched once per tick globally
    /// rather than once per hive. Consequence: if HiveManager is not running, hives
    /// do nothing - which is the honest failure mode.
    ///
    /// The descriptor's third argument is the block SubtypeId from
    /// CubeBlocks_BugColony.sbc.
    /// </summary>
    [MyEntityComponentDescriptor(typeof(MyObjectBuilder_UpgradeModule), false, "HiveHeart")]
    public class HiveHeart : MyGameLogicComponent
    {
        private IMyCubeBlock _block;
        private IMyFunctionalBlock _functional;

        /// <summary>Entity IDs of bugs this hive spawned and still believes are alive.
        /// Stored as IDs rather than entity references so a bug removed by any other
        /// means (killed by the player, engine cleanup) simply fails lookup and gets
        /// pruned, instead of leaving us holding a dead object.</summary>
        private readonly List<long> _brood = new List<long>();

        private readonly Random _random = new Random();

        private int _cooldown;
        private int _ticks;
        private bool _aggro;
        private bool _returnValueVerified;

        public long HiveId
        {
            get { return _block == null ? 0L : _block.EntityId; }
        }

        public Vector3D Position
        {
            get { return _block == null ? Vector3D.Zero : _block.GetPosition(); }
        }

        public int BroodCount { get { return _brood.Count; } }
        public int Cooldown { get { return _cooldown; } }
        public int Ticks { get { return _ticks; } }
        public bool IsAggro { get { return _aggro; } }

        /// <summary>Powered, enabled, and built. An inoperative hive neither spawns
        /// nor holds its brood.</summary>
        public bool IsOperational
        {
            get
            {
                return _block != null
                    && _functional != null
                    && _functional.Enabled
                    && _block.IsFunctional
                    && _block.IsWorking;
            }
        }

        public string GridName
        {
            get
            {
                if (_block == null || _block.CubeGrid == null)
                    return "?";
                return _block.CubeGrid.DisplayName ?? "?";
            }
        }

        public override void Init(MyObjectBuilder_EntityBase objectBuilder)
        {
            base.Init(objectBuilder);

            _block = Entity as IMyCubeBlock;
            _functional = Entity as IMyFunctionalBlock;

            // No self-update. HiveManager drives us. See the class comment.
            NeedsUpdate = MyEntityUpdateEnum.NONE;
        }

        public override void OnAddedToScene()
        {
            base.OnAddedToScene();
            HiveRegistry.Register(this);
        }

        public override void OnRemovedFromScene()
        {
            // A destroyed hive takes its brood with it. Without this, killing a hive
            // would orphan its bugs permanently - nothing else tracks them.
            DespawnBrood();
            HiveRegistry.Unregister(this);
            base.OnRemovedFromScene();
        }

        public override void Close()
        {
            // Belt and braces: OnRemovedFromScene is the normal path, but Close can
            // fire without it in some teardown orders. Unregister is idempotent.
            HiveRegistry.Unregister(this);
            base.Close();
        }

        // ---------------------------------------------------------------- driven

        /// <summary>Called by HiveManager once per hive tick, before any decisions.</summary>
        public void Tick()
        {
            _ticks++;
            if (_cooldown > 0)
                _cooldown--;
        }

        public void SetAggro(bool aggro)
        {
            _aggro = aggro;
        }

        /// <summary>Drops entity IDs whose entity no longer exists. Cheap, and it is
        /// how bugs killed by the player leave the books.</summary>
        public void PruneBrood()
        {
            for (var i = _brood.Count - 1; i >= 0; i--)
            {
                IMyEntity entity;
                if (!MyAPIGateway.Entities.TryGetEntityById(_brood[i], out entity)
                    || BugUtil.IsGoneOrDying(entity))
                {
                    // Note: dead-but-not-yet-removed counts as gone. RemoveAfterDeath
                    // clears the corpse shortly after; holding the slot until then
                    // would stall the hive for no reason.
                    _brood.RemoveAt(i);
                }
            }
        }

        /// <summary>Spawns up to <paramref name="count"/> bugs around the hive, facing
        /// the given position. Returns how many actually spawned.</summary>
        public int SpawnWave(string botSubtype, int count, Vector3D lookToward, int cooldownTicks)
        {
            if (count <= 0)
                return 0;

            var origin = Position;
            var spawned = 0;

            // Use the hive block's own up rather than world up. On a planet the hive
            // grid is aligned to gravity, so this keeps bugs standing upright instead
            // of spawning tilted relative to the surface.
            var hiveMatrix = _block.WorldMatrix;
            var up = hiveMatrix.Up;

            for (var i = 0; i < count; i++)
            {
                var position = origin + RandomOffsetAround(hiveMatrix, 6.0, 12.0);

                var forward = lookToward - position;
                if (forward.LengthSquared() < 1.0)
                    forward = hiveMatrix.Forward;
                forward.Normalize();

                var id = MyVisualScriptLogicProvider.SpawnBot(
                    botSubtype, position, forward, up, "hive" + HiveId + "_" + i);

                if (id == 0)
                    continue;

                spawned++;
                _brood.Add(id);

                // DIAGNOSTIC: SpawnBot's return value is an undocumented long. If it is
                // not an entity ID, every lookup fails, the brood list empties on the
                // next prune, and the hive spawns without limit. Check once per spawn
                // and say so loudly rather than failing silently.
                if (!_returnValueVerified)
                {
                    _returnValueVerified = true;

                    IMyEntity check;
                    if (MyAPIGateway.Entities.TryGetEntityById(id, out check) && check != null)
                    {
                        BugLog.Write(
                            "SpawnBot return IS an entity id (" + id + ", "
                            + check.GetType().Name + ") - brood tracking is sound.");
                    }
                    else
                    {
                        BugLog.Write(
                            "WARNING: SpawnBot returned " + id + " which does NOT "
                            + "resolve to an entity. Brood tracking by id is broken; removal "
                            + "will fall back to the spatial sweep and caps will not hold.");
                    }
                }
            }

            if (spawned > 0)
                _cooldown = cooldownTicks;

            return spawned;
        }

        /// <summary>Kills every tracked bug. Kill rather than Close: the bot definition
        /// sets RemoveAfterDeath=true, so killing routes through the engine's own
        /// teardown and unwinds the AI bookkeeping. A raw Close() risks leaking bot
        /// handles against MySession.TotalBotLimit, which we cannot read to check.</summary>
        public int DespawnBrood()
        {
            // Pass 1: everything we think we own.
            var tracked = 0;
            for (var i = 0; i < _brood.Count; i++)
            {
                IMyEntity entity;
                if (!MyAPIGateway.Entities.TryGetEntityById(_brood[i], out entity))
                    continue;

                if (BugUtil.Remove(entity))
                    tracked++;
            }

            _brood.Clear();

            // Pass 2: anything we do NOT think we own but which is a bug near this
            // hive. This is what actually saves us if SpawnBot's return value is not
            // an entity id - pass 1 would find nothing and pass 2 does the real work.
            var swept = BugUtil.RemoveBugsInSphere(
                Position, HiveManager.HiveClaimRadius, HiveManager.BugSubtype);

            if (tracked > 0 || swept > 0)
                BugLog.Write(
                    "hive " + HiveId + " despawn: " + tracked + " tracked, "
                    + swept + " swept");

            _cooldown = 0;
            _aggro = false;
            return tracked + swept;
        }

        /// <summary>Drops tracking without touching the entities. Only for session
        /// teardown, where killing entities is both pointless and unsafe.</summary>
        public void ForgetBrood()
        {
            _brood.Clear();
        }

        public bool CanAdopt
        {
            get { return _brood.Count < HiveManager.MaxBroodPerHive; }
        }

        /// <summary>
        /// Takes ownership of an existing bug this hive did not spawn this session.
        ///
        /// This is how brood survives a save/load. We deliberately do NOT serialise
        /// the id list: re-deriving ownership from what is actually in the world is
        /// self-healing, and copes with cases a saved list cannot - a bug that
        /// wandered, a hive destroyed while the world was unloaded, or ids that did
        /// not survive the round trip. Nothing to version, nothing to migrate.
        /// </summary>
        public bool Adopt(long entityId)
        {
            if (!CanAdopt || _brood.Contains(entityId))
                return false;

            _brood.Add(entityId);
            return true;
        }

        /// <summary>A random point on the ring around the hive, in the hive's own
        /// horizontal plane (forward/right), so the ring lies along the ground rather
        /// than through it when the hive sits on a planet surface.</summary>
        private Vector3D RandomOffsetAround(MatrixD hiveMatrix, double min, double max)
        {
            var angle = _random.NextDouble() * Math.PI * 2.0;
            var radius = min + _random.NextDouble() * (max - min);

            return hiveMatrix.Forward * (Math.Cos(angle) * radius)
                 + hiveMatrix.Right * (Math.Sin(angle) * radius);
        }
    }
}
