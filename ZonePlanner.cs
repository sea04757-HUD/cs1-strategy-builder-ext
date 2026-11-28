using System;
using System.Collections.Generic;
using UnityEngine;

namespace StrategyBuilderExtMod
{
    /// <summary>
    /// Both public methods must be called on the SimulationManager simulation thread.
    /// Zones contiguously inside enclosed road grids (skipping outer-perimeter wilderness faces
    /// whenever interior blocks exist).
    /// </summary>
    public static class ZonePlanner
    {
        public const int MaxRequestedCells = 400;
        public const int MaxDistrictId = 127;
        private const float CellSize = 8f;
        private const float MinOwnRoadDist = 2f;
        private const float MaxOwnRoadDist = 48f;
        private const float MinOppositeRoadDist = 8f;
        private const float MaxBlockSpan = 260f;
        private const float MinEnclosedWidth = 44f;
        private const float MinEnclosedLength = 44f;
        private const float PollutionSafeDist = 120f;
        private const float PollutionSafeDistSq = PollutionSafeDist * PollutionSafeDist;
        private const float HighwayBufferDist = 96f;
        private const float HighwayBufferDistSq = HighwayBufferDist * HighwayBufferDist;
        private const float SameCourtyardTolSq = 36f * 36f;
        private const float OtherZoneProximitySq = 36f * 36f;
        private const float SpatialCellSize = 128f;

        private sealed class RoadSpatialIndex
        {
            public readonly List<RoadSegment2D> Segments;
            private readonly Dictionary<long, List<int>> _buckets = new Dictionary<long, List<int>>();

            public RoadSpatialIndex(List<RoadSegment2D> segments)
            {
                Segments = segments;
                for (int i = 0; i < segments.Count; i++)
                {
                    RoadSegment2D s = segments[i];
                    int minCx = CellCoord(s.MinX - 2f);
                    int maxCx = CellCoord(s.MaxX + 2f);
                    int minCz = CellCoord(s.MinZ - 2f);
                    int maxCz = CellCoord(s.MaxZ + 2f);
                    for (int cx = minCx; cx <= maxCx; cx++)
                    {
                        for (int cz = minCz; cz <= maxCz; cz++)
                        {
                            long key = PackKey(cx, cz);
                            List<int> list;
                            if (!_buckets.TryGetValue(key, out list))
                            {
                                list = new List<int>();
                                _buckets[key] = list;
                            }
                            list.Add(i);
                        }
                    }
                }
            }

            public static int CellCoord(float v)
            {
                return (int)Math.Floor(v / SpatialCellSize);
            }

            public static long PackKey(int cx, int cz)
            {
                return ((long)cx << 32) | (uint)cz;
            }

            public bool TryGetBucket(int cx, int cz, out List<int> list)
            {
                return _buckets.TryGetValue(PackKey(cx, cz), out list);
            }
        }

        private enum ZoneFamily
        {
            None = 0,
            Residential = 1,
            Commercial = 2,
            Industrial = 3,
            Office = 4
        }

        private struct RoadSegment2D
        {
            public float Ax;
            public float Az;
            public float Bx;
            public float Bz;
            public float MinX;
            public float MaxX;
            public float MinZ;
            public float MaxZ;
        }

        private struct BlockCandidate
        {
            public int BlockId;
            public Vector3 Center;
            public Vector3 CourtyardCenter;
            public int FreeCells;
            public bool IsInterior;
            public bool HasOtherZoneInBlock;
            public float CourtyardDistSq;
            public float DistSq;
        }

        public static Dictionary<string, object> PreviewAutoZone(
            string zoneKey, int districtId, int requestedCells)
        {
            return Scan(zoneKey, districtId, requestedCells, false);
        }

        public static Dictionary<string, object> ExecuteAutoZone(
            string zoneKey, int districtId, int requestedCells)
        {
            return Scan(zoneKey, districtId, requestedCells, true);
        }

        private static Dictionary<string, object> Scan(
            string zoneKey, int districtId, int requestedCells, bool execute)
        {
            if (requestedCells < 1 || requestedCells > MaxRequestedCells)
            {
                throw new ArgumentOutOfRangeException(
                    "requestedCells", requestedCells, "Expected a value from 1 to 400.");
            }

            if (districtId < 0 || districtId > MaxDistrictId)
            {
                throw new ArgumentOutOfRangeException(
                    "districtId", districtId, "Expected a value from 0 to 127.");
            }

            ItemClass.Zone targetZone = ResolveZone(zoneKey);
            byte district = (byte)districtId;
            ZoneManager zoneManager = ZoneManager.instance;
            GameAreaManager areaManager = GameAreaManager.instance;
            DistrictManager districtManager = DistrictManager.instance;

            if (zoneManager == null || zoneManager.m_blocks.m_buffer == null || areaManager == null)
            {
                throw new InvalidOperationException("ZoneManager or GameAreaManager is unavailable.");
            }
            if (district != 0)
            {
                if (districtManager == null || districtManager.m_districts.m_buffer == null
                    || district >= districtManager.m_districts.m_buffer.Length
                    || (districtManager.m_districts.m_buffer[district].m_flags & District.Flags.Created) == 0)
                {
                    throw new ArgumentException("District does not exist: " + districtId, "districtId");
                }
            }

            List<RoadSegment2D> roadSegments = CollectRoadSegments();
            RoadSpatialIndex roadIndex = new RoadSpatialIndex(roadSegments);
            ZoneBlock[] blocks = zoneManager.m_blocks.m_buffer;
            int totalBlocks = Math.Min((int)zoneManager.m_blocks.m_size, blocks.Length);

            ZoneFamily targetFamily = GetZoneFamily(targetZone);
            ZoneFamily conflictFamily = GetConflictFamily(targetFamily);
            List<Vector3> sameFamilyPoints = new List<Vector3>();
            List<Vector3> conflictFamilyPoints = new List<Vector3>();
            List<Vector3> otherFamilyPoints = new List<Vector3>();
            List<Vector3> otherFamilyCourtyards = new List<Vector3>();

            List<BlockCandidate> interiorCandidates = new List<BlockCandidate>();
            List<BlockCandidate> allCandidates = new List<BlockCandidate>();

            for (int blockId = 1; blockId < totalBlocks; blockId++)
            {
                uint flags = blocks[blockId].m_flags;
                if ((flags & ZoneBlock.FLAG_CREATED) == 0 ||
                    (flags & ZoneBlock.FLAG_DELETED) != 0)
                {
                    continue;
                }

                Vector3 avgCellPos;
                Vector3 otherAvgPos;
                bool hasOtherInBlock;
                int maxCol;
                int freeCount = InspectBlock(
                    blocks, blockId, areaManager, districtManager, district,
                    targetFamily, conflictFamily, sameFamilyPoints, conflictFamilyPoints, otherFamilyPoints,
                    out avgCellPos, out otherAvgPos, out hasOtherInBlock, out maxCol);

                float angle = blocks[blockId].m_angle;
                Vector3 xDir = new Vector3(Mathf.Cos(angle), 0f, Mathf.Sin(angle));
                Vector3 zDir = new Vector3(Mathf.Sin(angle), 0f, -Mathf.Cos(angle));

                if (hasOtherInBlock)
                {
                    Vector3 otherCourtyard = otherAvgPos;
                    if (TryCheckEnclosedGrid(otherAvgPos, xDir, zDir, roadIndex, out otherCourtyard))
                    {
                        otherFamilyCourtyards.Add(otherCourtyard);
                    }
                }

                if (freeCount <= 0) continue;

                Vector3 courtyardCenter = avgCellPos;
                bool isInterior = maxCol >= 2 && TryCheckEnclosedGrid(avgCellPos, xDir, zDir, roadIndex, out courtyardCenter);

                BlockCandidate cand = new BlockCandidate
                {
                    BlockId = blockId,
                    Center = avgCellPos,
                    CourtyardCenter = isInterior ? courtyardCenter : avgCellPos,
                    FreeCells = freeCount,
                    IsInterior = isInterior,
                    HasOtherZoneInBlock = hasOtherInBlock,
                    CourtyardDistSq = 0f,
                    DistSq = 0f
                };
                allCandidates.Add(cand);
                if (isInterior)
                {
                    interiorCandidates.Add(cand);
                }
            }

            // 1. Strictly prefer blocks inside 4-way enclosed road grids; only fall back if no enclosed grid exists
            List<BlockCandidate> activeList = interiorCandidates.Count > 0 ? interiorCandidates : allCandidates;
            bool usedInteriorOnly = interiorCandidates.Count > 0;

            // 2. Prevent mixing residential, commercial, industrial, and office within the same block or enclosed courtyard
            if (otherFamilyPoints.Count > 0 && activeList.Count > 0)
            {
                List<BlockCandidate> pureList = new List<BlockCandidate>();
                for (int i = 0; i < activeList.Count; i++)
                {
                    BlockCandidate c = activeList[i];
                    if (c.HasOtherZoneInBlock) continue;
                    if (otherFamilyCourtyards.Count > 0 &&
                        MinDistSq2D(c.CourtyardCenter, otherFamilyCourtyards) < SameCourtyardTolSq)
                    {
                        continue;
                    }
                    if (MinDistSq2D(c.Center, otherFamilyPoints) < OtherZoneProximitySq)
                    {
                        continue;
                    }
                    pureList.Add(c);
                }
                if (pureList.Count > 0)
                {
                    activeList = pureList;
                }
            }

            // 3. Keep industrial and residential zones separated by pollution safe distance when possible
            if (conflictFamilyPoints.Count > 0 && activeList.Count > 0)
            {
                List<BlockCandidate> safeList = new List<BlockCandidate>();
                for (int i = 0; i < activeList.Count; i++)
                {
                    if (MinDistSq2D(activeList[i].Center, conflictFamilyPoints) >= PollutionSafeDistSq)
                    {
                        safeList.Add(activeList[i]);
                    }
                }
                if (safeList.Count > 0)
                {
                    activeList = safeList;
                }
            }

            // 4. Keep highway exit/entry ramp junctions clear (96m queue buffer) to prevent highway backup
            List<Vector3> highwayJunctions = CollectHighwayJunctionPoints();
            bool avoidedHighwayBuffer = false;
            if (highwayJunctions.Count > 0 && activeList.Count > 0)
            {
                List<BlockCandidate> clearList = new List<BlockCandidate>();
                for (int i = 0; i < activeList.Count; i++)
                {
                    if (MinDistSq2D(activeList[i].Center, highwayJunctions) >= HighwayBufferDistSq)
                    {
                        clearList.Add(activeList[i]);
                    }
                }
                if (clearList.Count > 0)
                {
                    avoidedHighwayBuffer = (clearList.Count < activeList.Count);
                    activeList = clearList;
                }
            }

            int cellCount = 0;
            int blockCount = 0;
            Vector3 sample = Vector3.zero;

            if (activeList.Count > 0)
            {
                int seedIdx = SelectSeedIndex(activeList, sameFamilyPoints, conflictFamilyPoints, otherFamilyPoints);

                Vector3 seedPos = activeList[seedIdx].Center;
                Vector3 seedCourtyard = activeList[seedIdx].CourtyardCenter;
                for (int i = 0; i < activeList.Count; i++)
                {
                    BlockCandidate c = activeList[i];
                    Vector3 diff = c.Center - seedPos;
                    c.DistSq = diff.x * diff.x + diff.z * diff.z;
                    Vector3 cDiff = c.CourtyardCenter - seedCourtyard;
                    c.CourtyardDistSq = cDiff.x * cDiff.x + cDiff.z * cDiff.z;
                    activeList[i] = c;
                }
                activeList.Sort(CompareByDistance);

                for (int cIdx = 0; cIdx < activeList.Count && cellCount < requestedCells; cIdx++)
                {
                    int blockId = activeList[cIdx].BlockId;
                    int rowCount = blocks[blockId].RowCount;
                    Vector3 origin = blocks[blockId].m_position;
                    float angle = blocks[blockId].m_angle;
                    float cos = Mathf.Cos(angle);
                    float sin = Mathf.Sin(angle);
                    Vector3 xStep = new Vector3(cos, 0f, sin) * CellSize;
                    Vector3 zStep = new Vector3(sin, 0f, -cos) * CellSize;
                    int countBeforeBlock = cellCount;

                    for (int z = 0; z < rowCount && cellCount < requestedCells; z++)
                    {
                        Vector3 zOffset = zStep * (z - 3.5f);
                        for (int x = 0; x < ZoneBlock.COLUMN_COUNT && cellCount < requestedCells; x++)
                        {
                            ulong bit = 1UL << ((z << 3) | x);
                            if ((blocks[blockId].m_valid & bit) == 0 ||
                                (blocks[blockId].m_shared & bit) != 0 ||
                                ((blocks[blockId].m_occupied1 | blocks[blockId].m_occupied2) & bit) != 0 ||
                                blocks[blockId].GetZone(x, z) != ItemClass.Zone.Unzoned)
                            {
                                continue;
                            }

                            Vector3 cellPos = origin + xStep * (x - 3.5f) + zOffset;
                            if (areaManager.PointOutOfArea(cellPos) ||
                                (district != 0 && districtManager.GetDistrict(cellPos) != district))
                            {
                                continue;
                            }

                            if (execute && !blocks[blockId].SetZone(x, z, targetZone))
                            {
                                continue;
                            }

                            if (cellCount == 0)
                            {
                                sample = cellPos;
                            }

                            cellCount++;
                        }
                    }

                    if (cellCount > countBeforeBlock)
                    {
                        blockCount++;
                        if (execute)
                        {
                            blocks[blockId].RefreshZoning((ushort)blockId);
                        }
                    }
                }
            }

            Dictionary<string, object> result = new Dictionary<string, object>();
            result["zone"] = zoneKey;
            result["districtId"] = districtId;
            result["requestedCells"] = requestedCells;
            result["interiorOnly"] = usedInteriorOnly;
            result["avoidedHighwayBuffer"] = avoidedHighwayBuffer;

            if (execute)
            {
                result["zonedCells"] = cellCount;
                result["blocksChanged"] = blockCount;
            }
            else
            {
                result["availableCells"] = cellCount;
                result["plannedCells"] = Math.Min(cellCount, requestedCells);
                result["blocksMatched"] = blockCount;
            }

            if (cellCount > 0)
            {
                result["sampleX"] = (double)sample.x;
                result["sampleY"] = (double)sample.y;
                result["sampleZ"] = (double)sample.z;
            }

            return result;
        }

        private static List<RoadSegment2D> CollectRoadSegments()
        {
            List<RoadSegment2D> list = new List<RoadSegment2D>();
            NetManager nm = NetManager.instance;
            if (nm == null || nm.m_segments.m_buffer == null || nm.m_nodes.m_buffer == null) return list;

            NetSegment[] segs = nm.m_segments.m_buffer;
            NetNode[] nodes = nm.m_nodes.m_buffer;
            int segCount = Math.Min((int)nm.m_segments.m_size, segs.Length);

            for (int i = 1; i < segCount; i++)
            {
                NetSegment.Flags f = segs[i].m_flags;
                if ((f & NetSegment.Flags.Created) == 0 || (f & NetSegment.Flags.Deleted) != 0) continue;
                NetInfo info = segs[i].Info;
                if (info == null || info.m_class == null || info.m_class.m_service != ItemClass.Service.Road) continue;

                ushort sNode = segs[i].m_startNode;
                ushort eNode = segs[i].m_endNode;
                if (sNode == 0 || eNode == 0 || sNode >= nodes.Length || eNode >= nodes.Length) continue;

                Vector3 p0 = nodes[sNode].m_position;
                Vector3 p1 = nodes[eNode].m_position;
                Vector3 chord = p1 - p0;
                float len = Mathf.Sqrt(chord.x * chord.x + chord.z * chord.z);
                if (len < 1f) continue;

                // Approximate curved roads with 2 chords using start/end directions
                Vector3 d0 = segs[i].m_startDirection;
                Vector3 d1 = segs[i].m_endDirection;
                Vector3 mid = (p0 + p1) * 0.5f + (d0 - d1) * (len * 0.125f);
                AddSegment2D(list, p0.x, p0.z, mid.x, mid.z);
                AddSegment2D(list, mid.x, mid.z, p1.x, p1.z);
            }
            return list;
        }

        private static void AddSegment2D(List<RoadSegment2D> list, float ax, float az, float bx, float bz)
        {
            RoadSegment2D seg;
            seg.Ax = ax;
            seg.Az = az;
            seg.Bx = bx;
            seg.Bz = bz;
            seg.MinX = ax < bx ? ax : bx;
            seg.MaxX = ax > bx ? ax : bx;
            seg.MinZ = az < bz ? az : bz;
            seg.MaxZ = az > bz ? az : bz;
            list.Add(seg);
        }

        private static bool TryCheckEnclosedGrid(
            Vector3 center,
            Vector3 xDir,
            Vector3 zDir,
            RoadSpatialIndex roadIndex,
            out Vector3 courtyardCenter)
        {
            courtyardCenter = center;

            // -xDir points back to the block's own road; +xDir points deeper into the block away from the road
            float distOwn = RaycastRoadDistance(center.x, center.z, -xDir.x, -xDir.z, MinOwnRoadDist, MaxOwnRoadDist, roadIndex);
            if (distOwn < 0f) return false;

            float distOpp = RaycastRoadDistance(center.x, center.z, xDir.x, xDir.z, MinOppositeRoadDist, MaxBlockSpan, roadIndex);
            if (distOpp < 0f) return false;
            if (distOwn + distOpp < MinEnclosedWidth) return false;

            float distPosZ = RaycastRoadDistance(center.x, center.z, zDir.x, zDir.z, MinOppositeRoadDist, MaxBlockSpan, roadIndex);
            if (distPosZ < 0f) return false;

            float distNegZ = RaycastRoadDistance(center.x, center.z, -zDir.x, -zDir.z, MinOppositeRoadDist, MaxBlockSpan, roadIndex);
            if (distNegZ < 0f) return false;
            if (distPosZ + distNegZ < MinEnclosedLength) return false;

            // Geometric center of the enclosing road grid cell; blocks inside the same enclosed block share this center
            float shiftX = (distOpp - distOwn) * 0.5f;
            float shiftZ = (distPosZ - distNegZ) * 0.5f;
            courtyardCenter = center + xDir * shiftX + zDir * shiftZ;
            return true;
        }

        private static float RaycastRoadDistance(
            float ox,
            float oz,
            float dx,
            float dz,
            float minDist,
            float maxDist,
            RoadSpatialIndex roadIndex)
        {
            float best = -1f;
            float rayMinX = dx < 0f ? (ox + dx * maxDist) : ox;
            float rayMaxX = dx > 0f ? (ox + dx * maxDist) : ox;
            float rayMinZ = dz < 0f ? (oz + dz * maxDist) : oz;
            float rayMaxZ = dz > 0f ? (oz + dz * maxDist) : oz;

            int minCx = RoadSpatialIndex.CellCoord(rayMinX - 2f);
            int maxCx = RoadSpatialIndex.CellCoord(rayMaxX + 2f);
            int minCz = RoadSpatialIndex.CellCoord(rayMinZ - 2f);
            int maxCz = RoadSpatialIndex.CellCoord(rayMaxZ + 2f);
            List<RoadSegment2D> segments = roadIndex.Segments;

            for (int cx = minCx; cx <= maxCx; cx++)
            {
                for (int cz = minCz; cz <= maxCz; cz++)
                {
                    List<int> bucket;
                    if (!roadIndex.TryGetBucket(cx, cz, out bucket)) continue;
                    for (int bi = 0; bi < bucket.Count; bi++)
                    {
                        RoadSegment2D s = segments[bucket[bi]];
                        if (s.MaxX + 2f < rayMinX || s.MinX - 2f > rayMaxX ||
                            s.MaxZ + 2f < rayMinZ || s.MinZ - 2f > rayMaxZ)
                        {
                            continue;
                        }

                        float sx = s.Bx - s.Ax;
                        float sz = s.Bz - s.Az;
                        float denom = dx * sz - dz * sx;
                        if (denom > -1e-5f && denom < 1e-5f) continue;

                        float qx = s.Ax - ox;
                        float qz = s.Az - oz;
                        float t = (qx * sz - qz * sx) / denom;
                        if (t < minDist || t > maxDist) continue;
                        if (best >= 0f && t >= best) continue;

                        float u = (qx * dz - qz * dx) / denom;
                        if (u < -0.05f || u > 1.05f) continue;

                        best = t;
                    }
                }
            }
            return best;
        }

        private static int InspectBlock(
            ZoneBlock[] blocks,
            int blockId,
            GameAreaManager areaManager,
            DistrictManager districtManager,
            byte district,
            ZoneFamily targetFamily,
            ZoneFamily conflictFamily,
            List<Vector3> sameFamilyPoints,
            List<Vector3> conflictFamilyPoints,
            List<Vector3> otherFamilyPoints,
            out Vector3 avgPos,
            out Vector3 otherAvgPos,
            out bool hasOtherInBlock,
            out int maxCol)
        {
            int rowCount = blocks[blockId].RowCount;
            Vector3 origin = blocks[blockId].m_position;
            float angle = blocks[blockId].m_angle;
            float cos = Mathf.Cos(angle);
            float sin = Mathf.Sin(angle);
            Vector3 xStep = new Vector3(cos, 0f, sin) * CellSize;
            Vector3 zStep = new Vector3(sin, 0f, -cos) * CellSize;

            int freeCount = 0;
            maxCol = -1;
            Vector3 freeSum = Vector3.zero;

            int sameCount = 0;
            Vector3 sameSum = Vector3.zero;
            int conflictCount = 0;
            Vector3 conflictSum = Vector3.zero;
            int otherCount = 0;
            Vector3 otherSum = Vector3.zero;

            for (int z = 0; z < rowCount; z++)
            {
                Vector3 zOffset = zStep * (z - 3.5f);
                for (int x = 0; x < ZoneBlock.COLUMN_COUNT; x++)
                {
                    ulong bit = 1UL << ((z << 3) | x);
                    if ((blocks[blockId].m_valid & bit) == 0 ||
                        (blocks[blockId].m_shared & bit) != 0)
                    {
                        continue;
                    }

                    ItemClass.Zone cellZone = blocks[blockId].GetZone(x, z);
                    Vector3 cellPos = origin + xStep * (x - 3.5f) + zOffset;

                    if (cellZone != ItemClass.Zone.Unzoned)
                    {
                        ZoneFamily fam = GetZoneFamily(cellZone);
                        if (fam == targetFamily)
                        {
                            sameSum += cellPos;
                            sameCount++;
                        }
                        else if (fam != ZoneFamily.None)
                        {
                            otherSum += cellPos;
                            otherCount++;
                            if (conflictFamily != ZoneFamily.None && fam == conflictFamily)
                            {
                                conflictSum += cellPos;
                                conflictCount++;
                            }
                        }
                        continue;
                    }

                    if (((blocks[blockId].m_occupied1 | blocks[blockId].m_occupied2) & bit) != 0)
                    {
                        continue;
                    }

                    if (areaManager.PointOutOfArea(cellPos) ||
                        (district != 0 && districtManager.GetDistrict(cellPos) != district))
                    {
                        continue;
                    }
                    freeSum += cellPos;
                    freeCount++;
                    if (x > maxCol) maxCol = x;
                }
            }

            if (sameCount > 0)
            {
                sameFamilyPoints.Add(sameSum / sameCount);
            }
            if (conflictCount > 0)
            {
                conflictFamilyPoints.Add(conflictSum / conflictCount);
            }
            hasOtherInBlock = otherCount > 0;
            otherAvgPos = hasOtherInBlock ? (otherSum / otherCount) : origin;
            if (hasOtherInBlock)
            {
                otherFamilyPoints.Add(otherAvgPos);
            }

            avgPos = freeCount > 0 ? (freeSum / freeCount) : origin;
            return freeCount;
        }

        private static int SelectSeedIndex(
            List<BlockCandidate> candidates,
            List<Vector3> sameFamilyPoints,
            List<Vector3> conflictFamilyPoints,
            List<Vector3> otherFamilyPoints)
        {
            int bestIdx = 0;

            if (sameFamilyPoints.Count > 0)
            {
                // Cluster with existing zones of the same family (res with res, ind with ind, com with com)
                float bestScore = float.MaxValue;
                for (int i = 0; i < candidates.Count; i++)
                {
                    float dist = Mathf.Sqrt(MinDistSq2D(candidates[i].Center, sameFamilyPoints));
                    float sizeBonus = Math.Min(candidates[i].FreeCells, 32) * 0.4f;
                    float score = dist - sizeBonus;
                    if (score < bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
                return bestIdx;
            }

            List<Vector3> avoidPoints = conflictFamilyPoints.Count > 0 ? conflictFamilyPoints : otherFamilyPoints;
            if (avoidPoints.Count > 0)
            {
                // First time placing this zone family while other families exist: pick a separate area away from them
                float bestScore = -1f;
                for (int i = 0; i < candidates.Count; i++)
                {
                    float dist = Mathf.Sqrt(MinDistSq2D(candidates[i].Center, avoidPoints));
                    float sizeBonus = Math.Min(candidates[i].FreeCells, 32) * 0.5f;
                    float score = dist + sizeBonus;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        bestIdx = i;
                    }
                }
                return bestIdx;
            }

            int bestFree = -1;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].FreeCells > bestFree)
                {
                    bestFree = candidates[i].FreeCells;
                    bestIdx = i;
                }
            }
            return bestIdx;
        }

        private static float MinDistSq2D(Vector3 pos, List<Vector3> points)
        {
            float best = float.MaxValue;
            for (int i = 0; i < points.Count; i++)
            {
                float dx = pos.x - points[i].x;
                float dz = pos.z - points[i].z;
                float d2 = dx * dx + dz * dz;
                if (d2 < best) best = d2;
            }
            return best;
        }

        private static ZoneFamily GetZoneFamily(ItemClass.Zone zone)
        {
            switch (zone)
            {
                case ItemClass.Zone.ResidentialLow:
                case ItemClass.Zone.ResidentialHigh:
                    return ZoneFamily.Residential;
                case ItemClass.Zone.CommercialLow:
                case ItemClass.Zone.CommercialHigh:
                    return ZoneFamily.Commercial;
                case ItemClass.Zone.Industrial:
                    return ZoneFamily.Industrial;
                case ItemClass.Zone.Office:
                    return ZoneFamily.Office;
                default:
                    return ZoneFamily.None;
            }
        }

        private static ZoneFamily GetConflictFamily(ZoneFamily family)
        {
            if (family == ZoneFamily.Industrial) return ZoneFamily.Residential;
            if (family == ZoneFamily.Residential) return ZoneFamily.Industrial;
            return ZoneFamily.None;
        }

        private static int CompareByDistance(BlockCandidate a, BlockCandidate b)
        {
            // Group blocks belonging to the same enclosed road courtyard together first
            float diffC = a.CourtyardDistSq - b.CourtyardDistSq;
            if (diffC < -100f || diffC > 100f)
            {
                return diffC < 0f ? -1 : 1;
            }
            int cmp = a.DistSq.CompareTo(b.DistSq);
            if (cmp != 0) return cmp;
            return a.BlockId.CompareTo(b.BlockId);
        }

        public static bool IsValidZoneKey(string zoneKey)
        {
            return zoneKey == "res_low" || zoneKey == "res_high"
                || zoneKey == "com_low" || zoneKey == "com_high"
                || zoneKey == "industrial" || zoneKey == "office";
        }

        private static List<Vector3> CollectHighwayJunctionPoints()
        {
            List<Vector3> points = new List<Vector3>();
            NetManager nm = NetManager.instance;
            if (nm == null || nm.m_nodes.m_buffer == null || nm.m_segments.m_buffer == null)
            {
                return points;
            }

            NetNode[] nodes = nm.m_nodes.m_buffer;
            NetSegment[] segs = nm.m_segments.m_buffer;
            int nodeLimit = Math.Min((int)nm.m_nodes.m_size, nodes.Length);

            for (int nId = 1; nId < nodeLimit; nId++)
            {
                NetNode.Flags nFlags = nodes[nId].m_flags;
                if ((nFlags & NetNode.Flags.Created) == 0 || (nFlags & NetNode.Flags.Deleted) != 0)
                {
                    continue;
                }

                bool hasHighway = false;
                bool hasLocalRoad = false;
                for (int s = 0; s < 8; s++)
                {
                    ushort segId = nodes[nId].GetSegment(s);
                    if (segId == 0 || segId >= segs.Length) continue;
                    NetInfo info = segs[segId].Info;
                    if (info == null) continue;
                    RoadBaseAI roadAi = info.m_netAI as RoadBaseAI;
                    if (roadAi == null) continue;
                    if (roadAi.m_highwayRules) hasHighway = true;
                    else hasLocalRoad = true;
                }

                if (hasHighway && hasLocalRoad)
                {
                    points.Add(nodes[nId].m_position);
                }
            }
            return points;
        }

        private static ItemClass.Zone ResolveZone(string zoneKey)
        {
            switch (zoneKey)
            {
                case "res_low": return ItemClass.Zone.ResidentialLow;
                case "res_high": return ItemClass.Zone.ResidentialHigh;
                case "com_low": return ItemClass.Zone.CommercialLow;
                case "com_high": return ItemClass.Zone.CommercialHigh;
                case "industrial": return ItemClass.Zone.Industrial;
                case "office": return ItemClass.Zone.Office;
                default:
                    throw new ArgumentException("Unsupported zone key: " + zoneKey, "zoneKey");
            }
        }
    }
}

