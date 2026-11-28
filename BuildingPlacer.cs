using System;
using System.Collections.Generic;
using System.Diagnostics;
using ColossalFramework.Math;
using UnityEngine;

namespace StrategyBuilderExtMod
{
    /// <summary>
    /// Controlled auto-placer & live catalog for roadside civic, utility, park, and monument buildings.
    /// Supports both logical service keys (14 types) and exact loaded prefabName (including DLC & Monuments).
    /// Must be called ONLY on the SimulationManager simulation thread.
    /// Enforces strict cooperative time (80ms) and CheckBuildPosition call (250) budgets.
    /// </summary>
    public static class BuildingPlacer
    {
        private const float CellSize = 8f;
        private const int MaxCheckBuildCalls = 250;
        private const long MaxSearchElapsedMs = 80L;
        private const int MaxCandidateBlocks = 400;
        private const int MaxFootprintDim = 16;

        private struct BlockDistEntry
        {
            public int BlockId;
            public float DistSq;
        }

        public static readonly string[] SupportedServiceKeys = new string[]
        {
            "fire_station", "fire_hq", "police_station", "police_hq",
            "clinic", "hospital", "elementary_school", "high_school",
            "university", "library", "crematorium", "incineration_plant",
            "park", "power_plant"
        };

        public static bool IsValidServiceKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return false;
            for (int i = 0; i < SupportedServiceKeys.Length; i++)
            {
                if (SupportedServiceKeys[i] == key) return true;
            }
            return false;
        }

        /// <summary>
        /// Exports all loaded Roadside civic, utility, park, and monument buildings in the current city.
        /// Must be called on the simulation thread.
        /// </summary>
        public static Dictionary<string, object> BuildRoadsideCatalogOnSimThread()
        {
            BuildingManager bm = BuildingManager.instance;
            HashSet<string> existingPrefabs = CollectExistingBuildingPrefabs(bm);

            int loaded = PrefabCollection<BuildingInfo>.LoadedCount();
            List<object> items = new List<object>();
            Dictionary<string, int> counts = new Dictionary<string, int>();

            for (uint i = 0; i < (uint)loaded; i++)
            {
                BuildingInfo info = PrefabCollection<BuildingInfo>.GetLoaded(i);
                if (info == null || info.m_buildingAI == null || info.m_class == null) continue;
                if (info.m_placementMode != BuildingInfo.PlacementMode.Roadside) continue;
                if (info.m_cellWidth < 1 || info.m_cellLength < 1
                    || info.m_cellWidth > MaxFootprintDim || info.m_cellLength > MaxFootprintDim) continue;

                string category = ClassifyBuilding(info);
                if (category == null) continue;

                bool unlocked = false;
                try { unlocked = info.m_buildingAI.CheckUnlocking(); } catch { unlocked = false; }

                bool isUnique = IsUniqueOrMonument(info);
                bool alreadyBuilt = isUnique && existingPrefabs.Contains(info.name);
                string title = info.name;
                try
                {
                    string loc = info.GetLocalizedTitle();
                    if (!string.IsNullOrEmpty(loc)) title = loc;
                }
                catch { }

                Dictionary<string, object> entry = new Dictionary<string, object>();
                entry["prefabName"] = info.name;
                entry["displayName"] = title;
                entry["category"] = category;
                entry["aiType"] = info.m_buildingAI.GetType().Name;
                entry["cellWidth"] = info.m_cellWidth;
                entry["cellLength"] = info.m_cellLength;
                entry["cost"] = info.m_buildingAI.GetConstructionCost() / 100L;
                entry["unlocked"] = unlocked;
                entry["isUnique"] = isUnique;
                entry["alreadyBuilt"] = alreadyBuilt;
                entry["polluting"] = IsPollutingBuilding(info);
                items.Add(entry);

                int prev = 0;
                counts.TryGetValue(category, out prev);
                counts[category] = prev + 1;
            }

            Dictionary<string, object> catCounts = new Dictionary<string, object>();
            foreach (KeyValuePair<string, int> kv in counts)
            {
                catCounts[kv.Key] = kv.Value;
            }

            Dictionary<string, object> result = new Dictionary<string, object>();
            result["totalCount"] = items.Count;
            result["categoryCounts"] = catCounts;
            result["buildings"] = items;
            return result;
        }

        public static Dictionary<string, object> ExecutePlaceServiceBuilding(
            string serviceKey,
            string prefabName,
            int districtId,
            out Vector3 placedPos)
        {
            placedPos = Vector3.zero;
            bool hasPrefab = !string.IsNullOrEmpty(prefabName);
            if (!hasPrefab && !IsValidServiceKey(serviceKey))
            {
                throw new ArgumentException("Unsupported serviceKey: " + serviceKey, "serviceKey");
            }
            if (districtId < 0 || districtId > 127)
            {
                throw new ArgumentOutOfRangeException("districtId", districtId, "Expected 0..127.");
            }

            BuildingManager bm = BuildingManager.instance;
            ZoneManager zm = ZoneManager.instance;
            NetManager nm = NetManager.instance;
            TerrainManager tm = TerrainManager.instance;
            EconomyManager econ = EconomyManager.instance;
            SimulationManager sim = SimulationManager.instance;
            GameAreaManager area = GameAreaManager.instance;
            DistrictManager dm = DistrictManager.instance;

            if (bm == null || zm == null || nm == null || tm == null || econ == null || sim == null || area == null)
            {
                throw new InvalidOperationException("Required game managers are unavailable.");
            }
            if (!bm.CheckLimits())
            {
                throw new InvalidOperationException("Building limit reached.");
            }
            if (districtId > 0)
            {
                if (dm == null || dm.m_districts.m_buffer == null || districtId >= dm.m_districts.m_buffer.Length
                    || (dm.m_districts.m_buffer[districtId].m_flags & District.Flags.Created) == 0)
                {
                    throw new ArgumentException("District does not exist: " + districtId, "districtId");
                }
            }

            BuildingInfo info = hasPrefab
                ? FindExactRoadsidePrefab(prefabName, bm)
                : FindRoadsideServicePrefab(serviceKey);
            if (info == null)
            {
                throw new InvalidOperationException(
                    hasPrefab
                        ? ("Prefab not found, not roadside, locked, or already built: " + prefabName)
                        : ("No unlocked roadside prefab found for service: " + serviceKey));
            }

            int baseCost = info.m_buildingAI.GetConstructionCost();
            if (baseCost > 0 && econ.PeekResource(EconomyManager.Resource.Construction, baseCost) < baseCost)
            {
                throw new InvalidOperationException("Not enough money to build " + info.name + " (cost " + (baseCost / 100L) + ").");
            }

            bool preferIndustrial = IsPollutingBuilding(info);
            Vector3 anchorPos = ComputeTargetAnchor((byte)districtId, preferIndustrial, bm, dm);

            Vector3 chosenPos;
            float chosenAngle;
            int finalCost;
            string stopReason;
            long searchMs;
            int checkCalls;
            int blocksScanned;

            if (!TryFindRoadsideSpot(
                info, (byte)districtId, anchorPos, bm, zm, nm, tm, area, dm,
                out chosenPos, out chosenAngle, out finalCost,
                out stopReason, out searchMs, out checkCalls, out blocksScanned))
            {
                throw new InvalidOperationException(
                    stopReason + " for " + info.name +
                    " (" + info.m_cellWidth + "x" + info.m_cellLength +
                    ", scanned=" + blocksScanned + ", checks=" + checkCalls + ", " + searchMs + "ms).");
            }

            if (finalCost > 0 && econ.PeekResource(EconomyManager.Resource.Construction, finalCost) < finalCost)
            {
                throw new InvalidOperationException("Not enough money for final build cost (" + (finalCost / 100L) + ").");
            }

            ushort buildingId;
            if (!bm.CreateBuilding(
                out buildingId,
                ref sim.m_randomizer,
                info,
                chosenPos,
                chosenAngle,
                0,
                sim.m_currentBuildIndex))
            {
                throw new InvalidOperationException("CreateBuilding returned false for " + info.name + ".");
            }

            sim.m_currentBuildIndex++;
            if (finalCost > 0)
            {
                econ.FetchResource(EconomyManager.Resource.Construction, finalCost, info.m_class);
            }

            placedPos = chosenPos;

            string displayName = info.name;
            try
            {
                string loc = info.GetLocalizedTitle();
                if (!string.IsNullOrEmpty(loc)) displayName = loc;
            }
            catch { }

            Dictionary<string, object> res = new Dictionary<string, object>();
            res["serviceKey"] = serviceKey ?? "";
            res["prefabName"] = info.name;
            res["displayName"] = displayName;
            res["category"] = ClassifyBuilding(info) ?? "other";
            res["districtId"] = districtId;
            res["buildingId"] = (int)buildingId;
            res["cellWidth"] = info.m_cellWidth;
            res["cellLength"] = info.m_cellLength;
            res["cost"] = finalCost / 100L;
            res["costCents"] = finalCost;
            res["searchMs"] = searchMs;
            res["checkCalls"] = checkCalls;
            res["blocksScanned"] = blocksScanned;
            res["x"] = (double)chosenPos.x;
            res["y"] = (double)chosenPos.y;
            res["z"] = (double)chosenPos.z;
            return res;
        }

        private static HashSet<string> CollectExistingBuildingPrefabs(BuildingManager bm)
        {
            HashSet<string> set = new HashSet<string>();
            if (bm == null || bm.m_buildings.m_buffer == null) return set;
            Building[] buf = bm.m_buildings.m_buffer;
            int total = Math.Min((int)bm.m_buildings.m_size, buf.Length);
            for (int i = 1; i < total; i++)
            {
                Building.Flags f = buf[i].m_flags;
                if ((f & Building.Flags.Created) == 0 || (f & Building.Flags.Deleted) != 0) continue;
                BuildingInfo bi = buf[i].Info;
                if (bi != null && !string.IsNullOrEmpty(bi.name))
                {
                    set.Add(bi.name);
                }
            }
            return set;
        }

        private static bool IsUniqueOrMonument(BuildingInfo info)
        {
            BuildingAI ai = info.m_buildingAI;
            if (ai is MonumentAI || ai is MedicalCenterAI || ai is FusionPowerPlantAI) return true;
            if (info.m_class != null && info.m_class.m_service == ItemClass.Service.Monument) return true;
            return false;
        }

        private static bool IsPollutingBuilding(BuildingInfo info)
        {
            if (info == null || info.m_buildingAI == null) return false;
            if (info.m_buildingAI is LandfillSiteAI) return true;
            PowerPlantAI pp = info.m_buildingAI as PowerPlantAI;
            if (pp != null && pp.m_pollutionAccumulation > 0) return true;
            return false;
        }

        private static string ClassifyBuilding(BuildingInfo info)
        {
            BuildingAI ai = info.m_buildingAI;
            if (ai == null || info.m_class == null) return null;

            if (IsUniqueOrMonument(info)) return "monument";
            if (ai is FireStationAI) return "fire";
            if (ai is PoliceStationAI) return "police";
            if (ai is HospitalAI || ai is ChildcareAI || ai is EldercareAI || ai is SaunaAI) return "healthcare";
            if (ai is CemeteryAI) return "deathcare";
            if (ai is SchoolAI || ai is LibraryAI) return "education";
            if (ai is PowerPlantAI) return "power";
            if (ai is WaterFacilityAI) return "water";
            if (ai is LandfillSiteAI) return "garbage";
            if (ai is ParkAI) return "park";
            return null;
        }

        private static BuildingInfo FindExactRoadsidePrefab(string prefabName, BuildingManager bm)
        {
            BuildingInfo info = PrefabCollection<BuildingInfo>.FindLoaded(prefabName);
            if (info == null || info.m_buildingAI == null || info.m_class == null) return null;
            if (info.m_placementMode != BuildingInfo.PlacementMode.Roadside) return null;
            if (info.m_cellWidth < 1 || info.m_cellLength < 1
                || info.m_cellWidth > MaxFootprintDim || info.m_cellLength > MaxFootprintDim) return null;
            if (ClassifyBuilding(info) == null) return null;
            if (!info.m_buildingAI.CheckUnlocking()) return null;

            if (IsUniqueOrMonument(info))
            {
                HashSet<string> existing = CollectExistingBuildingPrefabs(bm);
                if (existing.Contains(info.name))
                {
                    throw new InvalidOperationException("Unique monument/building is already built in this city: " + info.name);
                }
            }
            return info;
        }

        private static Vector3 ComputeTargetAnchor(byte districtId, bool preferIndustrial, BuildingManager bm, DistrictManager dm)
        {
            if (districtId > 0 && dm != null && dm.m_districts.m_buffer != null && districtId < dm.m_districts.m_buffer.Length)
            {
                return dm.m_districts.m_buffer[districtId].m_nameLocation;
            }

            Building[] buf = bm.m_buildings.m_buffer;
            if (buf == null) return Vector3.zero;
            int total = Math.Min((int)bm.m_buildings.m_size, buf.Length);
            int step = Math.Max(1, total / 1200);
            Vector3 sum = Vector3.zero;
            int count = 0;
            ItemClass.Service targetSvc = preferIndustrial ? ItemClass.Service.Industrial : ItemClass.Service.Residential;

            for (int i = 1; i < total; i += step)
            {
                Building.Flags f = buf[i].m_flags;
                if ((f & Building.Flags.Created) == 0 || (f & Building.Flags.Deleted) != 0) continue;
                BuildingInfo info = buf[i].Info;
                if (info == null || info.m_class == null) continue;
                if (info.m_class.m_service == targetSvc)
                {
                    sum += buf[i].m_position;
                    count++;
                }
            }
            return count > 0 ? (sum / count) : Vector3.zero;
        }

        private static BuildingInfo FindRoadsideServicePrefab(string serviceKey)
        {
            int count = PrefabCollection<BuildingInfo>.LoadedCount();
            BuildingInfo best = null;
            bool preferLargest = (serviceKey == "fire_hq" || serviceKey == "police_hq" || serviceKey == "hospital");
            int bestScore = preferLargest ? int.MinValue : int.MaxValue;

            for (uint i = 0; i < (uint)count; i++)
            {
                BuildingInfo info = PrefabCollection<BuildingInfo>.GetLoaded(i);
                if (info == null || info.m_buildingAI == null || info.m_class == null) continue;
                if (info.m_placementMode != BuildingInfo.PlacementMode.Roadside) continue;
                if (info.m_cellWidth < 1 || info.m_cellLength < 1
                    || info.m_cellWidth > MaxFootprintDim || info.m_cellLength > MaxFootprintDim) continue;
                if (!info.m_buildingAI.CheckUnlocking()) continue;

                if (!MatchesService(info, serviceKey)) continue;

                int footprint = info.m_cellWidth * info.m_cellLength;
                int cost = info.m_buildingAI.GetConstructionCost();
                int score = footprint * 100000 + Math.Max(0, cost / 100);
                if (preferLargest ? (score > bestScore) : (score < bestScore))
                {
                    bestScore = score;
                    best = info;
                }
            }
            return best;
        }

        private static bool MatchesService(BuildingInfo info, string serviceKey)
        {
            BuildingAI ai = info.m_buildingAI;
            if (IsUniqueOrMonument(info)) return false;

            if (serviceKey == "fire_station" || serviceKey == "fire_hq")
            {
                return (ai is FireStationAI) && info.m_class.m_service == ItemClass.Service.FireDepartment;
            }
            if (serviceKey == "police_station" || serviceKey == "police_hq")
            {
                return (ai is PoliceStationAI) && info.m_class.m_service == ItemClass.Service.PoliceDepartment;
            }
            if (serviceKey == "clinic" || serviceKey == "hospital")
            {
                return (ai is HospitalAI) && info.m_class.m_service == ItemClass.Service.HealthCare;
            }
            if (serviceKey == "elementary_school")
            {
                return (ai is SchoolAI)
                    && info.m_class.m_service == ItemClass.Service.Education
                    && info.m_class.m_level == ItemClass.Level.Level1;
            }
            if (serviceKey == "high_school")
            {
                return (ai is SchoolAI)
                    && info.m_class.m_service == ItemClass.Service.Education
                    && info.m_class.m_level == ItemClass.Level.Level2;
            }
            if (serviceKey == "university")
            {
                return (ai is SchoolAI)
                    && info.m_class.m_service == ItemClass.Service.Education
                    && info.m_class.m_level == ItemClass.Level.Level3;
            }
            if (serviceKey == "library")
            {
                return (ai is LibraryAI) && info.m_class.m_service == ItemClass.Service.Education;
            }
            if (serviceKey == "crematorium")
            {
                CemeteryAI cem = ai as CemeteryAI;
                return (cem != null)
                    && info.m_class.m_service == ItemClass.Service.HealthCare
                    && cem.m_graveCount == 0
                    && cem.m_corpseCapacity > 0;
            }
            if (serviceKey == "incineration_plant")
            {
                LandfillSiteAI lf = ai as LandfillSiteAI;
                return (lf != null) && lf.m_garbageConsumption > 0;
            }
            if (serviceKey == "park")
            {
                return (ai is ParkAI) && info.m_cellWidth <= 8 && info.m_cellLength <= 8;
            }
            if (serviceKey == "power_plant")
            {
                PowerPlantAI pp = ai as PowerPlantAI;
                return (pp != null) && pp.m_electricityProduction > 0;
            }
            return false;
        }

        private static bool TryFindRoadsideSpot(
            BuildingInfo info,
            byte district,
            Vector3 anchorPos,
            BuildingManager bm,
            ZoneManager zm,
            NetManager nm,
            TerrainManager tm,
            GameAreaManager area,
            DistrictManager dm,
            out Vector3 outPos,
            out float outAngle,
            out int outCost,
            out string stopReason,
            out long elapsedMs,
            out int checkCalls,
            out int blocksScanned)
        {
            outPos = Vector3.zero;
            outAngle = 0f;
            outCost = 0;
            stopReason = "no_legal_roadside_spot";
            elapsedMs = 0;
            checkCalls = 0;
            blocksScanned = 0;

            Stopwatch sw = Stopwatch.StartNew();
            ZoneBlock[] blocks = zm.m_blocks.m_buffer;
            if (blocks == null) return false;
            int totalBlocks = Math.Min((int)zm.m_blocks.m_size, blocks.Length);
            int width = info.m_cellWidth;
            int length = info.m_cellLength;
            int checkWidth = Math.Min(width, 8);
            int checkLength = Math.Min(length, (int)ZoneBlock.COLUMN_COUNT);

            List<BlockDistEntry> orderedBlocks = new List<BlockDistEntry>();
            for (int blockId = 1; blockId < totalBlocks; blockId++)
            {
                if ((blockId & 255) == 0 && sw.ElapsedMilliseconds >= MaxSearchElapsedMs)
                {
                    stopReason = "placement_time_budget_exceeded";
                    elapsedMs = sw.ElapsedMilliseconds;
                    return false;
                }
                uint flags = blocks[blockId].m_flags;
                if ((flags & ZoneBlock.FLAG_CREATED) == 0 || (flags & ZoneBlock.FLAG_DELETED) != 0) continue;
                if (blocks[blockId].RowCount < Math.Min(width, 4)) continue;

                Vector3 pos = blocks[blockId].m_position;
                if (area.PointOutOfArea(pos)) continue;
                if (district != 0 && dm != null && dm.GetDistrict(pos) != district) continue;

                float dx = pos.x - anchorPos.x;
                float dz = pos.z - anchorPos.z;
                orderedBlocks.Add(new BlockDistEntry
                {
                    BlockId = blockId,
                    DistSq = dx * dx + dz * dz
                });
            }

            orderedBlocks.Sort(CompareBlockDist);
            int maxCandidates = Math.Min(orderedBlocks.Count, MaxCandidateBlocks);

            // Pass 0: strictly unzoned roadside front cells; Pass 1: allow empty zoned (unbuilt) cells
            for (int pass = 0; pass < 2; pass++)
            {
                bool requireUnzoned = (pass == 0);
                for (int idx = 0; idx < maxCandidates; idx++)
                {
                    if (sw.ElapsedMilliseconds >= MaxSearchElapsedMs)
                    {
                        stopReason = "placement_time_budget_exceeded";
                        elapsedMs = sw.ElapsedMilliseconds;
                        return false;
                    }
                    if (checkCalls >= MaxCheckBuildCalls)
                    {
                        stopReason = "placement_check_budget_exceeded";
                        elapsedMs = sw.ElapsedMilliseconds;
                        return false;
                    }

                    int blockId = orderedBlocks[idx].BlockId;
                    blocksScanned++;
                    int rowCount = blocks[blockId].RowCount;
                    int effectiveCheckW = Math.Min(checkWidth, rowCount);
                    if (effectiveCheckW < 1) continue;

                    Vector3 origin = blocks[blockId].m_position;
                    float blockAngle = blocks[blockId].m_angle;
                    float cos = Mathf.Cos(blockAngle);
                    float sin = Mathf.Sin(blockAngle);
                    Vector3 xDir = new Vector3(cos, 0f, sin);
                    Vector3 zDir = new Vector3(sin, 0f, -cos);
                    Vector3 xStep = xDir * CellSize;
                    Vector3 zStep = zDir * CellSize;

                    int maxZ0 = Math.Max(0, rowCount - effectiveCheckW);
                    for (int z0 = 0; z0 <= maxZ0; z0++)
                    {
                        if (sw.ElapsedMilliseconds >= MaxSearchElapsedMs)
                        {
                            stopReason = "placement_time_budget_exceeded";
                            elapsedMs = sw.ElapsedMilliseconds;
                            return false;
                        }
                        if (checkCalls >= MaxCheckBuildCalls)
                        {
                            stopReason = "placement_check_budget_exceeded";
                            elapsedMs = sw.ElapsedMilliseconds;
                            return false;
                        }

                        if (!AreCellsClear(blocks, blockId, z0, effectiveCheckW, checkLength, requireUnzoned)) continue;

                        float cx = (length - 1) * 0.5f;
                        float cz = z0 + (width - 1) * 0.5f;
                        Vector3 pos = origin + xStep * (cx - 3.5f) + zStep * (cz - 3.5f);
                        if (area.PointOutOfArea(pos)) continue;
                        if (district != 0 && dm != null && dm.GetDistrict(pos) != district) continue;

                        pos.y = tm.SampleRawHeightSmooth(pos);
                        float waterHeight = tm.WaterLevel(new Vector2(pos.x, pos.z));
                        if (waterHeight > pos.y + 0.1f) continue;

                        float bAngle = blockAngle + Mathf.PI * 0.5f;
                        float halfW = Math.Max(1f, width * CellSize * 0.5f - 0.5f);
                        float halfL = Math.Max(1f, length * CellSize * 0.5f - 0.5f);
                        Vector2 c2 = new Vector2(pos.x, pos.z);
                        Vector2 wx = new Vector2(zDir.x, zDir.z) * halfW;
                        Vector2 lx = new Vector2(xDir.x, xDir.z) * halfL;
                        Quad2 quad = new Quad2(
                            c2 - wx - lx,
                            c2 + wx - lx,
                            c2 + wx + lx,
                            c2 - wx + lx);

                        float minY = pos.y - 2f;
                        float maxY = pos.y + 60f;
                        if (bm.OverlapQuad(quad, minY, maxY, ItemClass.CollisionType.Terrain, ItemClass.Layer.Default, 0, 0, 0))
                        {
                            continue;
                        }
                        if (nm.OverlapQuad(quad, minY, maxY, ItemClass.CollisionType.Terrain, ItemClass.Layer.Default, 0, 0, 0))
                        {
                            continue;
                        }

                        checkCalls++;
                        Segment3 connSeg = default(Segment3);
                        int prodRate;
                        int cost;
                        Vector3 checkPos = pos;
                        float checkAngle = bAngle;
                        ToolBase.ToolErrors err = info.m_buildingAI.CheckBuildPosition(
                            0,
                            ref checkPos,
                            ref checkAngle,
                            waterHeight,
                            0f,
                            ref connSeg,
                            out prodRate,
                            out cost);

                        if (err != ToolBase.ToolErrors.None) continue;
                        if (area.PointOutOfArea(checkPos)) continue;
                        if (district != 0 && dm != null && dm.GetDistrict(checkPos) != district) continue;

                        outPos = checkPos;
                        outAngle = checkAngle;
                        outCost = cost > 0 ? cost : info.m_buildingAI.GetConstructionCost();
                        elapsedMs = sw.ElapsedMilliseconds;
                        return true;
                    }
                }
            }

            elapsedMs = sw.ElapsedMilliseconds;
            return false;
        }

        private static int CompareBlockDist(BlockDistEntry a, BlockDistEntry b)
        {
            int cmp = a.DistSq.CompareTo(b.DistSq);
            if (cmp != 0) return cmp;
            return a.BlockId.CompareTo(b.BlockId);
        }

        private static bool AreCellsClear(
            ZoneBlock[] blocks,
            int blockId,
            int z0,
            int width,
            int length,
            bool requireUnzoned)
        {
            for (int dz = 0; dz < width; dz++)
            {
                int z = z0 + dz;
                for (int x = 0; x < length; x++)
                {
                    ulong bit = 1UL << ((z << 3) | x);
                    if ((blocks[blockId].m_valid & bit) == 0 ||
                        (blocks[blockId].m_shared & bit) != 0 ||
                        ((blocks[blockId].m_occupied1 | blocks[blockId].m_occupied2) & bit) != 0)
                    {
                        return false;
                    }
                    if (requireUnzoned && blocks[blockId].GetZone(x, z) != ItemClass.Zone.Unzoned)
                    {
                        return false;
                    }
                }
            }
            return true;
        }
    }
}

