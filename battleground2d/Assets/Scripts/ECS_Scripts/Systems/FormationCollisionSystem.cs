using Unity.Burst;
using Unity.Collections;
using Unity.Entities;
using Unity.Entities.UniversalDelegates;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;

[UpdateAfter(typeof(FormationManagerSystem))]
public class FormationCollisionSystem : SystemBase
{
    private EndSimulationEntityCommandBufferSystem _ecbSystem;
    private EntityQuery _formationGroupsQuery;

    protected override void OnCreate()
    {
        _ecbSystem = World.GetOrCreateSystem<EndSimulationEntityCommandBufferSystem>();
        _formationGroupsQuery = GetEntityQuery(typeof(FormationGroupComponent));
    }

    protected override void OnUpdate()
    {
        var ecb = _ecbSystem.CreateCommandBuffer();

        // 1. COLLECT GROUPS
        var groupEntities = _formationGroupsQuery.ToEntityArray(Allocator.TempJob);
        var groupComponents = _formationGroupsQuery.ToComponentDataArray<FormationGroupComponent>(Allocator.TempJob);

        // Track which groups are colliding
        var groupCollisions = new NativeArray<bool>(groupEntities.Length, Allocator.TempJob);
        var newAnchorPositions = new NativeArray<float2>(groupEntities.Length, Allocator.TempJob);
        var enemyContactPairs = new NativeQueue<int2>(Allocator.TempJob);

        // 2. BROAD-PHASE: Group vs Group AABB checks
        var collisionJob = new GroupCollisionJob
        {
            GroupEntities = groupEntities,
            GroupComponents = groupComponents,
            GroupCollisions = groupCollisions,
            NewAnchorPositions = newAnchorPositions,
            EnemyContactPairs = enemyContactPairs.AsParallelWriter()
        };
        var collisionHandle = collisionJob.Schedule(groupEntities.Length, 64, Dependency);
        collisionHandle.Complete();


        //check for colliding groups and update Status if enemies
        var enemyContactMap = new NativeHashMap<Entity, bool>(math.max(1, groupEntities.Length), Allocator.Temp);
        while (enemyContactPairs.TryDequeue(out int2 pair))
        {
            enemyContactMap.TryAdd(groupEntities[pair.x], true);
            enemyContactMap.TryAdd(groupEntities[pair.y], true);
        }
        enemyContactPairs.Dispose();

        // Create lookup: Group Entity -> isColliding
        var groupCollisionMap = new NativeHashMap<Entity, bool>(groupEntities.Length, Allocator.Temp);
        for (int i = 0; i < groupEntities.Length; i++)
        {
            groupCollisionMap.TryAdd(groupEntities[i], groupCollisions[i]);
        }
        var groupCommandMap = new NativeHashMap<Entity, OrderData>(groupEntities.Length, Allocator.Temp);

        Entities
            .WithReadOnly(groupCollisionMap)
            .WithReadOnly(enemyContactMap)
            .ForEach((Entity entity, ref FormationGroupComponent formationGroup, ref OrderData order) => {
                if (!groupCollisionMap.TryGetValue(entity, out var formationGroupIsColliding)) return;
                bool isColliding = formationGroupIsColliding;
                formationGroup.isColliding = isColliding;

                if(formationGroup.FormationGroupStatus== FormationStatusEnum.Hold || formationGroup.FormationGroupStatus == FormationStatusEnum.Engaged)
                {
                    formationGroup.FormationGroupStatus = enemyContactMap.TryGetValue(entity, out _) ? FormationStatusEnum.Engaged : FormationStatusEnum.Hold;
                }

                groupCommandMap.TryAdd(entity, order);

            }).Run();

        // 3. PROPAGATE TO UNITS
        Entities
            .WithReadOnly(groupCollisionMap)
            .WithReadOnly(groupCommandMap)
            .ForEach((Entity entity, ref FormationComponent formation) =>
            {
                if (!formation.FormationGroupEntity.HasValue) return;

                if (!groupCollisionMap.TryGetValue(formation.FormationGroupEntity.Value, out var formationGroupIsColliding)) return;

                bool isColliding = false;
                if (groupCollisionMap.TryGetValue(formation.FormationGroupEntity.Value, out bool collisionStatus))
                {
                    isColliding = collisionStatus;
                }

                //// Update group collision status
                //formationGroup.isColliding = isColliding;
                //formationGroup.ShouldUpdateAnchorToCurrentPosition = isColliding;

                // Update unit collision mode
                var newColliderStatus = isColliding ?
                    FormationColliderStatus.Individual :
                    FormationColliderStatus.Group;

                bool wantsIndividual = isColliding;
                bool isIndividual = formation.ColliderStatus == FormationColliderStatus.Individual;

                if (wantsIndividual && !isIndividual)
                {
                    ecb.AddComponent<CollidableTag>(entity);
                    //formationStatus.Value = FormationStatusEnum.Engaged;
                    formation.ColliderStatus = FormationColliderStatus.Individual;
                }
                else if (!wantsIndividual && isIndividual)
                {
                    ecb.RemoveComponent<CollidableTag>(entity);
                    //formationStatus.Status = FormationStatusEnum.Hold;
                    formation.ColliderStatus = FormationColliderStatus.Group;
                }


                formation.PreviousColliderStatus = formation.ColliderStatus;
                formation.ColliderStatus = newColliderStatus;

            }).Run();

        Entities
  .WithReadOnly(groupCollisionMap)
  .ForEach((Entity entity, ref FormationGroupComponent formationGroup) =>
  {
      if (groupCollisionMap.TryGetValue(entity, out var isColliding))
          formationGroup.isColliding = isColliding;
  }).Run();

        // Cleanup
        newAnchorPositions.Dispose();

        // Cleanup
        groupEntities.Dispose();
        groupComponents.Dispose();
        groupCollisions.Dispose();
        groupCollisionMap.Dispose();
        enemyContactMap.Dispose();
    }

    [BurstCompile]
    private struct GroupCollisionJob : IJobParallelFor
    {
        [ReadOnly] public NativeArray<Entity> GroupEntities;
        [ReadOnly] public NativeArray<FormationGroupComponent> GroupComponents;
        public NativeArray<bool> GroupCollisions;
        public NativeArray<float2> NewAnchorPositions;

        public NativeQueue<int2>.ParallelWriter EnemyContactPairs;

        public void Execute(int index)
        {
            var groupA = GroupComponents[index];
            bool isColliding = false;

            // Check against all other groups
            for (int j = index + 1; j < GroupEntities.Length; j++)
            {
                var groupB = GroupComponents[j];
                //Debug.Log($"Collision check[j:{isColliding}]");

                if (AABBOverlap(groupA.BoundsMin, groupA.BoundsMax, groupB.BoundsMin, groupB.BoundsMax))
                {
                    // Both groups are colliding with each other
                    isColliding = true;
                    GroupCollisions[j] = true; // Mark the other group as colliding too
                                               // Don't break - continue to find all collisions
                    if (groupA.UnitType != groupB.UnitType &&
                        groupA.AliveUnitCount > 0 &&
                        groupB.AliveUnitCount > 0)
                    {
                        EnemyContactPairs.Enqueue(new int2(index, j));
                    }
                    // Calculate radii for both formations
                    //float2 halfSizeA = (groupA.BoundsMax - groupA.BoundsMin) * 0.5f;
                    //float radiusA = math.min(halfSizeA.x, halfSizeA.y);

                    //float2 halfSizeB = (groupB.BoundsMax - groupB.BoundsMin) * 0.5f;
                    //float radiusB = math.min(halfSizeB.x, halfSizeB.y);
                    float2 halfSizeA = (groupA.BoundsMax - groupA.BoundsMin) * 0.5f;
                    float radiusA = math.max(halfSizeA.x, halfSizeA.y);

                    float2 halfSizeB = (groupB.BoundsMax - groupB.BoundsMin) * 0.5f;
                    float radiusB = math.max(halfSizeB.x, halfSizeB.y);


                    // Direction from A to B
                    float2 toB = groupB.AnchorPosition - groupA.AnchorPosition;
                    float lenSq = math.lengthsq(toB);

                    float2 engagementPointA;
                    float2 engagementPointB;

                    if (lenSq > 0.001f)
                    {
                        float2 direction = math.normalize(toB);
                        float totalSeparation = radiusA + radiusB;

                        // Set anchor so edges touch
                        engagementPointA = groupB.AnchorPosition - direction * radiusB;
                        engagementPointB = groupA.AnchorPosition + direction * radiusA;
                    }
                    else
                    {
                        // If anchors are at the same position, just offset along X
                        engagementPointA = groupA.AnchorPosition - new float2(radiusA, 0);
                        engagementPointB = groupB.AnchorPosition + new float2(radiusB, 0);
                    }

                    NewAnchorPositions[index] = engagementPointA;
                    NewAnchorPositions[j] = engagementPointB;
                }
            }
            // If we found any collisions, mark this group as colliding
            // (or keep existing true value if already set by another thread)
            if (isColliding)
            {
                GroupCollisions[index] = true;
            }
        }
    }

    public static void DrawAABB(float2 min, float2 max, Color color)
    {
        Vector3 bottomLeft = new Vector3(min.x, min.y, 0);
        Vector3 bottomRight = new Vector3(max.x, min.y, 0);
        Vector3 topLeft = new Vector3(min.x, max.y, 0);
        Vector3 topRight = new Vector3(max.x, max.y, 0);

        Debug.DrawLine(bottomLeft, bottomRight, color);
        Debug.DrawLine(bottomRight, topRight, color);
        Debug.DrawLine(topRight, topLeft, color);
        Debug.DrawLine(topLeft, bottomLeft, color);
    }

    public static bool AABBOverlap(float2 minA, float2 maxA, float2 minB, float2 maxB)
    {
        return !(maxA.x < minB.x || minA.x > maxB.x || maxA.y < minB.y || minA.y > maxB.y);
    }
    public static void DrawAnchorPoint(float2 position, Color color, float size = 0.5f)
    {
        Vector3 center = new Vector3(position.x, position.y, 0);
        Vector3 left = center + new Vector3(-size, 0, 0);
        Vector3 right = center + new Vector3(size, 0, 0);
        Vector3 top = center + new Vector3(0, size, 0);
        Vector3 bottom = center + new Vector3(0, -size, 0);

        Debug.DrawLine(left, right, color);
        Debug.DrawLine(top, bottom, color);
    }
}
public struct FormationCollisionTag : IBufferElementData
{
    //public Entity entity;
    //public float2 position;
    //public float radius;

    //public EntitySpawner.UnitType unitType;

    //// other date
    //public Translation CollisionSourceTranslation;
    //public ECS_CircleCollider2DAuthoring CollisionSourceCollider;
    //public ECS_PhysicsBody2DAuthoring CollisionSourceBody;
}

