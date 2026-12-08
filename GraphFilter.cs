using System.Collections.Generic;
using Game.Common;
using Game.Pathfind;
using Game.SceneFlow;
using Unity.Collections;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;

namespace CenterlineGuard
{
    internal static class GraphFilter
    {
        private const PathMethod Motor = PathMethod.Road | PathMethod.MediumRoad | PathMethod.Taxi | PathMethod.Offroad;
        private sealed class City
        {
            internal readonly HashSet<Entity> Blocked = new HashSet<Entity>();
            internal uint Revision;
        }
        private static readonly Dictionary<World, City> Cities = new Dictionary<World, City>();

        internal static HashSet<Entity> GetBlocked(World world) =>
            Cities.TryGetValue(world, out var city) ? city.Blocked : null;

        internal static uint GetRevision(World world) =>
            Cities.TryGetValue(world, out var city) ? city.Revision : 0;

        internal static void ClearWorld(PathfindQueueSystem __instance) => Cities.Remove(__instance.World);

        private static City GetCity(World world)
        {
            if (!Cities.TryGetValue(world, out var city))
                Cities.Add(world, city = new City());
            return city;
        }

        internal static void StripMotor(ref PathSpecification primary, ref PathSpecification secondary)
        {
            primary.m_Methods &= ~Motor;
            secondary.m_Methods &= ~Motor;
        }

        // Create and update have different native row types; both are filled by a
        // vanilla producer job. Rewrite its transient graph input before the
        // pathfinder consumes it. The saved lanes and their rules stay vanilla.
        internal static void Enqueue(PathfindQueueSystem system, CreateAction action, JobHandle dependencies)
        {
            dependencies.Complete();
            var city = GetCity(system.World);
            CenterlineGeometry geometry = null;
            var rows = action.m_CreateData;
            List<int> restrictions = null;
            bool changed = false;
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                PathMethod primary = row.m_Specification.m_Methods;
                PathMethod secondary = row.m_SecondarySpecification.m_Methods;
                if (!Filter(system, ref geometry, city, row.m_Owner, ref row.m_Specification,
                    ref row.m_SecondarySpecification, ref changed))
                    continue;
                if (LosesEdge(primary, row.m_Specification.m_Methods) ||
                    LosesEdge(secondary, row.m_SecondarySpecification.m_Methods))
                {
                    // Keep the source row intact until vanilla creates its IDs.
                    (restrictions ??= new List<int>()).Add(i);
                }
                else
                {
                    rows[i] = row;
                }
            }
            // The vanilla creator skips zero-method edges entirely. Create the
            // original IDs, then mask them in the same modification queue.
            // Fill the update before giving ownership of the source to vanilla.
            UpdateAction update = default;
            try
            {
                if (restrictions != null)
                {
                    update = new UpdateAction(restrictions.Count, Allocator.Persistent);
                    for (int i = 0; i < restrictions.Count; i++)
                    {
                        var row = rows[restrictions[i]];
                        StripMotor(ref row.m_Specification, ref row.m_SecondarySpecification);
                        update.m_UpdateData[i] = new UpdateActionData {
                            m_Owner = row.m_Owner, m_StartNode = row.m_StartNode, m_MiddleNode = row.m_MiddleNode,
                            m_EndNode = row.m_EndNode, m_SecondaryStartNode = row.m_SecondaryStartNode,
                            m_SecondaryEndNode = row.m_SecondaryEndNode, m_Specification = row.m_Specification,
                            m_SecondarySpecification = row.m_SecondarySpecification, m_Location = row.m_Location
                        };
                    }
                }
                system.Enqueue(action, dependencies);
                if (restrictions != null) system.Enqueue(update, default);
            }
            catch
            {
                if (update.m_UpdateData.IsCreated) update.Dispose();
                throw;
            }
            Finish(city, changed);
        }

        internal static bool LosesEdge(PathMethod before, PathMethod after) => before != 0 && after == 0;

        internal static void Enqueue(PathfindQueueSystem system, UpdateAction action, JobHandle dependencies)
        {
            dependencies.Complete();
            var city = GetCity(system.World);
            CenterlineGeometry geometry = null;
            var rows = action.m_UpdateData;
            bool changed = false;
            for (int i = 0; i < rows.Length; i++)
            {
                var row = rows[i];
                if (Filter(system, ref geometry, city, row.m_Owner, ref row.m_Specification,
                    ref row.m_SecondarySpecification, ref changed))
                    rows[i] = row;
            }
            Finish(city, changed);
            system.Enqueue(action, dependencies);
        }

        private static bool Filter(PathfindQueueSystem system, ref CenterlineGeometry geometry, City city, Entity lane,
            ref PathSpecification primary, ref PathSpecification secondary, ref bool changed)
        {
            if (lane == Entity.Null) return false;
            bool motor = ((primary.m_Methods | secondary.m_Methods) & Motor) != 0;
            if (motor && (geometry ??= new CenterlineGeometry(system)).Crosses(lane))
            {
                changed |= city.Blocked.Add(lane);
                StripMotor(ref primary, ref secondary);
                return true;
            }
            changed |= city.Blocked.Remove(lane);
            return false;
        }

        internal static void Enqueue(PathfindQueueSystem system, DeleteAction action, JobHandle dependencies)
        {
            if (Cities.TryGetValue(system.World, out var city) && city.Blocked.Count != 0)
            {
                dependencies.Complete();
                bool changed = false;
                var rows = action.m_DeleteData;
                for (int i = 0; i < rows.Length; i++)
                    changed |= city.Blocked.Remove(rows[i].m_Owner);
                Finish(city, changed);
            }
            system.Enqueue(action, dependencies);
        }

        private static void Finish(City city, bool changed)
        {
            if (!changed) return;
            if (++city.Revision == 1)
                Debug.Log("[CenterlineGuard] Excluded " + city.Blocked.Count + " crossing lanes from motor routing.");
        }

        internal static void Restore()
        {
            try
            {
                var game = GameManager.instance;
                // GameManager disposes mods before destroying the world on quit.
                // Only a continuing world needs vanilla to republish its rows.
                if (game == null || game.state == GameManager.State.Quitting ||
                    game.state == GameManager.State.Terminated || game.state == GameManager.State.WorldDisposed) return;
                foreach (var pair in Cities)
                {
                    if (!pair.Key.IsCreated || pair.Value.Blocked.Count == 0) continue;
                    var manager = pair.Key.EntityManager;
                    using (var lanes = new NativeList<Entity>(pair.Value.Blocked.Count, Allocator.Temp))
                    {
                        foreach (var lane in pair.Value.Blocked)
                            if (manager.Exists(lane) && !manager.HasComponent<Deleted>(lane) &&
                                !manager.HasComponent<PathfindUpdated>(lane)) lanes.Add(lane);
                        if (lanes.Length != 0) manager.AddComponent<PathfindUpdated>(lanes.AsArray());
                    }
                }
            }
            finally
            {
                Cities.Clear();
            }
        }
    }
}
