using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using HarmonyLib;
using UnityEngine;

[BepInPlugin("local.minemogul.flowmatchedreplacement", "Flow-Matched Replacement", "1.9.0")]
public sealed class FlowMatchedReplacement : BaseUnityPlugin
{
    private Harmony harmony;
    private static Material blue;
    private static ToolBuilder firingTool;
    private static Replacement pending;
    private static BuildingObject placed;
    private static Replacement preview;
    private static BuildingObject aimedBelt;
    private static Vector3Int aimedBeltGrid;
    private static BuildingObject batchTarget;
    private static HoldReplacement hold;
    private static bool batchPlaced;
    private static readonly MethodInfo SetupGhost =
        AccessTools.Method(typeof(BuildingManager), "SetupGhostObject");

    private static void ClearHold(BuildingManager manager)
    {
        bool showing = hold != null;
        hold = null;
        if (showing && manager) manager.CleanUpGhostObject();
    }

    private static void RememberGhost(Replacement replacement, HoldReplacement state)
    {
        state.LastPrefab = replacement.Prefab;
        state.LastPosition = replacement.Position;
        state.LastRotation = replacement.Ghost.transform.rotation;
    }

    private static void ShowHeldGhost(BuildingManager manager, HoldReplacement state)
    {
        if (!manager || !state.LastPrefab) return;
        var ghost = manager.GetGhostObject();
        if (ghost && ghost.SavableObjectID != state.LastPrefab.SavableObjectID)
        {
            manager.CleanUpGhostObject();
            ghost = null;
        }
        if (!ghost)
        {
            var grid = manager.GetClosestGridPosition(state.LastPosition - state.LastPrefab.BuildModePlacementOffset
                + Vector3.up * 0.4f);
            SetupGhost.Invoke(manager, new object[] { grid, state.LastPrefab, state.LastRotation });
            ghost = manager.GetGhostObject();
        }
        if (!ghost) return;
        ghost.transform.SetPositionAndRotation(state.LastPosition, state.LastRotation);
        Preview.Tint(manager, ghost, true);
    }

    private sealed class HoldReplacement
    {
        public PlayerController Owner;
        public BuildingInventoryDefinition From;
        public BuildingInventoryDefinition To;
        public int PrefabIndex;
        public float NextSwap;
        public BeltPorts Seed;
        public Queue<BuildingObject> Remaining;
        public bool Finished;
        public BuildingObject LastPrefab;
        public Vector3 LastPosition;
        public Quaternion LastRotation;
    }

    private sealed class BeltPorts
    {
        public readonly BuildingObject Belt;
        public readonly Vector3[] Inputs;
        public readonly Vector3[] Outputs;
        public SavableObjectID? RequiredVariant;

        public BeltPorts(BuildingObject belt)
        {
            Belt = belt;
            Inputs = Positions(belt.ConveyorInputSnapPositions);
            Outputs = Positions(belt.ConveyorOutputSnapPositions);
        }

        private static Vector3[] Positions(List<Transform> points)
        {
            if (points == null) return new Vector3[0];
            var positions = new List<Vector3>();
            foreach (var point in points)
                if (point) positions.Add(point.position);
            return positions.ToArray();
        }
    }

    private sealed class PortIndex
    {
        private const float Distance = 0.2f;
        private readonly Dictionary<Vector3Int, List<Port>> buckets = new Dictionary<Vector3Int, List<Port>>();

        private struct Port
        {
            public Vector3 Position;
            public BeltPorts Owner;
        }

        private static Vector3Int Cell(Vector3 position)
        {
            return Vector3Int.FloorToInt(position / Distance);
        }

        public void Add(Vector3[] positions, BeltPorts owner)
        {
            foreach (var point in positions)
            {
                var key = Cell(point);
                List<Port> bucket;
                if (!buckets.TryGetValue(key, out bucket))
                {
                    bucket = new List<Port>();
                    buckets.Add(key, bucket);
                }
                bucket.Add(new Port { Position = point, Owner = owner });
            }
        }

        public void EnqueueMatches(Vector3[] points, Queue<BeltPorts> queue, HashSet<BuildingObject> visited)
        {
            foreach (var point in points)
            {
                var cell = Cell(point);
                for (int x = -1; x <= 1; x++)
                for (int y = -1; y <= 1; y++)
                for (int z = -1; z <= 1; z++)
                {
                    List<Port> bucket;
                    if (!buckets.TryGetValue(cell + new Vector3Int(x, y, z), out bucket)) continue;
                    foreach (var port in bucket)
                    {
                        if ((port.Position - point).sqrMagnitude <= Distance * Distance
                            && visited.Add(port.Owner.Belt)) queue.Enqueue(port.Owner);
                    }
                }
            }
        }
    }

    private static Queue<BuildingObject> FindConnected(BeltPorts seed, IEnumerable<BuildingObject> buildings,
        BuildingInventoryDefinition definition)
    {
        var input = new PortIndex();
        var output = new PortIndex();
        foreach (var building in buildings)
        {
            if (!building || building.IsGhost || building == seed.Belt || building.Definition != definition) continue;
            if (seed.RequiredVariant.HasValue && building.SavableObjectID != seed.RequiredVariant.Value) continue;
            var ports = new BeltPorts(building);
            input.Add(ports.Inputs, ports);
            output.Add(ports.Outputs, ports);
        }

        var result = new Queue<BuildingObject>();
        var visited = new HashSet<BuildingObject>();
        var queue = new Queue<BeltPorts>();
        queue.Enqueue(seed);
        while (queue.Count > 0)
        {
            var belt = queue.Dequeue();
            if (belt != seed) result.Enqueue(belt.Belt);
            input.EnqueueMatches(belt.Outputs, queue, visited);
            output.EnqueueMatches(belt.Inputs, queue, visited);
        }
        return result;
    }

    [HarmonyPatch(typeof(PlayerInventory), "Update")]
    private static class HeldPlace
    {
        private static void Postfix(PlayerInventory __instance, PlayerInputActions ____input)
        {
            if (hold == null) return;
            var active = __instance.ActiveTool;
            var activeBuilder = active as ToolBuilder;
            if (____input == null || !____input.Player.PrimaryAttack.IsPressed()
                || Singleton<UIManager>.Instance.IsInAnyMenuExceptInventory() || !hold.Owner
                || (active && (!activeBuilder || activeBuilder.Definition != hold.To || activeBuilder.Owner != hold.Owner)))
            {
                ClearHold(Singleton<BuildingManager>.Instance);
                return;
            }
            var manager = Singleton<BuildingManager>.Instance;
            if (manager && !manager.GetGhostObject()) ShowHeldGhost(manager, hold);
            if (hold.Finished || Time.unscaledTime < hold.NextSwap) return;
            if (hold.Remaining == null)
                hold.Remaining = FindConnected(hold.Seed, FindObjectsByType<BuildingObject>(FindObjectsSortMode.None), hold.From);

            ToolBuilder stack = null;
            foreach (var item in __instance.Items)
            {
                var candidate = item as ToolBuilder;
                if (!candidate || candidate.Definition != hold.To || candidate.Owner != hold.Owner || candidate.Quantity <= 0) continue;
                stack = candidate;
                if (candidate == activeBuilder) break;
            }
            if (!stack || hold.Remaining.Count == 0)
            {
                hold.Finished = true;
                ShowHeldGhost(manager, hold);
                return;
            }

            var target = hold.Remaining.Dequeue();
            if (!target || target.Definition != hold.From || !target.gameObject.activeInHierarchy)
            {
                hold.Finished = true;
                ShowHeldGhost(manager, hold);
                return;
            }

            int original = stack.CurrentPrefabIndex;
            batchTarget = target;
            batchPlaced = false;
            try
            {
                stack.CurrentPrefabIndex = hold.PrefabIndex;
                stack.PrimaryFire();
            }
            finally
            {
                stack.CurrentPrefabIndex = original;
                batchTarget = null;
                ShowHeldGhost(manager, hold);
            }
            if (!batchPlaced) hold.Finished = true;
            else hold.NextSwap = Time.unscaledTime + 0.04f;
        }
    }

    private static bool IsStraightWallVariant(BuildingObject belt)
    {
        return belt.SavableObjectID == SavableObjectID.WallConveyor_Straight
            || belt.SavableObjectID == SavableObjectID.WallConveyor_Straight_LeftOnly
            || belt.SavableObjectID == SavableObjectID.WallConveyor_Straight_RightOnly;
    }

    private static bool IsWallStyleSwap(BuildingObject target, BuildingObject selected, BuildingInventoryDefinition definition)
    {
        return target.Definition == definition && IsStraightWallVariant(target)
            && IsStraightWallVariant(selected) && target.SavableObjectID != selected.SavableObjectID;
    }

    private static bool IsReplacementTarget(BuildingObject target, BuildingObject selected, BuildingInventoryDefinition definition)
    {
        return target && (target.Definition != definition || IsWallStyleSwap(target, selected, definition));
    }

    private static bool IsLedge(BuildingObject building)
    {
        return building.SavableObjectID == SavableObjectID.ConveyorLedge
            || building.SavableObjectID == SavableObjectID.WallConveyor_Ledge
            || building.SavableObjectID == SavableObjectID.RollerUp;
    }

    private static bool HasBeltPorts(BuildingObject building)
    {
        return Group(building) == 1 && (IsLedge(building)
            || (building.ConveyorInputSnapPositions != null && building.ConveyorInputSnapPositions.Count > 0
                && building.ConveyorOutputSnapPositions != null && building.ConveyorOutputSnapPositions.Count > 0));
    }

    private static bool CanMatchBelt(BuildingObject candidate, BuildingObject target)
    {
        return HasBeltPorts(candidate) && HasBeltPorts(target) && IsLedge(candidate) == IsLedge(target);
    }

    private static BuildingObject FindBelt(BuildingManager manager, ToolBuilder tool, Vector3Int grid, BuildingObject prefab)
    {
        if (batchTarget) return batchTarget;
        var camera = tool.Owner ? tool.Owner.GetComponentInChildren<Camera>() : null;
        CombinedHit hit;
        if (camera && CombinedPhysics.Raycast(camera.transform.position, camera.transform.forward,
            out hit, tool.UseRange, manager.BuildingPlacementRaycastLayer) && hit.b3Body)
        {
            var aimed = hit.b3Body.GetComponentInParent<BuildingObject>();
            if (aimed && !aimed.IsGhost && CanMatchBelt(prefab, aimed)) return aimed;
        }

        var hits = new List<B3Body>();
        B3Physics.OverlapSphere((Vector3)grid + new Vector3(0.5f, 0.4f, 0.5f),
            0.65f, hits, manager.BuildingObjectLayer);
        BuildingObject target = null;
        foreach (var body in hits)
        {
            if (!body) continue;
            var building = body.GetComponentInParent<BuildingObject>();
            if (!building || building.IsGhost || !CanMatchBelt(prefab, building)) continue;
            if (AnchorGrid(manager, building) != grid) continue;
            if (target && target != building) return null;
            target = building;
        }
        return target;
    }

    private static Vector3Int AnchorGrid(BuildingManager manager, BuildingObject building)
    {
        return manager.GetClosestGridPosition(building.transform.position - building.BuildModePlacementOffset
            + Vector3.up * 0.4f);
    }

    private static float PortSetError(List<Transform> first, Matrix4x4 firstToWorld,
        List<Transform> second, Matrix4x4 secondToWorld)
    {
        int firstCount = first == null ? 0 : first.Count;
        int secondCount = second == null ? 0 : second.Count;
        if (firstCount == 0 || secondCount == 0)
            return firstCount == secondCount ? 0f : float.PositiveInfinity;
        if (firstCount > secondCount) return PortSetError(second, secondToWorld, first, firstToWorld);
        float worst = 0f;
        foreach (var port in first)
        {
            var point = firstToWorld.MultiplyPoint3x4(port.position);
            float closest = float.PositiveInfinity;
            foreach (var other in second)
                closest = Mathf.Min(closest, (point - secondToWorld.MultiplyPoint3x4(other.position)).sqrMagnitude);
            worst = Mathf.Max(worst, closest);
        }
        return worst;
    }

    private static float BeltPortError(BuildingObject candidate, BuildingObject target,
        Vector3 origin, Quaternion rotation)
    {
        var move = Matrix4x4.TRS(origin, rotation, candidate.transform.lossyScale)
            * candidate.transform.worldToLocalMatrix;
        float input = PortSetError(candidate.ConveyorInputSnapPositions, move,
            target.ConveyorInputSnapPositions, Matrix4x4.identity);
        // Ledges discharge into open space. Their inlet sets the position and flow orientation.
        if (IsLedge(candidate) && IsLedge(target)) return input;
        float output = PortSetError(candidate.ConveyorOutputSnapPositions, move,
            target.ConveyorOutputSnapPositions, Matrix4x4.identity);
        return Mathf.Max(input, output);
    }

    private static BuildingObject SelectBelt(ToolBuilder tool, BuildingObject target, Vector3Int grid, BuildingObject selected,
        out Quaternion rotation)
    {
        rotation = target.transform.rotation;
        BuildingObject best = null;
        float bestError = 0.25f * 0.25f;
        foreach (var variant in tool.Definition.BuildingPrefabs)
        {
            if (!variant || !CanMatchBelt(variant, target)) continue;
            if (IsStraightWallVariant(selected) && variant != selected) continue;
            var origin = (Vector3)grid + new Vector3(0.5f, 0f, 0.5f) + variant.BuildModePlacementOffset;
            for (int step = 0; step < 4; step++)
            {
                var candidateRotation = target.transform.rotation * Quaternion.Euler(0f, step * 90f, 0f);
                float error = BeltPortError(variant, target, origin, candidateRotation);
                if (error > bestError || (error == bestError && variant != selected)) continue;
                bestError = error;
                best = variant;
                rotation = candidateRotation;
            }
        }
        return best;
    }

    private void Awake()
    {
        harmony = new Harmony("local.minemogul.flowmatchedreplacement");
        harmony.PatchAll(typeof(FlowMatchedReplacement).Assembly);
        Logger.LogInfo("Flow-Matched Replacement loaded.");
    }

    private void OnDestroy()
    {
        if (harmony != null) harmony.UnpatchSelf();
        if (blue) Destroy(blue);
    }

    private sealed class Replacement
    {
        public BuildingObject Old, Ghost, Prefab;
        public Quaternion OriginalRotation;
        public bool WasEligibleForSnapping;
        public Vector3 Position;
        public readonly List<B3Body> Disabled = new List<B3Body>();
    }

    private static int Group(BuildingObject building)
    {
        int id = (int)building.SavableObjectID;
        if ((id >= 101 && id <= 158) || (id >= 900071 && id <= 900082)) return 1;
        if (id >= 201 && id <= 224) return 2;
        return 0;
    }

    private static BoxCollider[] Boxes(BuildingObject building)
    {
        if (building.BuildingPlacementColliderObject)
        {
            var boxes = building.BuildingPlacementColliderObject.GetComponentsInChildren<BoxCollider>();
            if (boxes.Length != 0) return boxes;
        }
        return building.PhysicalColliderObject
            ? building.PhysicalColliderObject.GetComponentsInChildren<BoxCollider>()
            : new BoxCollider[0];
    }

    private static Bounds Footprint(BoxCollider[] boxes)
    {
        Bounds bounds = new Bounds(boxes[0].transform.TransformPoint(boxes[0].center), Vector3.zero);
        foreach (var box in boxes)
        {
            for (int corner = 0; corner < 8; corner++)
            {
                var signs = new Vector3((corner & 1) == 0 ? -1 : 1,
                    (corner & 2) == 0 ? -1 : 1, (corner & 4) == 0 ? -1 : 1);
                bounds.Encapsulate(box.transform.TransformPoint(
                    box.center + Vector3.Scale(box.size * 0.5f, signs)));
            }
        }
        return bounds;
    }

    private static int Match(List<Transform> replacement, List<Transform> original)
    {
        if (replacement == null || original == null) return 0;
        int matches = 0;
        foreach (var point in replacement)
        {
            foreach (var oldPoint in original)
            {
                if ((point.position - oldPoint.position).sqrMagnitude > 0.0625f) continue;
                matches++;
                break;
            }
        }
        return matches;
    }

    private static BuildingObject GetTarget(BoxCollider[] boxes, BuildingObject ghost, int mask, HashSet<B3Body> bodies, BuildingObject preferred = null)
    {
        BuildingObject target = null;
        var hits = new List<B3Body>();
        foreach (var box in boxes)
        {
            hits.Clear();
            B3Physics.OverlapBox(box.transform.TransformPoint(box.center),
                Vector3.Scale(box.size * 0.5f, box.transform.lossyScale), box.transform.rotation, hits, mask);
            foreach (var hit in hits)
            {
                if (!hit) continue;
                var owner = hit.GetComponentInParent<BuildingObject>();
                if (preferred && owner != preferred) continue;
                if (!owner) return null;
                if (owner == ghost || owner.IsGhost) continue;
                if (target && target != owner) return null;
                target = owner;
                bodies.Add(hit);
            }
        }
        return target;
    }

    [HarmonyPatch]
    private static class Placement
    {
        private static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(BuildingManager), "CanPlaceObject", new[]
            {
                typeof(Vector3Int), typeof(BuildingObject), typeof(Quaternion), typeof(bool),
                typeof(bool), typeof(PlacementNodeRequirement), typeof(BuildingPlacementNode).MakeByRefType(),
                typeof(ToolBuilder)
            });
        }

        private static bool Prefix(BuildingManager __instance, ref Vector3Int position, BuildingObject objPrefab,
            bool canBePlacedInTerrain, PlacementNodeRequirement placementNodeRequirement, ToolBuilder activeTool,
            ref bool ____isEligibleForSnapping, ref CanPlaceBuilding __result, out Replacement __state)
        {
            __state = null;
            preview = null;
            if (aimedBelt)
            {
                position = aimedBeltGrid;
                __result = CanPlaceBuilding.Invalid;
            }
            if (firingTool == activeTool) pending = null;
            if (!activeTool || !objPrefab || placementNodeRequirement != PlacementNodeRequirement.None) return !aimedBelt;
            var ghost = __instance.GetGhostObject();
            if (!ghost || ghost.SavableObjectID != objPrefab.SavableObjectID) return !aimedBelt;
            var expected = (Vector3)position + new Vector3(0.5f, 0f, 0.5f) + ghost.BuildModePlacementOffset;
            if ((ghost.transform.position - expected).sqrMagnitude > 0.0001f) return !aimedBelt;
            int group = Group(objPrefab);
            if (group == 0) return !aimedBelt;

            var boxes = Boxes(ghost);
            if (boxes.Length == 0) return !aimedBelt;
            int mask = __instance.GetBuildingPlacementLayerMask(canBePlacedInTerrain);
            var bodies = new HashSet<B3Body>();
            var old = GetTarget(boxes, ghost, mask, bodies, aimedBelt);
            if (!old || !old.Definition || old.SavableObjectID == objPrefab.SavableObjectID || Group(old) != group) return !aimedBelt;
            if (aimedBelt || (Group(old) == 1 && CanMatchBelt(objPrefab, old)))
            {
                if (!aimedBelt) return true;
                float error = BeltPortError(ghost, old, ghost.transform.position, ghost.transform.rotation);
                if (error > 0.0625f) return false;
            }
            var oldBoxes = Boxes(old);
            if (oldBoxes.Length == 0) return !aimedBelt;

            var original = ghost.transform.rotation;
            var oldFootprint = Footprint(oldBoxes);
            Quaternion best = original;
            int bestScore = -1;
            for (int step = 0; step < (group == 1 && !aimedBelt ? 4 : 1); step++)
            {
                ghost.transform.rotation = group == 1 && !aimedBelt
                    ? old.transform.rotation * Quaternion.Euler(0f, step * 90f, 0f)
                    : original;
                var proposed = Footprint(boxes);
                var offset = proposed.center - oldFootprint.center;
                if (!aimedBelt && (Mathf.RoundToInt(proposed.size.x) != Mathf.RoundToInt(oldFootprint.size.x)
                    || Mathf.RoundToInt(proposed.size.z) != Mathf.RoundToInt(oldFootprint.size.z)
                    || new Vector2(offset.x, offset.z).sqrMagnitude > 0.4225f)) continue;
                int score = group == 1
                    ? Match(ghost.ConveyorOutputSnapPositions, old.ConveyorOutputSnapPositions) * 2
                        + Match(ghost.ConveyorInputSnapPositions, old.ConveyorInputSnapPositions)
                    : 0;
                if (score <= bestScore) continue;
                bestScore = score;
                best = ghost.transform.rotation;
            }

            ghost.transform.rotation = best;
            bodies.Clear();
            if (bestScore < 0 || GetTarget(boxes, ghost, mask, bodies, aimedBelt) != old)
            {
                ghost.transform.rotation = original;
                return !aimedBelt;
            }

            __state = new Replacement
            {
                Old = old, Ghost = ghost, Prefab = objPrefab, OriginalRotation = original,
                Position = expected, WasEligibleForSnapping = ____isEligibleForSnapping
            };
            ____isEligibleForSnapping = false;
            foreach (var body in bodies)
            {
                if (!body.IsCreated) continue;
                __state.Disabled.Add(body);
                body.SetPhysicsEnabled(false);
            }
            return true;
        }

        private static Exception Finalizer(Exception __exception, CanPlaceBuilding __result,
            ToolBuilder activeTool, ref bool ____isEligibleForSnapping, Replacement __state)
        {
            if (__state == null) return __exception;
            foreach (var body in __state.Disabled)
                if (body && body.IsCreated) body.SetPhysicsEnabled(true);
            ____isEligibleForSnapping = __state.WasEligibleForSnapping;
            if (__exception == null && __result == CanPlaceBuilding.Valid)
            {
                preview = __state;
                if (firingTool == activeTool) pending = __state;
            }
            else if (__state.Ghost)
            {
                __state.Ghost.transform.rotation = __state.OriginalRotation;
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(BuildingManager), "UpdateGhostObject")]
    private static class Preview
    {
        private static bool Prefix(BuildingManager __instance, ref Vector3Int position, ref BuildingObject prefab,
            ref Quaternion rotation, ToolBuilder activeTool)
        {
            aimedBelt = null;
            if (hold != null && !batchTarget) return false;
            if (prefab && HasBeltPorts(prefab) && activeTool)
            {
                var target = FindBelt(__instance, activeTool, position, prefab);
                if (IsReplacementTarget(target, prefab, activeTool.Definition))
                {
                    var grid = AnchorGrid(__instance, target);
                    Quaternion matchedRotation;
                    var variant = SelectBelt(activeTool, target, grid, prefab, out matchedRotation);
                    if (variant)
                    {
                        aimedBelt = target;
                        aimedBeltGrid = grid;
                        position = grid;
                        prefab = variant;
                        rotation = matchedRotation;
                    }
                }
            }

            // The game only creates a ghost when none exists, even if the prefab argument changed.
            var current = __instance.GetGhostObject();
            if (current && prefab && current.SavableObjectID != prefab.SavableObjectID)
                __instance.CleanUpGhostObject();
            return true;
        }

        private static Exception Finalizer(Exception __exception)
        {
            aimedBelt = null;
            return __exception;
        }

        private static void Postfix(BuildingManager __instance)
        {
            if (hold != null && !batchTarget) return;
            if (preview != null) Tint(__instance, preview.Ghost, false);
        }

        internal static void Tint(BuildingManager manager, BuildingObject ghost, bool force)
        {
            if (!ghost || !manager.GhostMaterial) return;
            var normal = manager.GhostMaterial;
            if (!blue)
            {
                blue = new Material(normal) { hideFlags = HideFlags.HideAndDontSave };
                foreach (var property in new[] { "_BaseColor", "_Color", "_EmissionColor" })
                {
                    if (!blue.HasProperty(property)) continue;
                    float alpha = blue.GetColor(property).a;
                    blue.SetColor(property, new Color(0.12f, 0.48f, 1f, alpha));
                }
            }
            foreach (var renderer in ghost.GetComponentsInChildren<Renderer>())
            {
                if (ghost.ExtraGhostRenderers && renderer.transform.IsChildOf(ghost.ExtraGhostRenderers.transform))
                    continue;
                var materials = renderer.sharedMaterials;
                bool changed = false;
                for (int i = 0; i < materials.Length; i++)
                {
                    if (materials[i] != normal && (!force || materials[i] == blue
                        || manager.MaterialsToNotReplaceOnBuildingGhost.Contains(materials[i]))) continue;
                    materials[i] = blue;
                    changed = true;
                }
                if (changed) renderer.sharedMaterials = materials;
            }
        }
    }

    [HarmonyPatch(typeof(ToolBuilder), "PrimaryFire")]
    private static class Build
    {
        private static bool Prefix(ToolBuilder __instance, out int __state)
        {
            __state = __instance.CurrentPrefabIndex;
            if (!batchTarget && hold != null) ClearHold(Singleton<BuildingManager>.Instance);
            firingTool = __instance;
            pending = null;
            placed = null;
            var manager = Singleton<BuildingManager>.Instance;
            if (!manager || !__instance.Definition) return !batchTarget;
            var prefab = __instance.Definition.BuildingPrefabs[__state];
            var camera = __instance.Owner ? __instance.Owner.GetComponentInChildren<Camera>() : null;
            if (!HasBeltPorts(prefab) || !camera) return !batchTarget;
            CombinedHit hit;
            var point = CombinedPhysics.Raycast(camera.transform.position, camera.transform.forward,
                out hit, __instance.UseRange, manager.BuildingPlacementRaycastLayer)
                ? hit.point : camera.transform.position + camera.transform.forward * __instance.UseRange;
            var grid = manager.GetClosestGridPosition(point);
            var target = FindBelt(manager, __instance, grid, prefab);
            manager.UpdateGhostObject(grid, prefab, __instance.CurrentRotation, __instance);
            if (!IsReplacementTarget(target, prefab, __instance.Definition)) return !batchTarget;
            Quaternion matchedRotation;
            if (!SelectBelt(__instance, target, AnchorGrid(manager, target), prefab, out matchedRotation))
                return !batchTarget;
            if (preview == null || preview.Old != target) return false;
            int index = __instance.Definition.BuildingPrefabs.IndexOf(preview.Prefab);
            if (index < 0) return false;
            __instance.CurrentPrefabIndex = index;
            aimedBelt = target;
            aimedBeltGrid = AnchorGrid(manager, target);
            return true;
        }

        private static Exception Finalizer(ToolBuilder __instance, int __state, Exception __exception)
        {
            __instance.CurrentPrefabIndex = __state;
            aimedBelt = null;
            var committed = pending;
            var old = committed == null ? null : committed.Old;
            var replacement = placed;
            firingTool = null;
            pending = null;
            placed = null;
            if (__exception == null && old && replacement)
            {
                if (batchTarget)
                {
                    batchPlaced = old == batchTarget;
                    if (batchPlaced && hold != null) RememberGhost(committed, hold);
                }
                else if (HasBeltPorts(old) && HasBeltPorts(replacement))
                {
                    hold = new HoldReplacement
                    {
                        Owner = __instance.Owner, From = old.Definition, To = replacement.Definition,
                        PrefabIndex = __state, NextSwap = Time.unscaledTime + 0.35f, Seed = new BeltPorts(old)
                    };
                    if (old.Definition == replacement.Definition)
                        hold.Seed.RequiredVariant = old.SavableObjectID;
                    RememberGhost(committed, hold);
                    ShowHeldGhost(Singleton<BuildingManager>.Instance, hold);
                }
                // The native placement schedules an empty stack for destruction.
                // Remove that slot before the refund can merge into the expiring stack.
                if (old.Definition == replacement.Definition && __instance.Quantity <= 0)
                {
                    var inventory = FindFirstObjectByType<PlayerInventory>();
                    if (inventory && inventory.Items.Contains(__instance))
                        inventory.RemoveFromInventory(__instance);
                }
                old.TryTakeOrPack();
                if (old) old.gameObject.SetActive(false);
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(BuildingObject), "Awake")]
    private static class Capture
    {
        private static void Postfix(BuildingObject __instance)
        {
            if (pending == null || __instance.IsGhost || __instance == pending.Old) return;
            if (__instance.SavableObjectID == pending.Prefab.SavableObjectID
                && (__instance.transform.position - pending.Position).sqrMagnitude < 0.0001f)
                placed = __instance;
        }
    }
}












