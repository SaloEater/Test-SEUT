using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.Components;
using VRage.Game.ModAPI;
using VRage.ModAPI;
using VRageMath;

namespace BugColony
{
    /// <summary>
    /// DIAGNOSTIC ONLY - delete with the rest of the scaffolding before release.
    ///
    /// THE QUESTION THIS ANSWERS
    ///
    /// BlackWidow moves across the ground but never leaves the Idle animation
    /// state. Its animation controller switches Idle -> Walk on `speed > 0.1`,
    /// which is exactly what vanilla AC_Spider uses (same variable, same 0.1/0.05
    /// thresholds), and the walk clip is confirmed present in the .mwm under
    /// precisely the name the controller quotes. Idle plays, so the model, the
    /// skeleton binding and the controller all work.
    ///
    /// So `speed` is genuinely sitting at 0 while the creature is visibly moving.
    /// Two very different causes produce that, and they need opposite fixes:
    ///
    ///   A. The bot is being TRANSLATED rather than walking. The behaviour tree
    ///      uses GotoTargetNoPathfinding; if that sets the entity's position
    ///      directly instead of driving locomotion, the character never acquires
    ///      velocity and `speed` is CORRECTLY 0. The animation is not broken at
    ///      all - the movement is. Fix belongs in the behaviour tree.
    ///
    ///   B. The character has real physics velocity but it is not reaching the
    ///      animation controller. Fix belongs in the character definition.
    ///
    /// Reasoning cannot separate these; measuring can. This samples both numbers:
    ///
    ///   vel    - Physics.LinearVelocity magnitude, what the engine thinks it is
    ///   obs    - OBSERVED speed, (position now - position last sample) / elapsed
    ///
    /// READING THE OUTPUT
    ///
    ///   obs > 0 and vel ~ 0    -> cause A. Position is being written directly,
    ///                             bypassing physics. `speed` has nothing to read.
    ///   obs > 0 and vel ~ obs  -> cause B. Movement is real physics; the fault is
    ///                             between the character and its controller.
    ///   obs ~ 0 and vel ~ 0    -> it is not actually moving during this sample;
    ///                             the earlier "goes in a random direction" was the
    ///                             one-shot travel before the tree deadlocked.
    ///   physics=null           -> no physics body; explains everything at once.
    ///
    /// Usage:  /bugspeed on | off      (off by default; costs nothing when off)
    /// </summary>
    [MySessionComponentDescriptor(MyUpdateOrder.AfterSimulation)]
    public class BugSpeedProbe : MySessionComponentBase
    {
        /// <summary>Sample interval. 60 ticks = ~1s, slow enough to read in chat.</summary>
        private const int SampleIntervalTicks = 60;

        /// <summary>Seconds per sample, used to turn position delta into a speed.</summary>
        private const double SampleSeconds = SampleIntervalTicks / 60.0;

        /// <summary>Subtypes worth probing. BugDrone is included as the CONTROL: it
        /// uses the vanilla spider model and controller, so if it shows the same
        /// numbers the cause is the AI, not our art.</summary>
        private static readonly string[] ProbedSubtypes = { "BlackWidow", "BugDrone" };

        public static bool Enabled;

        private int _tick;
        private readonly Dictionary<long, Vector3D> _lastPosition = new Dictionary<long, Vector3D>();
        private readonly List<IMyEntity> _scratch = new List<IMyEntity>();

        public override void UpdateAfterSimulation()
        {
            if (!Enabled || MyAPIGateway.Session == null)
                return;

            if (++_tick < SampleIntervalTicks)
                return;
            _tick = 0;

            _scratch.Clear();
            MyAPIGateway.Entities.GetEntities(null, e =>
            {
                for (var i = 0; i < ProbedSubtypes.Length; i++)
                {
                    if (BugUtil.IsBug(e, ProbedSubtypes[i]))
                    {
                        _scratch.Add(e);
                        break;
                    }
                }
                return false; // we collect via the predicate; never build the list
            });

            for (var i = 0; i < _scratch.Count; i++)
                Sample(_scratch[i]);
        }

        private void Sample(IMyEntity entity)
        {
            var character = entity as IMyCharacter;
            if (character == null || entity.MarkedForClose || entity.Closed)
                return;

            var id = entity.EntityId;
            var position = entity.GetPosition();

            // Observed speed needs a previous sample; first sighting only records.
            Vector3D previous;
            var haveP = _lastPosition.TryGetValue(id, out previous);
            _lastPosition[id] = position;
            if (!haveP)
                return;

            var observed = Vector3D.Distance(position, previous) / SampleSeconds;

            var physics = entity.Physics;
            var velocity = physics == null ? -1.0 : physics.LinearVelocity.Length();

            // Only report when something is actually happening. A stationary bug
            // logging 0.00 every second buries the interesting lines.
            if (observed < 0.05 && velocity < 0.05)
                return;

            var subtype = "?";
            var definition = character.Definition as MyDefinitionBase;
            if (definition != null)
                subtype = definition.Id.SubtypeName;

            BugLog.Write(string.Format(
                "speed {0} #{1}  obs={2:0.00} m/s  vel={3}  -> {4}",
                subtype,
                id,
                observed,
                physics == null ? "NO PHYSICS BODY" : velocity.ToString("0.00"),
                Diagnose(observed, velocity, physics == null)));
        }

        /// <summary>Turns the two numbers into the conclusion, so the answer does not
        /// have to be re-derived from raw figures later.</summary>
        private static string Diagnose(double observed, double velocity, bool noPhysics)
        {
            if (noPhysics)
                return "no physics body at all";
            if (observed > 0.3 && velocity < 0.1)
                return "TRANSLATED, not walking (cause A - fix the behaviour tree)";
            if (observed > 0.3 && velocity > 0.3)
                return "real physics movement (cause B - fix character/controller)";
            return "inconclusive this sample";
        }

        protected override void UnloadData()
        {
            _lastPosition.Clear();
            Enabled = false;
        }
    }
}
