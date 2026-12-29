using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using Game;
using Game.Modding;
using Game.Pathfind;
using Game.Simulation;
using HarmonyLib;
using Unity.Entities;
using Unity.Jobs;
using UnityEngine;

[assembly: AssemblyVersion("1.0.4.0")]

namespace CenterlineGuard
{
    public sealed class Mod : IMod
    {
        private Harmony harmony;

        public void OnLoad(UpdateSystem updates)
        {
            harmony = new Harmony("local.cities2.centerlineguard");
            try
            {
                harmony.Patch(AccessTools.Method(typeof(LanesModifiedSystem), "OnUpdate"),
                    transpiler: new HarmonyMethod(typeof(Mod), nameof(FilterLaneBatches)));
                harmony.Patch(AccessTools.Method(typeof(PathfindQueueSystem), "PreDeserialize"),
                    prefix: new HarmonyMethod(typeof(GraphFilter), nameof(GraphFilter.ClearWorld)));
                harmony.Patch(AccessTools.Method(typeof(PathfindQueueSystem), "OnDestroy"),
                    prefix: new HarmonyMethod(typeof(GraphFilter), nameof(GraphFilter.ClearWorld)));
                // Other mods can wrap the setup call to Enqueue. Observe the original
                // queue method while setup is active so those wrappers still run.
                harmony.Patch(AccessTools.Method(typeof(PathfindSetupSystem), "CompleteSetup"),
                    prefix: new HarmonyMethod(typeof(GraphFilter), nameof(GraphFilter.BeginPreparedPaths)),
                    finalizer: new HarmonyMethod(typeof(GraphFilter), nameof(GraphFilter.EndPreparedPaths)));
                harmony.Patch(AccessTools.Method(typeof(PathfindQueueSystem), "Enqueue", new[] {
                        typeof(PathfindAction), typeof(Entity), typeof(JobHandle), typeof(uint), typeof(object), typeof(bool) }),
                    prefix: new HarmonyMethod(typeof(GraphFilter), nameof(GraphFilter.FilterPreparedPath)));
                updates.UpdateBefore<RepathSystem, CarNavigationSystem>(SystemUpdatePhase.GameSimulation);
                Debug.Log("[CenterlineGuard] Loaded v1.0.4.");
            }
            catch
            {
                harmony.UnpatchAll(harmony.Id);
                throw;
            }
        }

        private static IEnumerable<CodeInstruction> FilterLaneBatches(IEnumerable<CodeInstruction> instructions)
        {
            var kinds = new[] { typeof(CreateAction), typeof(UpdateAction), typeof(DeleteAction) };
            var originals = new MethodInfo[kinds.Length];
            var replacements = new MethodInfo[kinds.Length];
            var matches = new int[kinds.Length];
            for (int i = 0; i < kinds.Length; i++)
            {
                originals[i] = AccessTools.Method(typeof(PathfindQueueSystem), "Enqueue",
                    new[] { kinds[i], typeof(JobHandle) });
                replacements[i] = AccessTools.Method(typeof(GraphFilter), "Enqueue",
                    new[] { typeof(PathfindQueueSystem), kinds[i], typeof(JobHandle) });
            }
            foreach (var instruction in instructions)
            {
                for (int i = 0; i < kinds.Length; i++)
                {
                    if (!instruction.Calls(originals[i])) continue;
                    instruction.opcode = OpCodes.Call;
                    instruction.operand = replacements[i];
                    matches[i]++;
                    break;
                }
                yield return instruction;
            }
            for (int i = 0; i < matches.Length; i++)
                if (matches[i] != 1)
                    throw new InvalidOperationException("Unexpected lane graph call sites for " + kinds[i].Name);
        }

        public void OnDispose()
        {
            harmony?.UnpatchAll(harmony.Id);
            GraphFilter.Restore();
        }
    }
}
