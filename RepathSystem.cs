using Colossal.Serialization.Entities;
using Game;
using Game.Common;
using Game.Pathfind;
using Game.Simulation;
using Game.Tools;
using Game.Vehicles;
using Unity.Burst;
using Unity.Burst.Intrinsics;
using Unity.Collections;
using Unity.Entities;

namespace CenterlineGuard
{
    public sealed partial class RepathSystem : GameSystemBase
    {
        // CarNavigationSystem advances the same group on each simulation frame.
        private const uint Groups = 16;
        private const uint AllGroups = (1u << (int)Groups) - 1u;
        private EntityQuery vehicles;
        private SimulationSystem simulation;
        private NativeParallelHashSet<Entity> blocked;
        private uint revision;
        private uint groupsToRefresh;

        protected override void OnCreate()
        {
            base.OnCreate();
            simulation = World.GetOrCreateSystemManaged<SimulationSystem>();
            vehicles = GetEntityQuery(new EntityQueryDesc
            {
                All = new[]
                {
                    ComponentType.ReadOnly<Car>(), ComponentType.ReadOnly<UpdateFrame>(),
                    ComponentType.ReadOnly<CarCurrentLane>(), ComponentType.ReadWrite<PathOwner>(),
                    ComponentType.ReadWrite<PathElement>(), ComponentType.ReadWrite<CarNavigationLane>()
                },
                None = new[] { ComponentType.ReadOnly<Deleted>(), ComponentType.ReadOnly<Temp>(), ComponentType.ReadOnly<Bicycle>() }
            });
            RequireForUpdate(vehicles);
            JobChunkExtensions.EarlyJobInit<CheckRoutesJob>();
        }

        protected override void OnGamePreload(Purpose purpose, GameMode mode)
        {
            base.OnGamePreload(purpose, mode);
            ReleaseSnapshot();
            revision = 0;
            groupsToRefresh = 0;
        }

        protected override void OnDestroy()
        {
            CompleteDependency();
            if (blocked.IsCreated) blocked.Dispose();
            base.OnDestroy();
        }

        private void ReleaseSnapshot()
        {
            if (!blocked.IsCreated) return;
            Dependency = blocked.Dispose(Dependency);
            blocked = default;
        }

        protected override void OnUpdate()
        {
            uint currentRevision = GraphFilter.GetRevision(World);
            if (revision != currentRevision)
            {
                RefreshSnapshot();
                revision = currentRevision;
            }
            if (!blocked.IsCreated) return;

            uint group = simulation.frameIndex % Groups;
            uint bit = 1u << (int)group;
            vehicles.SetSharedComponentFilter(new UpdateFrame(group));
            var job = new CheckRoutesJob
            {
                Blocked = blocked.AsReadOnly(),
                Refresh = (groupsToRefresh & bit) != 0,
                Positions = GetComponentTypeHandle<CarCurrentLane>(true),
                Owners = GetComponentTypeHandle<PathOwner>(false),
                Routes = GetBufferTypeHandle<PathElement>(false),
                Navigation = GetBufferTypeHandle<CarNavigationLane>(false)
            };
            Dependency = job.ScheduleParallel(vehicles, Dependency);
            groupsToRefresh &= ~bit;
        }

        private void RefreshSnapshot()
        {
            var source = GraphFilter.GetBlocked(World);
            if (source == null || source.Count == 0)
            {
                ReleaseSnapshot();
                groupsToRefresh = 0;
                return;
            }

            var previous = blocked.AsReadOnly();
            var next = new NativeParallelHashSet<Entity>(source.Count, Allocator.Persistent);
            bool addedRestriction = !previous.IsCreated;
            foreach (Entity lane in source)
            {
                next.Add(lane);
                if (!addedRestriction && !previous.Contains(lane)) addedRestriction = true;
            }
            ReleaseSnapshot();
            blocked = next;
            // Removing a restriction cannot invalidate a planned route. Finish
            // any pending group refresh without restarting an all-path sweep.
            if (addedRestriction) groupsToRefresh = AllGroups;
        }

        [BurstCompile]
        private struct CheckRoutesJob : IJobChunk
        {
            public NativeParallelHashSet<Entity>.ReadOnly Blocked;
            [ReadOnly] public ComponentTypeHandle<CarCurrentLane> Positions;
            public ComponentTypeHandle<PathOwner> Owners;
            public BufferTypeHandle<PathElement> Routes;
            public BufferTypeHandle<CarNavigationLane> Navigation;
            public bool Refresh;

            public void Execute(in ArchetypeChunk chunk, int chunkIndex, bool useEnabledMask, in v128 enabledMask)
            {
                var positions = chunk.GetNativeArray(ref Positions);
                var owners = chunk.GetNativeArray(ref Owners);
                var routes = chunk.GetBufferAccessor(ref Routes);
                var navigation = chunk.GetBufferAccessor(ref Navigation);
                var rows = new ChunkEntityEnumerator(useEnabledMask, enabledMask, chunk.Count);
                while (rows.NextEntityIndex(out int i))
                {
                    PathOwner owner = owners[i];
                    var route = routes[i];
                    var nav = navigation[i];
                    if (route.Length == 0 && nav.Length == 0) continue;
                    // New dispatch assignments can reuse a path stored in a request
                    // long after load. Between graph changes, continuously guard the
                    // next few lanes before vanilla advances this group.
                    Entity current = positions[i].m_Lane;
                    int navLimit = Refresh ? nav.Length : System.Math.Min(nav.Length, 6);
                    int invalidNav = nav.Length;
                    bool stillOnCurrent = current != Entity.Null;
                    for (int n = 0; n < navLimit; n++)
                    {
                        Entity lane = nav[n].m_Lane;
                        stillOnCurrent &= lane == current;
                        if (!stillOnCurrent && Blocked.Contains(lane))
                        {
                            invalidNav = n;
                            break;
                        }
                    }
                    int start = owner.m_ElementIndex;
                    bool invalid = invalidNav < nav.Length;
                    if (!invalid && start >= 0 && start < route.Length)
                    {
                        // A path cursor can still point at its current lane even
                        // after the short navigation buffer has looked beyond it.
                        // Each buffer has its own already-entered prefix.
                        stillOnCurrent = current != Entity.Null;
                        int count = route.Length - start;
                        // On a road edit or load, examine the whole remaining route
                        // once. On normal ticks the short navigation buffer guards
                        // movement while path lookahead catches new departures early.
                        if (!Refresh) count = System.Math.Min(count, 4);
                        for (int n = 0; n < count; n++)
                        {
                            Entity lane = route[start + n].m_Target;
                            stillOnCurrent &= lane == current;
                            if (!stillOnCurrent && Blocked.Contains(lane))
                            {
                                invalid = true;
                                break;
                            }
                        }
                    }
                    if (!invalid) continue;
                    // Vanilla's invalid-path branch drops the unsafe navigation
                    // suffix, clears the consumed path cursor, and requests a fresh
                    // route. Keep its current lane, target, dispatch, and any pending
                    // query. ProcessResultsJob discards obsolete pending results.
                    if (invalidNav < nav.Length) nav.RemoveRange(invalidNav, nav.Length - invalidNav);
                    route.Clear();
                    owner.m_ElementIndex = 0;
                    owner.m_State = (owner.m_State & ~(PathFlags.Updated | PathFlags.Append)) | PathFlags.Obsolete;
                    owners[i] = owner;
                }
            }
        }
    }
}
