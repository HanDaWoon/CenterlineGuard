using System;
using System.Collections.Generic;
using Colossal.Mathematics;
using Game;
using Game.Common;
using Game.Net;
using Game.Prefabs;
using Unity.Entities;
using Unity.Mathematics;
using CarLane = Game.Net.CarLane;
using SubLane = Game.Net.SubLane;

namespace CenterlineGuard
{
    // Construct once per batch of graph updates. All lookups and cached road
    // curves then refer to the same world state, including after road edits.
    internal sealed class CenterlineGeometry
    {
        private const float HeightTolerance = 1.5f;
        private const float EndpointTolerance = 0.0001f;
        private const int IntersectionDepth = 7;
        private const int ContactRetries = 4;

        private readonly struct Marking
        {
            internal readonly Bezier4x3 Curve;
            internal readonly Bezier4x2 Horizontal;
            internal readonly Bounds3 Bounds;

            internal Marking(Bezier4x3 curve)
            {
                Curve = curve;
                Horizontal = curve.xz;
                var bounds = MathUtils.Bounds(curve);
                bounds.min.y -= HeightTolerance;
                bounds.max.y += HeightTolerance;
                Bounds = bounds;
            }
        }

        private readonly ComponentLookup<Owner> owners;
        private readonly ComponentLookup<Road> roads;
        private readonly ComponentLookup<Edge> edges;
        private readonly ComponentLookup<CarLane> carLanes;
        private readonly ComponentLookup<Curve> curves;
        private readonly ComponentLookup<LaneGeometry> laneGeometry;
        private readonly ComponentLookup<PrefabRef> prefabRefs;
        private readonly ComponentLookup<Deleted> deleted;
        private readonly ComponentLookup<Game.Tools.Temp> temporary;
        private readonly BufferLookup<SubLane> subLanes;
        private readonly PrefabSystem prefabs;
        private readonly Dictionary<Entity, List<Marking>> markings = new Dictionary<Entity, List<Marking>>();
        private readonly Dictionary<Entity, bool> markingPrefabs = new Dictionary<Entity, bool>();

        internal CenterlineGeometry(GameSystemBase system)
        {
            // This classifier reads synchronously from the managed graph batch.
            // Color/geometry and network rebuild jobs may still own these components.
            var manager = system.EntityManager;
            manager.CompleteDependencyBeforeRO<Owner>();
            manager.CompleteDependencyBeforeRO<Road>();
            manager.CompleteDependencyBeforeRO<Edge>();
            manager.CompleteDependencyBeforeRO<CarLane>();
            manager.CompleteDependencyBeforeRO<Curve>();
            manager.CompleteDependencyBeforeRO<LaneGeometry>();
            manager.CompleteDependencyBeforeRO<PrefabRef>();
            manager.CompleteDependencyBeforeRO<Deleted>();
            manager.CompleteDependencyBeforeRO<Game.Tools.Temp>();
            manager.CompleteDependencyBeforeRO<SubLane>();
            owners = system.GetComponentLookup<Owner>(true);
            roads = system.GetComponentLookup<Road>(true);
            edges = system.GetComponentLookup<Edge>(true);
            carLanes = system.GetComponentLookup<CarLane>(true);
            curves = system.GetComponentLookup<Curve>(true);
            laneGeometry = system.GetComponentLookup<LaneGeometry>(true);
            prefabRefs = system.GetComponentLookup<PrefabRef>(true);
            deleted = system.GetComponentLookup<Deleted>(true);
            temporary = system.GetComponentLookup<Game.Tools.Temp>(true);
            subLanes = system.GetBufferLookup<SubLane>(true);
            prefabs = system.World.GetExistingSystemManaged<PrefabSystem>();
        }

        internal bool Crosses(Entity connector)
        {
            if (!carLanes.HasComponent(connector) || deleted.HasComponent(connector) || temporary.HasComponent(connector) ||
                !owners.TryGetComponent(connector, out var owner) || !curves.TryGetComponent(connector, out var curve)) return false;

            var stripes = GetMarkings(owner.m_Owner);
            if (stripes == null) return false;
            var path = curve.m_Bezier;
            var bounds = MathUtils.Bounds(path);
            var horizontal = path.xz;
            foreach (var stripe in stripes)
                if (Overlaps(bounds, stripe.Bounds) &&
                    FindCrossing(path, horizontal, stripe, 0f, 1f, ContactRetries)) return true;
            return false;
        }

        private List<Marking> GetMarkings(Entity road)
        {
            // Intersections have node-owned lanes. Ignore those so a legal
            // junction turn remains available to vehicles sent around a block.
            if (!edges.HasComponent(road) || !roads.HasComponent(road) || deleted.HasComponent(road) ||
                temporary.HasComponent(road) || prefabs == null) return null;
            if (markings.TryGetValue(road, out var stripes)) return stripes;

            if (subLanes.TryGetBuffer(road, out var lanes))
            {
                for (int i = 0; i < lanes.Length; i++)
                {
                    var lane = lanes[i].m_SubLane;
                    if (!laneGeometry.HasComponent(lane) || deleted.HasComponent(lane) || temporary.HasComponent(lane) ||
                        !prefabRefs.TryGetComponent(lane, out var prefab)) continue;
                    if (!markingPrefabs.TryGetValue(prefab.m_Prefab, out bool marked))
                    {
                        marked = IsCenterlinePrefab(prefabs.GetPrefabName(prefab.m_Prefab));
                        markingPrefabs.Add(prefab.m_Prefab, marked);
                    }
                    if (!marked || !curves.TryGetComponent(lane, out var curve)) continue;
                    if (stripes == null) stripes = new List<Marking>(2);
                    stripes.Add(new Marking(curve.m_Bezier));
                }
            }
            markings.Add(road, stripes);
            return stripes;
        }

        internal static bool IsCenterlinePrefab(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            // These are names of the generated lane geometry prefabs. A regular
            // car lane line, bay line or parking stripe is a different prefab.
            return name.EndsWith("Car Center Line - Single Lane", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Car Center Line - Multi Lane", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Highway Center Line", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Highway Center Line - Passing One", StringComparison.OrdinalIgnoreCase) ||
                name.EndsWith("Highway Center Line - Passing Both", StringComparison.OrdinalIgnoreCase);
        }

        internal static bool CrossesMarking(Bezier4x3 path, Bezier4x3 marking)
        {
            var stripe = new Marking(marking);
            return Overlaps(MathUtils.Bounds(path), stripe.Bounds) &&
                FindCrossing(path, path.xz, stripe, 0f, 1f, ContactRetries);
        }

        private static bool Overlaps(Bounds3 first, Bounds3 second) =>
            math.all(first.min <= second.max & second.min <= first.max);

        private static bool FindCrossing(Bezier4x3 path, Bezier4x2 horizontal, in Marking stripe,
            float start, float end, int retries)
        {
            var section = start == 0f && end == 1f
                ? horizontal : MathUtils.Cut(horizontal, new float2(start, end));
            if (!MathUtils.Intersect(section, stripe.Horizontal, out float2 contact, IntersectionDepth))
                return false;

            float pathT = math.lerp(start, end, contact.x);
            float height = MathUtils.Position(path, pathT).y - MathUtils.Position(stripe.Curve, contact.y).y;
            if (pathT > EndpointTolerance && pathT < 1f - EndpointTolerance && math.abs(height) <= HeightTolerance)
            {
                float2 a = math.normalizesafe(MathUtils.Tangent(horizontal, pathT));
                float2 b = math.normalizesafe(MathUtils.Tangent(stripe.Horizontal, contact.y));
                if (math.abs(a.x * b.y - a.y * b.x) > 0.001f) return true;
            }

            // The game returns a single contact. An endpoint or an overpass can
            // mask a separate, same-level crossing farther along the connector.
            if (retries == 0) return false;
            float before = pathT - 2f * EndpointTolerance;
            float after = pathT + 2f * EndpointTolerance;
            return (before > start && FindCrossing(path, horizontal, stripe, start, before, retries - 1)) ||
                (after < end && FindCrossing(path, horizontal, stripe, after, end, retries - 1));
        }
    }
}
