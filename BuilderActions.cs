using System;
using System.Collections.Generic;
using UnityEngine;

namespace StrategyBuilderExtMod
{
    public static class BuilderActions
    {
        private static void EnsureActiveOnSimThread()
        {
            if (!ModInfo.IsEnabled || !BuilderLoadingExtension.CityLoaded)
            {
                throw new InvalidOperationException("StrategyBuilderExtMod is disabled or city is not loaded.");
            }
        }

        public static Dictionary<string, object> CaptureBuilderSnapshotOnSimThread()
        {
            Dictionary<string, object> data = new Dictionary<string, object>();
            data["available"] = ModInfo.IsEnabled && BuilderLoadingExtension.CityLoaded;
            data["extensionVersion"] = ModInfo.VersionString;
            data["maxAutoZoneCells"] = ZonePlanner.MaxRequestedCells;
            data["supportedServiceKeys"] = new List<object>(BuildingPlacer.SupportedServiceKeys);
            return data;
        }

        public static Dictionary<string, object> ExecutePreviewZone(Dictionary<string, object> args)
        {
            EnsureActiveOnSimThread();
            string zone;
            int districtId;
            int cells;
            string err;
            if (!TryParseAutoZoneArgs(args, out zone, out districtId, out cells, out err))
            {
                throw new InvalidOperationException(err);
            }
            return ZonePlanner.PreviewAutoZone(zone, districtId, cells);
        }

        public static Dictionary<string, object> ExecuteAutoZone(Dictionary<string, object> args)
        {
            EnsureActiveOnSimThread();
            string zone;
            int districtId;
            int cells;
            string err;
            if (!TryParseAutoZoneArgs(args, out zone, out districtId, out cells, out err))
            {
                throw new InvalidOperationException(err);
            }
            Dictionary<string, object> res = ZonePlanner.ExecuteAutoZone(zone, districtId, cells);
            if (res != null)
            {
                int zoned = res.ContainsKey("zonedCells") ? Convert.ToInt32(res["zonedCells"]) : 0;
                res["message"] = "Auto-zone completed (" + zoned + " cells of " + zone + ").";
            }
            return res;
        }

        public static Dictionary<string, object> ExecuteBuildingCatalog(Dictionary<string, object> args)
        {
            EnsureActiveOnSimThread();
            return BuildingPlacer.BuildRoadsideCatalogOnSimThread();
        }

        public static Dictionary<string, object> ExecutePlaceServiceBuilding(Dictionary<string, object> args)
        {
            EnsureActiveOnSimThread();
            if (args == null)
            {
                throw new InvalidOperationException("args object is required.");
            }
            string prefabName = GetString(args, "prefabName");
            string serviceKey = GetString(args, "serviceKey");
            if (string.IsNullOrEmpty(prefabName))
            {
                if (string.IsNullOrEmpty(serviceKey) || !BuildingPlacer.IsValidServiceKey(serviceKey))
                {
                    throw new InvalidOperationException("args.serviceKey or args.prefabName is required.");
                }
            }
            int districtId = 0;
            if (args.ContainsKey("districtId"))
            {
                if (!TryGetInt(args, "districtId", out districtId) || districtId < 0 || districtId > ZonePlanner.MaxDistrictId)
                {
                    throw new InvalidOperationException("args.districtId must be 0..127.");
                }
            }

            Vector3 placedPos;
            Dictionary<string, object> res = BuildingPlacer.ExecutePlaceServiceBuilding(serviceKey, prefabName, districtId, out placedPos);
            if (res != null)
            {
                res["focusX"] = (double)placedPos.x;
                res["focusY"] = (double)placedPos.y;
                res["focusZ"] = (double)placedPos.z;
                string display = res.ContainsKey("displayName") ? Convert.ToString(res["displayName"]) : (prefabName ?? serviceKey);
                res["message"] = "Placed roadside building: " + display;
            }
            return res;
        }

        private static bool TryParseAutoZoneArgs(
            Dictionary<string, object> args,
            out string zone,
            out int districtId,
            out int cells,
            out string error)
        {
            zone = null;
            districtId = 0;
            cells = 16;
            error = null;
            if (args == null)
            {
                error = "args object is required.";
                return false;
            }
            zone = GetString(args, "zone");
            if (string.IsNullOrEmpty(zone))
            {
                error = "args.zone is required.";
                return false;
            }
            zone = zone.Trim().ToLowerInvariant();
            if (!ZonePlanner.IsValidZoneKey(zone))
            {
                error = "Invalid zone: " + zone;
                return false;
            }
            if (args.ContainsKey("districtId"))
            {
                if (!TryGetInt(args, "districtId", out districtId) || districtId < 0 || districtId > ZonePlanner.MaxDistrictId)
                {
                    error = "args.districtId must be 0..127.";
                    return false;
                }
            }
            if (!TryGetInt(args, "cells", out cells) || cells < 1 || cells > ZonePlanner.MaxRequestedCells)
            {
                error = "args.cells must be an integer 1.." + ZonePlanner.MaxRequestedCells + ".";
                return false;
            }
            return true;
        }

        private static string GetString(Dictionary<string, object> dict, string key)
        {
            object val;
            if (dict.TryGetValue(key, out val) && val is string)
            {
                return (string)val;
            }
            return null;
        }

        private static bool TryGetInt(Dictionary<string, object> dict, string key, out int value)
        {
            value = 0;
            object obj;
            if (!dict.TryGetValue(key, out obj) || obj == null) return false;
            try
            {
                value = Convert.ToInt32(obj);
                return true;
            }
            catch
            {
                return false;
            }
        }
    }
}
