using System;
using System.Collections.Generic;
using Sandbox.ModAPI;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Game.ModAPI.Interfaces;
using VRage.ModAPI;
using VRage.Utils;
using VRageMath;

namespace BugColony
{
    /// <summary>
    /// Identification and removal helpers for bug characters.
    ///
    /// Exists because removal cannot rely on our own bookkeeping alone:
    ///   - MyVisualScriptLogicProvider.SpawnBot returns a long whose meaning is
    ///     undocumented. If it is not an entity ID, every tracked ID fails lookup,
    ///     the brood list silently empties, and hives spawn forever.
    ///   - IMyCharacter.Kill(object) takes an undocumented parameter and may no-op
    ///     on null.
    /// So: try several kill routes, and back tracked removal with a spatial sweep
    /// that depends on nothing we recorded at spawn time.
    /// </summary>
    public static class BugUtil
    {
        /// <summary>True if the entity is a character built from the given character
        /// subtype. Identifies our bugs without relying on anything we stored.</summary>
        public static bool IsBug(IMyEntity entity, string characterSubtype)
        {
            var character = entity as IMyCharacter;
            if (character == null)
                return false;

            var definition = character.Definition as MyDefinitionBase;
            if (definition == null)
                return false;

            return string.Equals(definition.Id.SubtypeName, characterSubtype,
                                 StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>True once the entity is gone or dying, and so should leave the books.</summary>
        public static bool IsGoneOrDying(IMyEntity entity)
        {
            if (entity == null || entity.MarkedForClose || entity.Closed)
                return true;

            var character = entity as IMyCharacter;
            return character != null && character.IsDead;
        }

        /// <summary>
        /// Removes a bug. Returns true if it is now dead or gone.
        ///
        /// DO NOT use IMyCharacter.Kill(null) here. Its killData parameter is
        /// documented only as System.Object, and passing null throws
        /// NullReferenceException - confirmed from SpaceEngineers.log:
        ///     [BugColony] despawn failed for 90220705547617319:
        ///     Object reference not set to an instance of an object.
        /// That was the original despawn bug. DoDamage has a fully specified
        /// signature and reaches the same death pipeline.
        ///
        /// Damage first, Close() only as a fallback: our bot definition sets
        /// RemoveAfterDeath=true, so dying unwinds the AI bookkeeping properly,
        /// whereas Close() removes the entity behind the AI system's back and risks
        /// leaking bot handles against MySession.TotalBotLimit.
        /// </summary>
        public static bool Remove(IMyEntity entity)
        {
            if (entity == null)
                return false;

            if (IsGoneOrDying(entity))
                return true;

            // 1. Overwhelming damage through the normal death pipeline.
            try
            {
                var destroyable = entity as IMyDestroyableObject;
                if (destroyable != null)
                {
                    destroyable.DoDamage(100000f, MyDamageType.Unknown, true, null, 0L, 0L);
                    if (IsGoneOrDying(entity))
                        return true;
                }
            }
            catch (Exception e)
            {
                BugLog.Write("DoDamage() threw: " + e.Message);
            }

            // 2. Blunt removal. See the note above about bot handles.
            try
            {
                entity.Close();
                return true;
            }
            catch (Exception e)
            {
                BugLog.Write("Close() threw: " + e.Message);
                return false;
            }
        }

        /// <summary>
        /// Kills every bug character within the sphere, regardless of whether we were
        /// tracking it. This is the authoritative removal path - it works even if our
        /// spawn-time IDs turned out to be meaningless.
        /// </summary>
        public static int RemoveBugsInSphere(Vector3D center, double radius, string characterSubtype)
        {
            var sphere = new BoundingSphereD(center, radius);
            var found = MyAPIGateway.Entities.GetEntitiesInSphere(ref sphere);

            if (found == null)
                return 0;

            var removed = 0;

            for (var i = 0; i < found.Count; i++)
            {
                var entity = found[i];
                if (!IsBug(entity, characterSubtype))
                    continue;

                // Skip anything already dead or dying rather than counting it. A
                // caller that killed its tracked brood immediately before sweeping
                // would otherwise find those fresh corpses here and count them a
                // second time - which is exactly what "6 tracked, 6 swept" was.
                // Inflated numbers here would hide a real leak.
                if (IsGoneOrDying(entity))
                    continue;

                if (Remove(entity))
                    removed++;
            }

            // GetEntitiesInSphere hands back a shared/pooled list in some builds.
            // Clearing it is the conventional courtesy.
            found.Clear();

            return removed;
        }
    }
}
