using System;
using System.Collections.Generic;
using Game.Common;
using Game.Net;
using Game.Pathfind;
using Game.Prefabs;
using Game.SceneFlow;
using Game.Vehicles;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;
using CarLane = Game.Net.CarLane;
using CarLaneFlags = Game.Vehicles.CarLaneFlags;
using SubLane = Game.Net.SubLane;
using Temp = Game.Tools.Temp;

namespace CenterlineGuard
{
    internal static class GraphFilter
    {
        private const PathMethod Motor = PathMethod.Road | PathMethod.MediumRoad | PathMethod.Taxi | PathMethod.Offroad;

        internal readonly struct EndpointMethods
        {
            private readonly PathMethod removedPrimary, allowedPrimary, removedSecondary, allowedSecondary;

            internal EndpointMethods(PathMethod removedPrimary, PathMethod allowedPrimary,
                PathMethod removedSecondary, PathMethod allowedSecondary)
            {
                this.removedPrimary = removedPrimary;
                this.allowedPrimary = allowedPrimary;
                this.removedSecondary = removedSecondary;
                this.allowedSecondary = allowedSecondary;
            }

            internal bool Rejects(PathMethod requested, EdgeFlags targetFlags)
            {
                bool secondary = (targetFlags & EdgeFlags.Secondary) != 0;
                var removed = secondary ? removedSecondary : removedPrimary;
                var allowed = secondary ? allowedSecondary : allowedPrimary;
                // Explicit targets are resolved by edge ID. A taxi or medium-road
                // request can name an edge that formerly advertised Road only.
                return removed != 0 && (requested & Motor) != 0 && (requested & allowed) == 0;
            }
        }

        private sealed class City
        {
            internal readonly Dictionary<Entity, EndpointMethods> Blocked = new Dictionary<Entity, EndpointMethods>();
            internal uint Revision;
            internal bool LoggedEndpointFilter;
            internal bool LoggedOriginFallback;
        }
        private static readonly Dictionary<World, City> Cities = new Dictionary<World, City>();
        [ThreadStatic] private static int preparedPathDepth;

        internal static ICollection<Entity> GetBlocked(World world) =>
            Cities.TryGetValue(world, out var city) ? city.Blocked.Keys : null;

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
                changed |= !city.Blocked.ContainsKey(lane);
                var removedPrimary = primary.m_Methods & Motor;
                var removedSecondary = secondary.m_Methods & Motor;
                StripMotor(ref primary, ref secondary);
                city.Blocked[lane] = new EndpointMethods(removedPrimary, primary.m_Methods,
                    removedSecondary, secondary.m_Methods);
                return true;
            }
            changed |= city.Blocked.Remove(lane);
            return false;
        }

        internal static void BeginPreparedPaths(out bool __state)
        {
            preparedPathDepth++;
            __state = true;
        }

        internal static Exception EndPreparedPaths(Exception __exception, bool __state)
        {
            if (__state) preparedPathDepth--;
            return __exception;
        }

        internal static void FilterPreparedPath(PathfindQueueSystem __instance, PathfindAction __0, JobHandle __2)
        {
            // CompleteSetup has joined the target jobs and reset its dependency. Other
            // callers can submit actions whose targets are still being written.
            if (preparedPathDepth <= 0 || !__2.Equals(default) ||
                !Cities.TryGetValue(__instance.World, out var city) || city.Blocked.Count == 0) return;
            ref var data = ref __0.data;
            PathMethod methods = data.m_Parameters.m_Methods;
            if ((methods & Motor) == 0) return;

            // The pathfinder can seed an explicit endpoint inside a restricted edge.
            EntityManager manager = __instance.EntityManager;
            bool filteredStart = FilterTargets(ref data.m_StartTargets, city, methods, manager,
                data.m_OriginType == SetupTargetType.CurrentLocation);
            bool filteredEnd = FilterTargets(ref data.m_EndTargets, city, methods, manager, false);
            if (!city.LoggedEndpointFilter && (filteredStart || filteredEnd))
            {
                city.LoggedEndpointFilter = true;
                Debug.Log("[CenterlineGuard] Removed a crossing endpoint from a prepared route.");
            }
        }

        private static bool FilterTargets(ref UnsafeList<PathTarget> targets, City city, PathMethod methods,
            EntityManager manager, bool currentLocation)
        {
            int length = targets.Length;
            int kept = 0;
            PathTarget fallback = default;
            for (int i = 0; i < length; i++)
            {
                var target = targets[i];
                if (city.Blocked.TryGetValue(target.m_Entity, out var specification) &&
                    specification.Rejects(methods, target.m_Flags))
                {
                    if (!currentLocation || !manager.HasComponent<Car>(target.m_Target) ||
                        !manager.HasComponent<CarCurrentLane>(target.m_Target) ||
                        manager.HasComponent<Deleted>(target.m_Target) || manager.HasComponent<Temp>(target.m_Target)) continue;
                    var current = manager.GetComponentData<CarCurrentLane>(target.m_Target);
                    if ((current.m_LaneFlags & CarLaneFlags.Obsolete) != 0) continue;
                    if (current.m_Lane != target.m_Entity)
                    {
                        if (kept == 0 && fallback.m_Entity == Entity.Null)
                            fallback = TryCurrentOrigin(city, methods, manager, target, current);
                        continue;
                    }
                }
                if (i != kept) targets[kept] = target;
                kept++;
            }
            bool filtered = kept != length;
            if (kept == 0 && fallback.m_Entity != Entity.Null)
            {
                targets[kept++] = fallback;
                if (!city.LoggedOriginFallback)
                {
                    city.LoggedOriginFallback = true;
                    Debug.Log("[CenterlineGuard] Reused a vehicle's current lane to start a legal route.");
                }
            }
            if (kept != length) targets.Length = kept;
            return filtered;
        }

        // VehicleUtils.GetPathMethods checks road type and size. A manually
        // created origin must also honor the lane's own closure and prohibition.
        internal static bool CanReuseOrigin(CarLane lane) =>
            (lane.m_Flags & Game.Net.CarLaneFlags.Forbidden) == 0 &&
            lane.m_BlockageStart > lane.m_BlockageEnd;

        private static PathTarget TryCurrentOrigin(City city, PathMethod methods, EntityManager manager,
            PathTarget removed, CarCurrentLane current)
        {
            Entity lane = current.m_Lane;
            if (lane == Entity.Null || city.Blocked.ContainsKey(lane) || !manager.HasComponent<CarLane>(lane) ||
                manager.HasComponent<SlaveLane>(lane) || manager.HasComponent<Deleted>(lane) || manager.HasComponent<Temp>(lane) ||
                !manager.HasComponent<Owner>(lane) || !manager.HasComponent<PrefabRef>(lane)) return default;

            Entity road = manager.GetComponentData<Owner>(lane).m_Owner;
            if (!manager.HasComponent<Road>(road) || manager.HasComponent<Deleted>(road) ||
                manager.HasComponent<Temp>(road) || !manager.HasBuffer<SubLane>(road)) return default;
            var carLane = manager.GetComponentData<CarLane>(lane);
            if (!CanReuseOrigin(carLane)) return default;
            Entity prefab = manager.GetComponentData<PrefabRef>(lane).m_Prefab;
            if (!manager.HasComponent<CarLaneData>(prefab) ||
                (VehicleUtils.GetPathMethods(carLane, manager.GetComponentData<CarLaneData>(prefab)) & methods & Motor) == 0)
                return default;

            float delta = (current.m_LaneFlags & CarLaneFlags.ClearedForPathfind) != 0
                ? current.m_CurvePosition.z : current.m_CurvePosition.y;
            if (!(delta >= 0f && delta <= 1f)) return default;

            var lanes = manager.GetBuffer<SubLane>(road, true);
            for (int i = 0; i < lanes.Length; i++)
                if (lanes[i].m_SubLane == lane && (lanes[i].m_PathMethods & PathMethod.Road) != 0)
                    return new PathTarget(removed.m_Target, lane, delta, removed.m_Cost, removed.m_Flags & ~EdgeFlags.Secondary);
            return default;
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
                        foreach (var lane in pair.Value.Blocked.Keys)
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
